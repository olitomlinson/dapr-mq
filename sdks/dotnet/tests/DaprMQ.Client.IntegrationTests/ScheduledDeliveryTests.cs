using DaprMQ.Client.Exceptions;
using DaprMQ.Client.IntegrationTests.Infrastructure;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>SD-01..SD-02 from sdks/testing/INTEGRATION_TESTS.md - scheduled delivery through the SDK.</summary>
[Collection(DaprMQClientCollection.Name)]
public class ScheduledDeliveryTests(DaprTestFixture fixture) : IntegrationTestBase(fixture)
{
    [Fact]
    public async Task SD01_ScheduledItem_IsDeliveredOnlyAfterItIsDue()
    {
        var client = CreateClient();
        var queueId = NewQueueId();

        var result = await client.EnqueueAsync(queueId, [EnqueueItemDto.Json(Json("""{"seq":1}"""), DeliverAt: DateTimeOffset.UtcNow.AddSeconds(3))]);

        Assert.Single(result.ScheduleIds!);
        Assert.Null(await client.DequeueLockedAsync(queueId));

        var deadline = DateTime.UtcNow.AddSeconds(20);
        DequeueLockedResult? delivered = null;
        while (delivered == null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
            delivered = await client.DequeueLockedAsync(queueId);
        }
        Assert.NotNull(delivered);
        Assert.Single(delivered.Items);
    }

    [Fact]
    public async Task SD02_CancelledItem_IsNeverDelivered_AndASecondCancelIsNotFound()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        var result = await client.EnqueueAsync(queueId, [EnqueueItemDto.Json(Json("""{"seq":1}"""), DeliverAt: DateTimeOffset.UtcNow.AddSeconds(2))]);
        var scheduleId = Assert.Single(result.ScheduleIds!);

        await client.CancelScheduledAsync(queueId, scheduleId);
        await Assert.ThrowsAsync<ScheduleNotFoundException>(() => client.CancelScheduledAsync(queueId, scheduleId));

        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Null(await client.DequeueLockedAsync(queueId));
    }
}
