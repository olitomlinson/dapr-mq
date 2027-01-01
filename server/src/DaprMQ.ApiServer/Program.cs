using Dapr.BinaryStore.Extensions;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using DaprMQ.ApiServer.Endpoints;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Grpc.Net.Client;

// Enable HTTP/2 without TLS for gRPC (h2c protocol)
// This is required for gRPC to work over plaintext HTTP in containers
AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

var builder = WebApplication.CreateBuilder(args);

// Configure Kestrel with separate endpoints for HTTP/1.1 (REST) and HTTP/2 (gRPC)
// This is required because Kestrel can't negotiate HTTP/2 without TLS on the same port
var httpPort = 5000; // REST HTTP/1.1 endpoint
var grpcPort = 5001; // gRPC HTTP/2 endpoint

// Parse primary port from ASPNETCORE_URLS if set
var urls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? builder.Configuration["ASPNETCORE_URLS"];
if (!string.IsNullOrEmpty(urls) && urls.Contains(':'))
{
    var portStr = urls.Split(':').Last().TrimEnd('/');
    if (int.TryParse(portStr, out var parsedPort))
    {
        httpPort = parsedPort;
        grpcPort = parsedPort + 1; // gRPC on next port
    }
}

// The sidecar's dapr.io/max-body-size, which the app can't read for itself: Helm sets both from dapr.maxBodySize.
var daprMaxBodyBytes = PayloadStoreConfig.ParseSize(builder.Configuration.GetValue("DAPRMQ_DAPR_MAX_BODY_SIZE", "16Mi")!);

// Application properties (proposals/done/pubsub-application-properties.md). Read before Kestrel is set up:
// enqueue-stream carries them as headers, so they size its header limit.
var propertiesConfig = new ApplicationPropertiesConfig
{
    MaxCount = builder.Configuration.GetValue("DAPRMQ_PROPERTIES_MAX_COUNT", 64),
    MaxBytes = builder.Configuration.GetValue("DAPRMQ_PROPERTIES_MAX_BYTES", 64 * 1024)
};

// A client that disappears without closing its connection leaves its streams open, and the server goes on
// renewing their locks. Pinging a quiet connection, and dropping one that doesn't answer, ends them.
var keepAlivePingDelay = TimeSpan.FromSeconds(builder.Configuration.GetValue("DAPRMQ_KEEPALIVE_PING_DELAY_SECONDS", 10));
var keepAlivePingTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("DAPRMQ_KEEPALIVE_PING_TIMEOUT_SECONDS", 10));

// On SIGTERM the server refuses new connections and tells Consume streams to move to another instance, then
// waits this long for calls still running before it cuts them off. The sidecar has to outlive it, as
// settling goes through it, and so does the pod: Helm sets all three.
builder.Services.Configure<HostOptions>(o =>
    o.ShutdownTimeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("DAPRMQ_SHUTDOWN_TIMEOUT_SECONDS", 30)));

builder.WebHost.UseKestrel(options =>
{
    options.Limits.Http2.KeepAlivePingDelay = keepAlivePingDelay;
    options.Limits.Http2.KeepAlivePingTimeout = keepAlivePingTimeout;

    // Properties at the cap, percent-encoded, as enqueue-stream headers: past Kestrel's 32 KiB default.
    options.Limits.MaxRequestHeadersTotalSize = Math.Max(options.Limits.MaxRequestHeadersTotalSize,
        ApplicationPropertyHeaders.MaxHeaderBytes(propertiesConfig));
    // Raising the sidecar's limit past Kestrel's 30 MB default has to raise this one with it.
    options.Limits.MaxRequestBodySize = Math.Max(options.Limits.MaxRequestBodySize ?? 0, daprMaxBodyBytes);

    // HTTP/1.1 endpoint for REST APIs
    options.ListenAnyIP(httpPort, listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http1;
    });

    // HTTP/2 endpoint for gRPC (no TLS required when HTTP/2 only)
    options.ListenAnyIP(grpcPort, listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http2;
    });
});

// Add CORS support for dashboard
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowDashboard", policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

