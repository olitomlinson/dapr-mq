using DaprMQ.IntegrationTests.Infrastructure;

namespace DaprMQ.IntegrationTests.Fixtures;

/// <summary>A stack of its own with large payload offload turned off, as run without a Binary Store.</summary>
public class OffloadOffTestFixture : IAsyncLifetime
{
    public DaprTestEnvironment Environment { get; private set; } = null!;
    public HttpClient ApiClient => Environment.ApiClient;

    public async Task InitializeAsync()
    {
        Environment = new DaprTestEnvironment();
        await Environment.InitializeAsync(new Dictionary<string, string> { ["DAPRMQ_INLINE_MAX_BYTES"] = "0" });
    }

    public async Task DisposeAsync()
    {
        if (Environment != null)
        {
            await Environment.DisposeAsync();
        }
    }
}

[CollectionDefinition("Dapr Offload Off Collection")]
public class OffloadOffCollection : ICollectionFixture<OffloadOffTestFixture>
{
}

/// <summary>Offload turned off and the Dapr body limit raised on both sides, as the size rejection message advises.</summary>
public class RaisedBodyLimitTestFixture : IAsyncLifetime
{
    public DaprTestEnvironment Environment { get; private set; } = null!;
    public HttpClient ApiClient => Environment.ApiClient;

    public async Task InitializeAsync()
    {
        Environment = new DaprTestEnvironment();
        await Environment.InitializeAsync(new Dictionary<string, string>
        {
            ["DAPRMQ_INLINE_MAX_BYTES"] = "0",
            ["DAPRMQ_DAPR_MAX_BODY_SIZE"] = "64Mi",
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

[CollectionDefinition("Dapr Raised Body Limit Collection")]
public class RaisedBodyLimitCollection : ICollectionFixture<RaisedBodyLimitTestFixture>
{
}
