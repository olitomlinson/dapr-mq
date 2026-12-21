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
/// </summary>
public sealed class ItemJsonConverter : JsonConverter<string>
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static byte[] Encode(string itemJson) => JsonSerializer.SerializeToUtf8Bytes(itemJson, Relaxed);

    /// <summary>The bytes the item's JSON takes in actor state and actor calls, without the enclosing quotes.</summary>
    public static int StoredSize(string itemJson) => Encode(itemJson).Length - 2;

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString();

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteRawValue(Encode(value), skipInputValidation: true);
}