// Each API request's actor calls run inside a delivery budget (never inside an actor turn):
// undelivered calls are retried for up to DELIVERY_RETRY_MAX_SECONDS (or the caller's shorter
// daprmq-retry-timeout); a delivered call runs until the caller goes away, its own deadline
// (daprmq-timeout / gRPC deadline), or the DELIVERY_ATTEMPT_MAX_SECONDS safety limit.
// See proposals/done/readiness-and-retries.md, section 3.
builder.Services.AddSingleton(new DeliveryBudgetOptions
{
    RetryMax = TimeSpan.FromSeconds(builder.Configuration.GetValue("DELIVERY_RETRY_MAX_SECONDS", 30)),
    AttemptMax = TimeSpan.FromSeconds(builder.Configuration.GetValue("DELIVERY_ATTEMPT_MAX_SECONDS", 100)),
});

// Add services to the container
builder.Services.AddControllers(o => o.Filters.Add<DeliveryBudgetFilter>()).AddDapr(builder => builder.UseGrpcChannelOptions(new GrpcChannelOptions()
{
    MaxReceiveMessageSize = 16 * 1024 * 1024,
    MaxSendMessageSize = 16 * 1024 * 1024
}));

// Add Dapr Client services globally (required for IActorProxyFactory used by gRPC)
builder.Services.AddDaprClient(dapr =>
{
    dapr.UseGrpcChannelOptions(new GrpcChannelOptions
    {
        MaxReceiveMessageSize = 16 * 1024 * 1024,
        MaxSendMessageSize = 16 * 1024 * 1024
    });
});

// Register Actor Proxy Factory explicitly (needed for DaprActorInvoker)
builder.Services.AddSingleton<Dapr.Actors.Client.IActorProxyFactory, Dapr.Actors.Client.ActorProxyFactory>();

// Add HttpClient services (required by HttpSinkActor)
builder.Services.AddHttpClient();

// Add gRPC services
builder.Services.AddGrpc(o => o.Interceptors.Add<DeliveryBudgetInterceptor>());

// Add gRPC reflection (allows introspection of services)
builder.Services.AddGrpcReflection();

// Configure actor settings
var actorConfig = new
{
    QueueActorTypeName = builder.Configuration.GetValue("QUEUE_ACTOR_TYPE_NAME", "QueueActor"),
    HttpSinkActorTypeName = builder.Configuration.GetValue("HTTP_SINK_ACTOR_TYPE_NAME", "HttpSinkActor"),
    BlobReaperActorTypeName = builder.Configuration.GetValue("BLOB_REAPER_ACTOR_TYPE_NAME", "BlobReaperActor"),
    TopicActorTypeName = builder.Configuration.GetValue("TOPIC_ACTOR_TYPE_NAME", "TopicActor"),
    ScheduleActorTypeName = builder.Configuration.GetValue("SCHEDULE_ACTOR_TYPE_NAME", "ScheduleActor"),
    SessionCoordinatorActorTypeName = builder.Configuration.GetValue("SESSION_COORDINATOR_ACTOR_TYPE_NAME", "SessionCoordinatorActor"),
    CatalogActorTypeName = builder.Configuration.GetValue("CATALOG_ACTOR_TYPE_NAME", "CatalogActor"),
    ScalingRegistryActorTypeName = builder.Configuration.GetValue("SCALING_REGISTRY_ACTOR_TYPE_NAME", ScalingRegistry.DefaultActorType)
};

// builder.Services.AddSingleton(actorConfig);

// Register QueueActorInvoker invoker (dedicated invoker for QueueActorInvoker operations)
builder.Services.AddSingleton<IQueueActorInvoker>(sp =>
    new QueueActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.QueueActorTypeName));

// Register HttpSinkActor invoker (dedicated invoker for HttpSinkActor operations)
builder.Services.AddSingleton<IHttpSinkActorInvoker>(sp =>
    new HttpSinkActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.HttpSinkActorTypeName));

// Register BlobReaperActor invoker (dedicated invoker for BlobReaperActor operations, used by QueueActor)
builder.Services.AddSingleton<IBlobReaperActorInvoker>(sp =>
    new BlobReaperActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.BlobReaperActorTypeName));

