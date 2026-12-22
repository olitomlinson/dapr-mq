using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DaprMQ.Interfaces;

/// <summary>
/// Writes an item's JSON, held as a string, with only the escaping JSON needs. The default encoder writes
/// every quote, HTML character and non-ASCII character as six bytes, which made a segment up to six times
/// its items' size. Reads either form.
///
/// A converter rather than an encoder on the actor runtime's options, because Dapr's state provider
/// writes through its own Utf8JsonWriter, which ignores the options' encoder. "Unsafe" refers to pasting
/// the output into HTML, which nothing does with actor state or actor calls.
///
/// The item is escaped in pieces. Escaped whole, the writer rents room for the worst case, 12 bytes per
/// character, and a gateway with a 512Mi limit ran out of memory on single items of a few MiB.
/// </summary>
public sealed class ItemJsonConverter : JsonConverter<string>
{
    private const int PieceChars = 4096;

    private static readonly JsonWriterOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, SkipValidation = true };

    /// <summary>Escapes the item into <paramref name="output"/> as one JSON string, a piece at a time.</summary>
    private static void Escape(string itemJson, IBufferWriter<byte> output)
    {
        using var writer = new Utf8JsonWriter(output, Relaxed);
        var span = itemJson.AsSpan();
        if (span.Length == 0)
        {
            writer.WriteStringValue(span);
        }
        for (var start = 0; start < span.Length; start += PieceChars)
        {
            var length = Math.Min(PieceChars, span.Length - start);
            writer.WriteStringValueSegment(span.Slice(start, length), isFinalSegment: start + length == span.Length);
        }
    }

    /// <summary>The bytes the item's JSON takes in actor state and actor calls, without the enclosing quotes.</summary>
    public static int StoredSize(string itemJson)
    {
        var counter = new ScratchWriter(null);
        Escape(itemJson, counter);
        return counter.Written - 2;
    }

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

    // WriteRawValue takes the value in one call, so the escaped item is built once, at its exact size.
    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        var copier = new ScratchWriter(new byte[StoredSize(value) + 2]);
        Escape(value, copier);
        writer.WriteRawValue(copier.Output!, skipInputValidation: true);
    }

    /// <summary>
    /// Hands the writer a small reusable buffer and counts what it writes, copying it to <c>Output</c> when there is one.
    /// The writer asks for room for a whole escaped piece, which a buffer sized to the result can't always give.
    /// </summary>
    private sealed class ScratchWriter(byte[]? output) : IBufferWriter<byte>
    {
        private byte[] _scratch = new byte[64 * 1024];

        public byte[]? Output { get; } = output;

        public int Written { get; private set; }

        public void Advance(int count)
        {
            if (Output is not null)
            {
                _scratch.AsSpan(0, count).CopyTo(Output.AsSpan(Written));
            }
            Written = checked(Written + count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0) => Grow(sizeHint);

        public Span<byte> GetSpan(int sizeHint = 0) => Grow(sizeHint);

        private byte[] Grow(int sizeHint)
        {
            if (sizeHint > _scratch.Length)
            {
                _scratch = new byte[sizeHint];
            }
            return _scratch;
        }
    }
}
