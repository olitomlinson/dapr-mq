using System.Text.Json;

namespace DaprMQ.IntegrationTests.Infrastructure;

public static class DeliveredItemExtensions
{
    /// <summary>A delivered item's JSON payload, sent as text in `payload` (typed-items.md), parsed.</summary>
    public static JsonElement PayloadJson(this JsonElement delivered) =>
        JsonDocument.Parse(delivered.GetProperty("payload").GetString()!).RootElement.Clone();
}