// Register TopicActor invoker (dedicated invoker for TopicActor operations)
builder.Services.AddSingleton<ITopicActorInvoker>(sp =>
    new TopicActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.TopicActorTypeName));

builder.Services.AddSingleton<IScheduleActorInvoker>(sp =>
    new ScheduleActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.ScheduleActorTypeName));

// Register SessionCoordinatorActor invoker (dedicated invoker for SessionCoordinatorActor
// operations, used by QueueActor to self-register a session actor into its directory)
builder.Services.AddSingleton<ISessionCoordinatorActorInvoker>(sp =>
    new SessionCoordinatorActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.SessionCoordinatorActorTypeName));

// A drained ConsumeSession stream's lease waits this long for the consumer's next stream, which then
// ends it and claims in one coordinator turn (see SessionReleaseHandoff). 0 turns it off.
builder.Services.AddSingleton(sp => new SessionReleaseHandoff(
    sp.GetRequiredService<ISessionCoordinatorActorInvoker>(),
    TimeSpan.FromMilliseconds(builder.Configuration.GetValue("DAPRMQ_SESSION_RELEASE_HANDOFF_MS", 500)),
    TimeProvider.System,
    sp.GetRequiredService<ILogger<SessionReleaseHandoff>>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionReleaseHandoff>());

// Register CatalogActor invoker (dedicated invoker for CatalogActor operations, used by CatalogRegistrar)
builder.Services.AddSingleton<ICatalogActorInvoker>(sp =>
    new CatalogActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.CatalogActorTypeName));

// Register QueueActorStateReader (used by SessionCoordinatorActor's eviction pass and lease-expiry
// check to read a session's item count via Dapr's actor-state data-plane API directly, bypassing
// actor activation - see QueueActorStateReader for why that matters for reads that specifically
// target idle, likely-cold sessions)
var daprHttpEndpoint = builder.Configuration.GetValue("DAPR_HTTP_ENDPOINT", "http://localhost:3500") ?? "http://localhost:3500";
builder.Services.AddSingleton<DaprMQ.IQueueActorStateReader>(sp =>
    new DaprMQ.QueueActorStateReader(
        sp.GetRequiredService<IHttpClientFactory>(),
        actorConfig.QueueActorTypeName,
        daprHttpEndpoint,
        actorConfig.SessionCoordinatorActorTypeName));

// Queue-depth read behind the worker's internal /internal/queue-depth endpoint (DaprMQ.Operator's
// KEDA scaler). Only meaningful on workers - see QueueDepthEndpoint.
builder.Services.AddSingleton<DaprMQ.IQueueDepthService>(sp =>
    new DaprMQ.QueueDepthService(sp.GetRequiredService<DaprMQ.IQueueActorStateReader>()));

// Catalog and admin reads behind the worker's internal /internal/admin/* endpoints (the admin console).
// Only meaningful on workers - see AdminReadEndpoints.
builder.Services.AddSingleton<IScalingRegistryActorInvoker>(sp =>
    new ScalingRegistryActorInvoker(
        sp.GetRequiredService<Dapr.Actors.Client.IActorProxyFactory>(),
        actorConfig.ScalingRegistryActorTypeName));
builder.Services.AddSingleton<DaprMQ.IScalingRegistryReadService>(sp =>
    new DaprMQ.ScalingRegistryReadService(
        sp.GetRequiredService<DaprMQ.IQueueActorStateReader>(), actorConfig.ScalingRegistryActorTypeName, TimeProvider.System));
builder.Services.AddSingleton<DaprMQ.ICatalogReadService>(sp =>
    new DaprMQ.CatalogReadService(sp.GetRequiredService<DaprMQ.IQueueActorStateReader>(), actorConfig.CatalogActorTypeName));
builder.Services.AddSingleton<DaprMQ.IAdminReadService>(sp =>
    new DaprMQ.AdminReadService(
        sp.GetRequiredService<DaprMQ.IQueueActorStateReader>(),
        new DaprMQ.AdminActorTypes
        {
            Queue = actorConfig.QueueActorTypeName,
            Topic = actorConfig.TopicActorTypeName,
            HttpSink = actorConfig.HttpSinkActorTypeName
        },
        sp.GetRequiredService<LockConfig>(),
        sp.GetRequiredService<IObjectStore>()));

