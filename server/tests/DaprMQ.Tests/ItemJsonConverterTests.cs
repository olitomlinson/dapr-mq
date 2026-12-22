using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// The converter escapes an item in pieces. Escaping it whole made the writer rent a buffer of 12 bytes per character,
/// so a gateway with a 512Mi limit ran out of memory on single items of a few MiB.
/// </summary>
public class ItemJsonConverterTests
{
    private sealed record Holder([property: JsonConverter(typeof(ItemJsonConverter))] string ItemJson);

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>What the converter wrote before: the whole item escaped in one call.</summary>
    private static byte[] Reference(string itemJson) => JsonSerializer.SerializeToUtf8Bytes(itemJson, Relaxed);

    private static string Item(int mib) => "\"" + new string('a', mib << 20) + "\"";

    public static TheoryData<string> Awkward() => new()
    {
        "",
        "\"\"",
        "{\"k\":\"v\\\"q\"}",
        "\"\\u0000\n\t\u0001\"",
        "\"<>&'+`\"",
        "\"日本語 ü é\"",
        "\"\u2028\u2029\uFFFE\uFEFF\"",
        "\"😀😀\"",
        "\"\uD800\"",
        "\"x\uDC00y\"",
        new string('"', 10000),
        // a surrogate pair split by every piece boundary, and a lone surrogate at one
        new string('a', 4095) + "😀" + new string('b', 4094) + "😀😀" + new string('c', 4093) + "😀",
        new string('a', 4095) + "\uD800" + "z",
    };

    public static IEnumerable<string> Random()
    {
        var rng = new Random(1);
        var alphabet = "ab\"\\\n\t\u0001<>&'é日😀\u2028\uD800\uDC00 {}:,".ToCharArray();
        for (var n = 0; n < 500; n++)
        {
            var length = rng.Next(0, n < 450 ? 300 : 20000);
            yield return new string(Enumerable.Range(0, length).Select(_ => alphabet[rng.Next(alphabet.Length)]).ToArray());
        }
    }

    [Theory]
    [MemberData(nameof(Awkward))]
    public void StoredSize_IsTheSizeOfTheEscapedItem(string itemJson) =>
        Assert.Equal(Reference(itemJson).Length - 2, ItemJsonConverter.StoredSize(itemJson));

    [Theory]
    [MemberData(nameof(Awkward))]
    public void Write_WritesTheEscapedItem(string itemJson) =>
        Assert.Equal("{\"ItemJson\":"u8.ToArray().Concat(Reference(itemJson)).Append((byte)'}'),
            JsonSerializer.SerializeToUtf8Bytes(new Holder(itemJson)));

    [Fact]
    public void RandomItems_AreSizedAndWrittenAsBefore()
    {
        foreach (var itemJson in Random())
        {
            var expected = Reference(itemJson);
            Assert.Equal(expected.Length - 2, ItemJsonConverter.StoredSize(itemJson));
            Assert.Equal("{\"ItemJson\":"u8.ToArray().Concat(expected).Append((byte)'}'),
                JsonSerializer.SerializeToUtf8Bytes(new Holder(itemJson)));
        }
    }

    [Fact]
    public void StoredSize_OfALargeItem_AllocatesLittle()
    {
        var item = Item(8);
        ItemJsonConverter.StoredSize("\"warm\"");

        var before = GC.GetAllocatedBytesForCurrentThread();
        ItemJsonConverter.StoredSize(item);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 1 << 20, $"Sizing an 8 MiB item allocated {allocated >> 20} MiB");
    }

    /// <summary>
    /// One escaped copy, plus the serializer's own output buffer, which grows by doubling and is new the first time:
    /// about 4 times the item. Escaping it whole was about 24 times.
    /// </summary>
    [Fact]
    public void Write_OfALargeItem_AllocatesAFewTimesItsSize()
    {
        var item = Item(4);
        JsonSerializer.SerializeToUtf8Bytes(new Holder("\"warm\""));

        var before = GC.GetAllocatedBytesForCurrentThread();
        JsonSerializer.SerializeToUtf8Bytes(new Holder(item));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 5 * (4 << 20), $"Writing a 4 MiB item allocated {allocated >> 20} MiB");
    }
}
