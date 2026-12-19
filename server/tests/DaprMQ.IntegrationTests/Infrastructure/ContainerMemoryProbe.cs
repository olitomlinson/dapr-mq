using Docker.DotNet;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;

namespace DaprMQ.IntegrationTests.Infrastructure;

/// <summary>
/// Records each container's peak memory while running, from the Docker stats stream (about one sample
/// a second). Memory is the cgroup's anonymous memory: heaps and buffers, not page cache, so it is what
/// a process holding a payload in memory would grow. Growth is the peak less the reading at the start.
/// </summary>
public sealed class ContainerMemoryProbe : IAsyncDisposable
{
    private readonly DockerClient _docker;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _streams = [];
    private readonly Dictionary<string, Reading> _readings = [];

    public sealed class Reading(string name)
    {
        public string Name { get; } = name;
        public long Baseline { get; set; } = -1;
        public long Peak { get; set; }
        public int Samples { get; set; }
        public long Growth => Peak - Baseline;
        public override string ToString() =>
            $"{Name}: baseline {Baseline / (1024 * 1024)} MiB, peak {Peak / (1024 * 1024)} MiB, growth {Growth / (1024 * 1024)} MiB ({Samples} samples)";
    }

    private ContainerMemoryProbe(DockerClient docker) => _docker = docker;

    /// <summary>Takes each container's baseline, then samples until disposed or Stop is called.</summary>
    public static async Task<ContainerMemoryProbe> StartAsync(IEnumerable<(string Name, IContainer Container)> containers)
    {
        var docker = TestcontainersSettings.OS.DockerEndpointAuthConfig
            .GetDockerClientConfiguration(ResourceReaper.DefaultSessionId)
            .CreateClient();
        var probe = new ContainerMemoryProbe(docker);
        foreach (var (name, container) in containers)
        {
            var reading = new Reading(name);
            probe._readings[container.Id] = reading;
            await docker.Containers.GetContainerStatsAsync(container.Id,
                new ContainerStatsParameters { Stream = false, OneShot = true },
                new Progress(s => reading.Baseline = AnonBytes(s)));
            reading.Peak = reading.Baseline;
            probe._streams.Add(probe.SampleAsync(container.Id, reading));
        }
        return probe;
    }

    private async Task SampleAsync(string id, Reading reading)
    {
        try
        {
            await _docker.Containers.GetContainerStatsAsync(id, new ContainerStatsParameters { Stream = true },
                new Progress(s =>
                {
                    lock (reading)
                    {
                        reading.Peak = Math.Max(reading.Peak, AnonBytes(s));
                        reading.Samples++;
                    }
                }),
                _stop.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Anonymous memory (cgroup v2 "anon", v1 "rss"); usage less inactive page cache if neither is reported.</summary>
    private static long AnonBytes(ContainerStatsResponse stats)
    {
        var memory = stats.MemoryStats;
        if (memory?.Stats == null)
        {
            return (long)(memory?.Usage ?? 0);
        }
        if (memory.Stats.TryGetValue("anon", out var anon) || memory.Stats.TryGetValue("rss", out anon))
        {
            return (long)anon;
        }
        memory.Stats.TryGetValue("inactive_file", out var inactive);
        return (long)(memory.Usage - inactive);
    }

    /// <summary>Stops sampling and returns each container's reading.</summary>
    public async Task<IReadOnlyList<Reading>> StopAsync()
    {
        // One more sample's worth of time, so memory held at the very end is seen.
        await Task.Delay(TimeSpan.FromSeconds(2));
        await _stop.CancelAsync();
        await Task.WhenAll(_streams);
        return _readings.Values.ToList();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stop.IsCancellationRequested)
        {
            await _stop.CancelAsync();
            await Task.WhenAll(_streams);
        }
        _docker.Dispose();
        _stop.Dispose();
    }

    private sealed class Progress(Action<ContainerStatsResponse> onSample) : IProgress<ContainerStatsResponse>
    {
        public void Report(ContainerStatsResponse value) => onSample(value);
    }
}