// Register TopicActor tunables (global defaults - see TopicActorConfig)
builder.Services.AddSingleton(new TopicActorConfig
{
    RelayTickTimeoutMilliseconds = builder.Configuration.GetValue("DAPRMQ_TOPIC_RELAY_TIMEOUT_MS", 2000)
});
builder.Services.TryAddSingleton(TimeProvider.System);

// Register object store used to offload large item payloads (backed by a Dapr Binary Store component)
var objectStoreConfig = new ObjectStoreConfig
{
    StoreName = builder.Configuration.GetValue("DAPRMQ_BLOB_STORE_NAME", "daprmq-blobstore") ?? "daprmq-blobstore"
};
builder.Services.AddSingleton(objectStoreConfig);
builder.Services.AddDaprBinaryStoreClient();
builder.Services.AddSingleton<IObjectStore, DaprBinaryStoreObjectStore>();

// Storage rule of large-payload-offload.md: JSON over DAPRMQ_INLINE_MAX_BYTES goes to the Binary Store
// (0 turns offload off). Shared by the REST and gRPC APIs and HttpSinkActor.
// A buffered call returns a payload over DAPRMQ_INLINE_DELIVERY_MAX_BYTES as a claim token instead.
var payloadStoreConfig = new PayloadStoreConfig
{
    InlineMaxBytes = builder.Configuration.GetValue("DAPRMQ_INLINE_MAX_BYTES", 65536),
    DaprMaxBodyBytes = daprMaxBodyBytes,
    SegmentMaxBytes = builder.Configuration.GetValue("DAPRMQ_SEGMENT_MAX_BYTES", 2 * 1024 * 1024),
    InlineDeliveryMaxBytes = builder.Configuration.GetValue("DAPRMQ_INLINE_DELIVERY_MAX_BYTES", 4 * 1024 * 1024),
    // The largest payload any enqueue accepts; enqueue-stream raises Kestrel's body limit to this.
    ObjectMaxBytes = builder.Configuration.GetValue("DAPRMQ_OBJECT_MAX_BYTES", 1024L * 1024 * 1024)
};
payloadStoreConfig.Validate(daprMaxBodyBytes);
builder.Services.AddSingleton(payloadStoreConfig);
builder.Services.AddSingleton<IPayloadStore, PayloadStore>();

// Register ObjectClaimToken issuer, used in place of exposing raw BlobReferences to end users.
// Signing key defaults to a dev-only value - deployments must override DAPRMQ_OBJECT_CLAIM_SIGNING_KEY.
var objectClaimTokenSigningKey = builder.Configuration.GetValue("DAPRMQ_OBJECT_CLAIM_SIGNING_KEY", "daprmq-dev-only-object-claim-signing-key") ?? "daprmq-dev-only-object-claim-signing-key";
var objectClaimTokenConfig = new ObjectClaimTokenConfig
{
    SigningKey = System.Text.Encoding.UTF8.GetBytes(objectClaimTokenSigningKey),
    TokenTtl = TimeSpan.FromSeconds(builder.Configuration.GetValue("DAPRMQ_OBJECT_CLAIM_TOKEN_TTL_SECONDS", 86400))
};
builder.Services.AddSingleton(objectClaimTokenConfig);
builder.Services.AddSingleton<IObjectClaimTokenIssuer, ObjectClaimTokenIssuer>();

// Register the two-TTL blob reap schedule (backstop at item finalization, extension on download)
var blobReapConfig = new BlobReapConfig
{
    BackstopSeconds = builder.Configuration.GetValue("DAPRMQ_BLOB_REAP_BACKSTOP_SECONDS", 86400),
    PostDownloadSeconds = builder.Configuration.GetValue("DAPRMQ_BLOB_REAP_POST_DOWNLOAD_SECONDS", 86400)
};
builder.Services.AddSingleton(blobReapConfig);

