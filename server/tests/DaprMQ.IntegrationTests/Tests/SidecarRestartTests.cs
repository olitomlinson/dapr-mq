using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// A worker's sidecar dies and comes back while its app keeps running. Its actors move to the other
/// worker and back again, and must not carry on from what they had cached before they left.
/// </summary>
[Collection("Dapr Split Topology Collection")]
public class SidecarRestartTests(SplitTopologyFixture fixture)
{
    // Enough for both workers to host some.
    private const int Queues = 20;

    private async Task EnqueueAsync(string queueId, params int[] numbers)
    {
        using var response = await fixture.GatewayClient.PostAsJsonAsync($"/queue/{queueId}/enqueue",
            new { items = numbers.Select(n => new { payload = JsonSerializer.Serialize(new { n }) }) });
        response.EnsureSuccessStatusCode();
    }

    private async Task<List<int>> DequeueAsync(string queueId, int count)
    {
        // A call caught by the placement change isn't delivered: try it again.
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue") { Headers = { { "daprmq-count", $"{count}" } } };
            using var response = await fixture.GatewayClient.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < 10)
            {
                await Task.Delay(1000);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return [];
            }

            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray()
                .Select(i => JsonDocument.Parse(i.GetProperty("payload").GetString()!).RootElement.GetProperty("n").GetInt32())
                .ToList();
        }
    }

    [Fact]
    public async Task ActorsThatMovedAwayAndBack_ReadTheirStateAgain()
    {
        var queues = Enumerable.Range(0, Queues).Select(i => $"moved-{i}-{Guid.NewGuid():N}").ToList();
        await Task.WhenAll(queues.Select(q => EnqueueAsync(q, 1, 2, 3)));

        await fixture.Environment.KillWorkerSidecarAsync(0);
        try
        {
            // On the other worker, each queue hands out its first item.
            var first = await Task.WhenAll(queues.Select(q => DequeueAsync(q, 1)));
            Assert.All(first, items => Assert.Equal([1], items));
        }
        finally
        {
            await fixture.Environment.StartWorkerSidecarAsync(0);
            await fixture.Environment.WaitForReadyAsync(TimeSpan.FromMinutes(2));
        }

        await Task.Delay(TimeSpan.FromSeconds(5)); // let placement hand actors back
        var rest = await Task.WhenAll(queues.Select(q => DequeueAsync(q, 10)));

        Assert.All(rest, items => Assert.Equal([2, 3], items));
    }

    private async Task EnqueueToSessionAsync(string queueId, string sessionId)
    {
        using var response = await fixture.GatewayClient.PostAsJsonAsync($"/queue/{queueId}/enqueue",
            new { items = new[] { new { payload = "1", sessionId } } });
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Claims sessions, keeping each one, until <paramref name="count"/> are held or none has been on offer for a while.</summary>
    private async Task<List<string>> ClaimAsync(string queueId, int count)
    {
        var claimed = new List<string>();
        for (var deadline = DateTime.UtcNow.AddSeconds(15); claimed.Count < count && DateTime.UtcNow < deadline;)
        {
            using var response = await fixture.GatewayClient.PostAsJsonAsync($"/queue/{queueId}/sessions/accept", new { leaseSeconds = 300 });
            if (response.StatusCode == HttpStatusCode.OK)
            {
                claimed.Add((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetString()!);
                continue;
            }
            await Task.Delay(500);
        }
        return claimed;
    }

    [Fact]
    public async Task SessionRegisteredWhileTheCoordinatorWasAway_IsStillOffered()
    {
        var queues = Enumerable.Range(0, Queues).Select(i => $"stranded-{i}-{Guid.NewGuid():N}").ToList();
        await Task.WhenAll(queues.Select(q => EnqueueToSessionAsync(q, "before")));
        Assert.All(await Task.WhenAll(queues.Select(q => ClaimAsync(q, 1))), c => Assert.Equal(["before"], c));

        await fixture.Environment.KillWorkerSidecarAsync(0);
        try
        {
            await Task.WhenAll(queues.Select(q => EnqueueToSessionAsync(q, "during")));
            await Task.Delay(TimeSpan.FromSeconds(3)); // let the reports land
        }
        finally
        {
            await fixture.Environment.StartWorkerSidecarAsync(0);
            await fixture.Environment.WaitForReadyAsync(TimeSpan.FromMinutes(2));
        }

        await Task.Delay(TimeSpan.FromSeconds(5)); // let placement hand actors back
        await Task.WhenAll(queues.Select(q => EnqueueToSessionAsync(q, "after")));
        var claimed = await Task.WhenAll(queues.Select(q => ClaimAsync(q, 2)));

        Assert.All(claimed, c => Assert.Equal(["after", "during"], c.Order()));
    }
}
