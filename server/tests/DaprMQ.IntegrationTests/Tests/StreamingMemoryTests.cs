using System.Net;
using System.Net.Http.Headers;
using DaprMQ.IntegrationTests.Fixtures;
using DaprMQ.IntegrationTests.Infrastructure;
using Xunit.Abstractions;
using PatternStream = DaprMQ.IntegrationTests.Tests.HttpStreamingTests.PatternStream;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// A 1 GiB payload streamed in or out must not be held in memory by the API server or its Dapr
/// sidecar. While it passes through, each container's anonymous memory may grow by at most a quarter
/// of the payload, and may never reach the payload's size: a process holding the payload must. The
/// second bound catches a process that buffers into heap kept from earlier work (the .NET GC doesn't
/// hand freed memory back at once), which growth alone would miss.
/// </summary>
[Collection("Dapr Collection")]
public class StreamingMemoryTests(DaprTestFixture fixture, ITestOutputHelper output)
{
    private const long OneGiB = 1024L * 1024 * 1024;
    private const long MaxGrowth = OneGiB / 4;
    private const long MaxPeak = OneGiB;

    private string NewQueueId(string name) => $"{fixture.QueueId}-memory-{name}-{Guid.NewGuid():N}";

    private async Task EnqueueStreamAsync(string queueId)
    {
        var content = new StreamContent(new PatternStream(OneGiB));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = OneGiB;
        using var response = await fixture.ApiClient.PostAsync($"/queue/{queueId}/enqueue-stream", content);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"enqueue-stream returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private void AssertNoneBuffered(IReadOnlyList<ContainerMemoryProbe.Reading> readings)
    {
        foreach (var reading in readings)
        {
            output.WriteLine(reading.ToString());
        }
        Assert.All(readings, r => Assert.True(r.Samples > 0, $"{r.Name}: no memory samples taken"));
        Assert.All(readings, r => Assert.True(r.Growth <= MaxGrowth,
            $"{r} - grew over {MaxGrowth / (1024 * 1024)} MiB, so the payload is being buffered"));
        Assert.All(readings, r => Assert.True(r.Peak < MaxPeak,
            $"{r} - reached the payload's size, so it may be holding the payload"));
    }

    [Fact]
    public async Task EnqueueStream_OneGiB_IsNotHeldInMemory()
    {
        var queueId = NewQueueId("in");
        await using var probe = await ContainerMemoryProbe.StartAsync(fixture.Environment.ApiServerAndSidecarContainers);

        await EnqueueStreamAsync(queueId);

        AssertNoneBuffered(await probe.StopAsync());
    }

    [Fact]
    public async Task DequeueStream_OneGiB_IsNotHeldInMemory()
    {
        var queueId = NewQueueId("out");
        await EnqueueStreamAsync(queueId);
        await using var probe = await ContainerMemoryProbe.StartAsync(fixture.Environment.ApiServerAndSidecarContainers);

        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue-stream");
        request.Headers.Add("daprmq-require-ack", "true");
        using var response = await fixture.ApiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        long received = 0;
        await using (var body = await response.Content.ReadAsStreamAsync())
        {
            var buffer = new byte[81920];
            int n;
            while ((n = await body.ReadAsync(buffer)) > 0)
            {
                received += n;
            }
        }
        Assert.Equal(OneGiB, received);

        AssertNoneBuffered(await probe.StopAsync());
    }
}