// Register the idempotency-key dedup TTL (single global default, no per-request override)
var idempotencyConfig = new IdempotencyConfig
{
    TtlSeconds = builder.Configuration.GetValue("IDEMPOTENCY_KEY_TTL_SECONDS", 86400),
    UnloadAfterCommit = builder.Configuration.GetValue("IDEMPOTENCY_KEY_UNLOAD_AFTER_COMMIT", true)
};
builder.Services.AddSingleton(idempotencyConfig);

// Item-lock expiry is swept lazily (no reminder/timer), so these bound per-operation work and
// poison-message escalation rather than any background tick.
var lockConfig = new LockConfig
{
    MaxDeliveryCount = builder.Configuration.GetValue("DAPRMQ_MAX_DELIVERY_COUNT", 10),
    SweepBatchSize = builder.Configuration.GetValue("DAPRMQ_LOCK_SWEEP_BATCH_SIZE", 200)
};
builder.Services.AddSingleton(lockConfig);

// Message expiry (proposals/done/message-expiry.md). Validated here so a setting no request could satisfy
// fails startup rather than every enqueue.
var expiryConfig = new ExpiryConfig
{
    MinExpiryTtlSeconds = builder.Configuration.GetValue("DAPRMQ_MIN_EXPIRY_TTL_SECONDS", 600),
    DefaultExpiryTtlSeconds = builder.Configuration.GetValue("DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS", 31_536_000),
    DeadLetterExpiryTtlSeconds = builder.Configuration.GetValue("DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS", 2_419_200),
    ExpirySweepBatchSize = builder.Configuration.GetValue("DAPRMQ_EXPIRY_SWEEP_BATCH_SIZE", 200),
    DeadLetterOnExpiry = builder.Configuration.GetValue("DAPRMQ_DEADLETTER_ON_EXPIRY", false)
};
expiryConfig.Validate();
builder.Services.AddSingleton(expiryConfig);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MessageExpiryStamper>();

builder.Services.AddSingleton(propertiesConfig);

// Session directory timings (proposals/done/session-directory.md). Overridable mainly so tests can run
// the report/defer/evict cycle in seconds rather than minutes.
var sessionDirectoryConfig = new SessionDirectoryConfig
{
    ReportTick = TimeSpan.FromMilliseconds(builder.Configuration.GetValue("DAPRMQ_SESSION_REPORT_TICK_MS", 10_000)),
    EmptyDebounce = TimeSpan.FromMilliseconds(builder.Configuration.GetValue("DAPRMQ_SESSION_EMPTY_DEBOUNCE_MS", 30_000)),
    DeferralWindow = TimeSpan.FromMilliseconds(builder.Configuration.GetValue("DAPRMQ_SESSION_DEFERRAL_WINDOW_MS", 30_000)),
    Grace = TimeSpan.FromSeconds(builder.Configuration.GetValue("DAPRMQ_SESSION_EVICTION_GRACE_SECONDS", 600)),
    EvictionPeriod = TimeSpan.FromSeconds(builder.Configuration.GetValue("DAPRMQ_SESSION_EVICTION_PERIOD_SECONDS", 30))
};
builder.Services.AddSingleton(sessionDirectoryConfig);

// Add Swagger/OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new() { Title = "DaprMQ API (.NET)", Version = "v1" });
});

// Controls whether this instance exposes the public REST/gRPC API surface.
// Disabled on actor-hosting instances so only the gateway serves external requests.
var enableApi = builder.Configuration.GetValue<bool>("ENABLE_API", true);

