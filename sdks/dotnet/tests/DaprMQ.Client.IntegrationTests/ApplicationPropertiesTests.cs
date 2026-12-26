using System.Text;
using DaprMQ.Client.Exceptions;
using DaprMQ.Client.IntegrationTests.Infrastructure;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>AP-01..AP-03 from sdks/testing/INTEGRATION_TESTS.md: application properties through the SDK.</summary>
[Collection(DaprMQClientCollection.Name)]
public class ApplicationPropertiesTests(DaprTestFixture fixture) : IntegrationTestBase(fixture)
{
    private static readonly Dictionary<string, string> Props = new() { ["tenant"] = "acme", ["greeting"] = "héllo ✓" };

    [Fact]
    public async Task AP01_Properties_ReachDequeueLockedAndConsume()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [EnqueueItemDto.Json(new { seq = 1 }, ApplicationProperties: Props), EnqueueItemDto.Json(new { seq = 2 })]);

        var locked = await client.DequeueLockedAsync(queueId, count: 2, allowCompetingConsumers: true);
        Assert.Equal(Props, locked!.Items[0].ApplicationProperties);
        Assert.Empty(locked.Items[1].ApplicationProperties);
        foreach (var item in locked.Items)
        {
            await client.NackAsync(queueId, item.LockId);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await foreach (var delivery in client.ConsumeAsync(queueId, new ConsumeOptions { PrefetchCount = 1, AllowCompetingConsumers = true }, cts.Token))
        {
            Assert.Equal(Props, delivery.ApplicationProperties);
            await delivery.AckAsync(cts.Token);
            break;
        }
    }

    [Fact]
    public async Task AP02_Properties_RoundTripThroughTheStreamingCalls()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueStreamAsync(queueId, new MemoryStream(Encoding.UTF8.GetBytes("payload")), "text/plain",
            new EnqueueStreamOptions(ApplicationProperties: Props));

        var result = await client.DequeueStreamAsync(queueId, allowCompetingConsumers: true);

        await using var item = result!.Item!;
        Assert.Equal(Props, item.ApplicationProperties);
        await client.AcknowledgeAsync(queueId, item.LockId);
    }

    [Fact]
    public async Task AP03_InvalidProperties_RaiseValidation()
    {
        var client = CreateClient();

        await Assert.ThrowsAsync<ValidationException>(() => client.EnqueueAsync(NewQueueId(),
            [EnqueueItemDto.Json(new { seq = 1 }, ApplicationProperties: new Dictionary<string, string> { ["has space"] = "v" })]));
    }
}
