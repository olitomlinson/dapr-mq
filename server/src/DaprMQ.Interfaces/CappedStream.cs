namespace DaprMQ.Interfaces;

/// <summary>
/// Reads an already-read prefix, then the rest of a source stream, counting the bytes. A read that
/// would take the total past maxBytes throws ObjectTooLargeException instead, so an upload of an
/// oversized payload fails without the caller buffering it.
/// </summary>
public sealed class CappedStream(byte[] prefix, int prefixLength, Stream rest, long maxBytes, string key) : Stream
{
    private int _prefixRead;

    /// <summary>Bytes read so far.</summary>
    public long BytesRead { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int n;
        if (_prefixRead < prefixLength)
        {
            n = Math.Min(buffer.Length, prefixLength - _prefixRead);
            prefix.AsMemory(_prefixRead, n).CopyTo(buffer);
            _prefixRead += n;
        }
        else
        {
            n = await rest.ReadAsync(buffer, cancellationToken);
        }

        BytesRead += n;
        if (BytesRead > maxBytes)
        {
            throw new ObjectTooLargeException(key);
        }
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