// Register actors (conditionally based on environment variable)
var registerActors = builder.Configuration.GetValue<bool>("REGISTER_ACTORS", true);
if (registerActors)
{
    builder.Services.AddSingleton<DaprMQ.SidecarRestarts>();
    builder.Services.AddActors(options =>
    {
        options.Actors.RegisterActor<DaprMQ.QueueActor>(actorConfig.QueueActorTypeName);
        options.Actors.RegisterActor<DaprMQ.HttpSinkActor>(actorConfig.HttpSinkActorTypeName);
        options.Actors.RegisterActor<DaprMQ.BlobReaperActor>(actorConfig.BlobReaperActorTypeName);
        options.Actors.RegisterActor<DaprMQ.TopicActor>(actorConfig.TopicActorTypeName);
        options.Actors.RegisterActor<DaprMQ.ScheduleActor>(actorConfig.ScheduleActorTypeName);
        options.Actors.RegisterActor<DaprMQ.SessionCoordinatorActor>(actorConfig.SessionCoordinatorActorTypeName);
        options.Actors.RegisterActor<DaprMQ.CatalogActor>(actorConfig.CatalogActorTypeName);
        options.Actors.RegisterActor<DaprMQ.ScalingRegistryActor>(actorConfig.ScalingRegistryActorTypeName);

        // Configure actor runtime settings. Overridable for tests that need to force actors cold
        // deterministically (e.g. the reentrancy A -> B -> A hazard below only manifests when the
        // callee is actually deactivated) without waiting out the production default.
        var actorIdleTimeoutSeconds = builder.Configuration.GetValue<int>("ACTOR_IDLE_TIMEOUT_SECONDS", 60);
        options.ActorIdleTimeout = TimeSpan.FromSeconds(actorIdleTimeoutSeconds);
        var actorScanIntervalSeconds = builder.Configuration.GetValue<int?>("ACTOR_SCAN_INTERVAL_SECONDS");
        if (actorScanIntervalSeconds.HasValue)
        {
            options.ActorScanInterval = TimeSpan.FromSeconds(actorScanIntervalSeconds.Value);
        }

        // Reentrancy is off: no actor calls back into one that is calling it. It was once on because
        // session actors registered with their SessionCoordinatorActor on activation, so a coordinator
        // call to a cold session ran SessionCoordinatorActor -> QueueActor -> SessionCoordinatorActor.
        // Registration now happens after a method instead, and is skipped for the coordinator's own
        // SetSessionLease/ClearSessionLease. With reentrancy on, every call gets a fresh, empty state
        // tracker, so each one re-reads its state from the store; off, the cache lasts the activation.
        // An A -> B -> A chain added later deadlocks until the call times out - SessionReentrancyTests
        // covers the session one. See docs/ADR/0003-disable-actor-reentrancy.md.
        options.JsonSerializerOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, // Use camelCase instead of PascalCase
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // Skip null properties
            WriteIndented = false // Set to true only for debugging
        };
    });

    // Actors hand catalog entries to this worker-local registrar, which batches them to CatalogActor
    // shards in the background (see CatalogRegistrar).
    builder.Services.AddSingleton<CatalogRegistrar>(sp => new CatalogRegistrar(
        sp.GetRequiredService<ICatalogActorInvoker>(),
        TimeProvider.System,
        sp.GetRequiredService<ILogger<CatalogRegistrar>>()));
    builder.Services.AddSingleton<ICatalogRegistrar>(sp => sp.GetRequiredService<CatalogRegistrar>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CatalogRegistrar>());

    // Session actors tell this worker-local reporter whether they have work; it sends each
    // SessionCoordinatorActor only the lasting changes, in the background (see SessionActivityReporter).
    builder.Services.AddSingleton<SessionActivityReporter>(sp => new SessionActivityReporter(
        sp.GetRequiredService<ISessionCoordinatorActorInvoker>(),
        sp.GetRequiredService<SessionDirectoryConfig>(),
        TimeProvider.System,
        sp.GetRequiredService<ILogger<SessionActivityReporter>>()));
    builder.Services.AddSingleton<ISessionActivityReporter>(sp => sp.GetRequiredService<SessionActivityReporter>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<SessionActivityReporter>());
}
// No else needed - Dapr Client (from AddDapr) is sufficient for actor invocation

// Instance readiness: the sidecar is up and its actor runtime is connected to placement (and, on an
// actor-hosting instance, hosts QueueActor). Never depends on other instances: a gateway stays ready
// with no worker up. Served as grpc.health.v1.Health and /health/ready.
builder.Services.AddSingleton(new DaprReadinessOptions
{
    DaprHttpEndpoint = daprHttpEndpoint,
    RequiredActorType = registerActors ? actorConfig.QueueActorTypeName : null
});
var healthChecks = builder.Services.AddHealthChecks()
    .AddCheck<DaprReadinessHealthCheck>("dapr", tags: ["ready"], timeout: TimeSpan.FromSeconds(3));

