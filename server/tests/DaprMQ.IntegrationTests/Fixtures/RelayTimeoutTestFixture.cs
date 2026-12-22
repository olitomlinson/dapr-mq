using DaprMQ.IntegrationTests.Infrastructure;

namespace DaprMQ.IntegrationTests.Fixtures;

/// <summary>A stack whose topic relay stops waiting after 1 ms, so every relay call times out after it commits.</summary>
public class RelayTimeoutTestFixture : IAsyncLifetime
{
    public DaprTestEnvironment Environment { get; private set; } = null!;
    public HttpClient ApiClient => Environment.ApiClient;

    public async Task InitializeAsync()
    {
        Environment = new DaprTestEnvironment();
        await Environment.InitializeAsync(new Dictionary<string, string> { ["DAPRMQ_TOPIC_RELAY_TIMEOUT_MS"] = "1" });
    }

    public async Task DisposeAsync()
    {
        if (Environment != null)
        {
            await Environment.DisposeAsync();
        }
    }
}

[CollectionDefinition("Dapr Relay Timeout Collection")]
public class RelayTimeoutCollection : ICollectionFixture<RelayTimeoutTestFixture>
{
}

/// <summary>
/// A stack whose relay timeout is long enough for a small call but shorter than committing an 8 MiB
/// batch of inline items, so a backlog sees real timeouts while the relay still makes progress.
/// Locally 100 ms gave 4-5 timeouts over the backlog; the test fails if it sees none.
/// </summary>
public class SlowRelayTestFixture : IAsyncLifetime
{
    public const int RelayTimeoutMilliseconds = 100;

    public DaprTestEnvironment Environment { get; private set; } = null!;
    public HttpClient ApiClient => Environment.ApiClient;

    public async Task InitializeAsync()
    {
        Environment = new DaprTestEnvironment();
        await Environment.InitializeAsync(new Dictionary<string, string>
        {
            ["DAPRMQ_TOPIC_RELAY_TIMEOUT_MS"] = RelayTimeoutMilliseconds.ToString(),
            ["DAPRMQ_INLINE_MAX_BYTES"] = "0",
        });
    }

    public async Task DisposeAsync()
    {
        if (Environment != null)
        {
            await Environment.DisposeAsync();
        }
    }
}

[CollectionDefinition("Dapr Slow Relay Collection")]
public class SlowRelayCollection : ICollectionFixture<SlowRelayTestFixture>
{
}
