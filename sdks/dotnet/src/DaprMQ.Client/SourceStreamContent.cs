namespace DaprMQ.Client;

/// <summary>
/// Sends a caller's stream as a request body without taking ownership of it: unlike StreamContent,
/// disposing the request leaves the stream open, and each attempt reads it from where it is.
/// </summary>
internal sealed class SourceStreamContent(Stream source, long? sourceLength) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
        source.CopyToAsync(stream);

    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken) =>
        source.CopyToAsync(stream, cancellationToken);

    protected override bool TryComputeLength(out long length)
    {
        length = sourceLength ?? 0;
        return sourceLength.HasValue;
    }
}