// "Can queue operations be served?" (daprmq.DaprMQ.operations, /health/operations), for monitoring
// and clients that choose to wait. An instance hosting the queues answers from its own readiness; a
// gateway asks its workers, under a tag readiness never includes, so a worker outage doesn't take
// gateways out of rotation (proposals/done/readiness-and-retries.md, section 5).
var operationsTag = registerActors ? "ready" : "operations";
if (!registerActors)
{
    var workerAppId = builder.Configuration.GetValue<string>("WORKER_APP_ID");
    if (string.IsNullOrWhiteSpace(workerAppId))
    {
        throw new InvalidOperationException(
            "WORKER_APP_ID is required when REGISTER_ACTORS=false: the Dapr app-id of the workers, for the daprmq.DaprMQ.operations health signal");
    }

    builder.Services.AddSingleton(new OperationsHealthCheckOptions { DaprHttpEndpoint = daprHttpEndpoint, WorkerAppId = workerAppId });
    healthChecks.AddCheck<OperationsHealthCheck>("operations", tags: ["operations"], timeout: TimeSpan.FromSeconds(8));
}

builder.Services.AddGrpcHealthChecks(o =>
{
    // "" = whole server; the named service = the DaprMQ API surface
    o.Services.Map("", r => r.Tags.Contains("ready"));
    o.Services.Map("daprmq.DaprMQ", r => r.Tags.Contains("ready"));
    o.Services.Map("daprmq.DaprMQ.operations", r => r.Tags.Contains(operationsTag));
});
// Health.Watch is driven by the health-check publisher; its defaults (5 s delay / 30 s period)
// would make Watch slower than polling.
builder.Services.Configure<HealthCheckPublisherOptions>(o =>
{
    o.Delay = TimeSpan.Zero;
    o.Period = TimeSpan.FromSeconds(2);
});

var app = builder.Build();

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (registerActors)
{
    // A sidecar fetches this once, as it starts. Recorded before the answer, so before the sidecar can
    // send any actor call, which makes actors left in memory from before it start again (see DaprMQActor).
    var sidecarRestarts = app.Services.GetRequiredService<DaprMQ.SidecarRestarts>();
    app.Use((context, next) =>
    {
        if (context.Request.Path.Equals("/dapr/config", StringComparison.OrdinalIgnoreCase))
        {
            sidecarRestarts.Record();
        }
        return next(context);
    });
}

app.UseRouting();
app.UseCors("AllowDashboard");
app.UseAuthorization();

// Map the public REST/gRPC API surface (only needed on instances serving external requests)
if (enableApi)
{
    app.MapControllers();
    app.MapGrpcService<DaprMQGrpcService>();
    app.MapGrpcReflectionService();
}

// Map Dapr actor endpoints (only needed when hosting actors)
if (registerActors)
{
    app.MapActorsHandlers();
    app.MapQueueDepthEndpoint();
    app.MapAdminReadEndpoints();
    app.MapScalingRegistryEndpoints();
}

// Readiness is mapped on every instance (workers included), not just API-serving ones
app.MapGrpcHealthChecksService();
app.MapHealthChecks("/health/ready", new() { Predicate = r => r.Tags.Contains("ready") });
app.MapHealthChecks("/health/operations", new() { Predicate = r => r.Tags.Contains(operationsTag) });
if (registerActors)
{
    // What gateways invoke (via Dapr) for the operations signal; only where queues are hosted, so a
    // gateway can never answer it for itself.
    app.MapHealthChecks("/" + OperationsHealthCheck.WorkerRoute, new() { Predicate = r => r.Tags.Contains("ready") });
}

// Liveness: the process is up. Deliberately independent of Dapr so a placement outage doesn't
// make Kubernetes restart every pod.
app.MapGet("/health", () => new { status = "healthy", service = "daprmq-api-dotnet" });

app.Run();
