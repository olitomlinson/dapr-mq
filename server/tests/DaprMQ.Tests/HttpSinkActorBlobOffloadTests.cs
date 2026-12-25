using System.Net;
using System.Text.Json;
using Dapr.Actors;
using Dapr.Actors.Runtime;
using Moq;
using Moq.Protected;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// Verifies HttpSinkActor delivers a reference (not dereferenced content) for offloaded items,
/// so a poll's HTTP POST body stays small regardless of the underlying object's size.
/// </summary>
public class HttpSinkActorBlobOffloadTests
{
    private Mock<IActorStateManager> CreateMockStateManager(Dictionary<string, object> stateData)
    {
        var mock = new Mock<IActorStateManager>();

        mock.Setup(m => m.GetStateAsync<HttpSinkActorState>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) => (HttpSinkActorState)stateData[key]);

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((string key, object value, CancellationToken ct) => { stateData[key] = value; return Task.CompletedTask; });

        mock.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        return mock;
    }

    [Fact]
    public async Task PollAndDeliver_OffloadedItem_SendsItsPayloadReadBackInline()
    {
        var initialState = new HttpSinkActorState
        {
            Url = "http://test.com/webhook",
            QueueActorId = "test-queue",
            MaxConcurrency = 10,
            LockTtlSeconds = 30,
            CurrentIntervalSeconds = 1
        };
        var stateData = new Dictionary<string, object> { ["sink-state"] = initialState };
        var mockStateManager = CreateMockStateManager(stateData);
        var mockQueueInvoker = new Mock<IQueueActorInvoker>();
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        var mockTimerManager = new Mock<ActorTimerManager>();
        var payloads = new Mock<IPayloadStore>();
        payloads.Setup(p => p.DeliverAsync("test-queue", It.Is<ITypedPayload>(i => i.Blob!.Key == "test-queue/obj-123"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveredPayload("{\"big\":true}", null, "application/json"));

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<DequeueLockedRequest>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = new List<DequeueLockedItem>
                {
                    new()
                    {
                        Payload = string.Empty,
                        Blob = new BlobRef("test-queue/obj-123", 12, IsText: true),
                        LockId = "lock-1",
                        Priority = 1,
                        LockExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds(),
                    }
                },
                IsEmpty = false,
                MaxConcurrencyReached = false
            });

        string? capturedBody = null;
        var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
        mockHttpMessageHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedBody = req.Content!.ReadAsStringAsync().Result)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var mockHttpClient = new HttpClient(mockHttpMessageHandler.Object);
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(mockHttpClient);

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
                It.IsAny<ActorId>(), "Acknowledge", It.IsAny<AcknowledgeRequest>()))
            .ReturnsAsync(new AcknowledgeResponse { Success = true });

        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).Returns(Task.CompletedTask);

        var testOptions = new ActorTestOptions { TimerManager = mockTimerManager.Object };
        var actorHost = ActorHost.CreateForTest<HttpSinkActor>(testOptions);
        var actor = new HttpSinkActor(actorHost, mockQueueInvoker.Object, mockHttpClientFactory.Object, Mock.Of<ICatalogRegistrar>(), payloads.Object);
        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, mockStateManager.Object);

        await actor.ReceiveReminderAsync("sink-poll", null!, TimeSpan.Zero, TimeSpan.FromSeconds(1));

        Assert.NotNull(capturedBody);
        using var document = JsonDocument.Parse(capturedBody!);
        var deliveredItem = JsonDocument.Parse(document.RootElement[0].GetProperty("payload").GetString()!).RootElement;
        Assert.Equal("application/json", document.RootElement[0].GetProperty("contentType").GetString());

        Assert.True(deliveredItem.GetProperty("big").GetBoolean());

        // 200 OK acknowledges every item in the batch, including blob-reference items - the
        // backstop reap TTL (scheduled on Acknowledge) gives the endpoint time to fetch the
        // object via GET /object/{token} before the reaper deletes it.
        mockQueueInvoker.Verify(m => m.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
            It.IsAny<ActorId>(), "Acknowledge", It.Is<AcknowledgeRequest>(r => r.LockId == "lock-1")), Times.Once);
    }

    [Fact]
    public async Task PollAndDeliver_ItemOverTheDeliveryCap_SendsAClaimTokenInsteadOfTheItem()
    {
        var initialState = new HttpSinkActorState
        {
            Url = "http://test.com/webhook",
            QueueActorId = "test-queue",
            MaxConcurrency = 10,
            LockTtlSeconds = 30,
            CurrentIntervalSeconds = 1
        };
        var stateData = new Dictionary<string, object> { ["sink-state"] = initialState };
        var mockStateManager = CreateMockStateManager(stateData);
        var mockQueueInvoker = new Mock<IQueueActorInvoker>();
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        var mockTimerManager = new Mock<ActorTimerManager>();
        var payloads = new Mock<IPayloadStore>();
        payloads.Setup(p => p.DeliverAsync("test-queue", It.Is<ITypedPayload>(i => i.Blob!.Key == "test-queue/obj-123"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveredPayload(null, null, "application/json", "claim-token-123", 5_000_000, PayloadIsText: true));

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<DequeueLockedRequest>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = new List<DequeueLockedItem>
                {
                    new()
                    {
                        Payload = string.Empty,
                        Blob = new BlobRef("test-queue/obj-123", 12, IsText: true),
                        LockId = "lock-1",
                        Priority = 1,
                        LockExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds(),
                    }
                },
                IsEmpty = false,
                MaxConcurrencyReached = false
            });

        string? capturedBody = null;
        var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
        mockHttpMessageHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedBody = req.Content!.ReadAsStringAsync().Result)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var mockHttpClient = new HttpClient(mockHttpMessageHandler.Object);
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(mockHttpClient);

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
                It.IsAny<ActorId>(), "Acknowledge", It.IsAny<AcknowledgeRequest>()))
            .ReturnsAsync(new AcknowledgeResponse { Success = true });

        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).Returns(Task.CompletedTask);

        var testOptions = new ActorTestOptions { TimerManager = mockTimerManager.Object };
        var actorHost = ActorHost.CreateForTest<HttpSinkActor>(testOptions);
        var actor = new HttpSinkActor(actorHost, mockQueueInvoker.Object, mockHttpClientFactory.Object, Mock.Of<ICatalogRegistrar>(), payloads.Object);
        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, mockStateManager.Object);

        await actor.ReceiveReminderAsync("sink-poll", null!, TimeSpan.Zero, TimeSpan.FromSeconds(1));

        Assert.NotNull(capturedBody);
        using var document = JsonDocument.Parse(capturedBody!);
        var delivered = document.RootElement[0];

        Assert.False(delivered.TryGetProperty("item", out var item) && item.ValueKind != JsonValueKind.Null);
        Assert.Equal("claim-token-123", delivered.GetProperty("objectClaimToken").GetString());
        Assert.True(delivered.GetProperty("payloadIsText").GetBoolean());
        Assert.Equal(5_000_000, delivered.GetProperty("payloadSize").GetInt64());
        Assert.Equal("application/json", delivered.GetProperty("contentType").GetString());

        // 200 OK acknowledges every item in the batch, including blob-reference items - the
        // backstop reap TTL (scheduled on Acknowledge) gives the endpoint time to fetch the
        // object via GET /object/{token} before the reaper deletes it.
        mockQueueInvoker.Verify(m => m.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
            It.IsAny<ActorId>(), "Acknowledge", It.Is<AcknowledgeRequest>(r => r.LockId == "lock-1")), Times.Once);
    }

    [Fact]
    public async Task PollAndDeliver_NormalItem_SendsInlineContentUnchanged()
    {
        var initialState = new HttpSinkActorState
        {
            Url = "http://test.com/webhook",
            QueueActorId = "test-queue",
            MaxConcurrency = 10,
            LockTtlSeconds = 30,
            CurrentIntervalSeconds = 1
        };
        var stateData = new Dictionary<string, object> { ["sink-state"] = initialState };
        var mockStateManager = CreateMockStateManager(stateData);
        var mockQueueInvoker = new Mock<IQueueActorInvoker>();
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        var mockTimerManager = new Mock<ActorTimerManager>();

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<DequeueLockedRequest>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = new List<DequeueLockedItem>
                {
                    new()
                    {
                        Payload = "{\"task\":\"send_email\"}",
                        LockId = "lock-2",
                        Priority = 1,
                        LockExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds()
                    }
                },
                IsEmpty = false,
                MaxConcurrencyReached = false
            });

        string? capturedBody = null;
        var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
        mockHttpMessageHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedBody = req.Content!.ReadAsStringAsync().Result)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var mockHttpClient = new HttpClient(mockHttpMessageHandler.Object);
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(mockHttpClient);

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
                It.IsAny<ActorId>(), "Acknowledge", It.IsAny<AcknowledgeRequest>()))
            .ReturnsAsync(new AcknowledgeResponse { Success = true });

        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).Returns(Task.CompletedTask);

        var testOptions = new ActorTestOptions { TimerManager = mockTimerManager.Object };
        var actorHost = ActorHost.CreateForTest<HttpSinkActor>(testOptions);
        var actor = new HttpSinkActor(actorHost, mockQueueInvoker.Object, mockHttpClientFactory.Object, Mock.Of<ICatalogRegistrar>());
        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, mockStateManager.Object);

        await actor.ReceiveReminderAsync("sink-poll", null!, TimeSpan.Zero, TimeSpan.FromSeconds(1));

        Assert.NotNull(capturedBody);
        using var document = JsonDocument.Parse(capturedBody!);
        var deliveredItem = JsonDocument.Parse(document.RootElement[0].GetProperty("payload").GetString()!).RootElement;
        Assert.Equal("application/json", document.RootElement[0].GetProperty("contentType").GetString());
        Assert.Equal("send_email", deliveredItem.GetProperty("task").GetString());
    }

    [Fact]
    public async Task PollAndDeliver_SendsEachItemsApplicationProperties()
    {
        var initialState = new HttpSinkActorState
        {
            Url = "http://test.com/webhook",
            QueueActorId = "test-queue",
            MaxConcurrency = 10,
            LockTtlSeconds = 30,
            CurrentIntervalSeconds = 1
        };
        var stateData = new Dictionary<string, object> { ["sink-state"] = initialState };
        var mockStateManager = CreateMockStateManager(stateData);
        var mockQueueInvoker = new Mock<IQueueActorInvoker>();
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        var mockTimerManager = new Mock<ActorTimerManager>();

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<DequeueLockedRequest>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = new List<DequeueLockedItem>
                {
                    new()
                    {
                        Payload = "{\"task\":\"send_email\"}",
                        LockId = "lock-2",
                        ApplicationProperties = new Dictionary<string, string> { ["tenant"] = "acme" },
                        Priority = 1,
                        LockExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeSeconds()
                    }
                },
                IsEmpty = false,
                MaxConcurrencyReached = false
            });

        string? capturedBody = null;
        var mockHttpMessageHandler = new Mock<HttpMessageHandler>();
        mockHttpMessageHandler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedBody = req.Content!.ReadAsStringAsync().Result)
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        var mockHttpClient = new HttpClient(mockHttpMessageHandler.Object);
        mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(mockHttpClient);

        mockQueueInvoker.Setup(m => m.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
                It.IsAny<ActorId>(), "Acknowledge", It.IsAny<AcknowledgeRequest>()))
            .ReturnsAsync(new AcknowledgeResponse { Success = true });

        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).Returns(Task.CompletedTask);

        var testOptions = new ActorTestOptions { TimerManager = mockTimerManager.Object };
        var actorHost = ActorHost.CreateForTest<HttpSinkActor>(testOptions);
        var actor = new HttpSinkActor(actorHost, mockQueueInvoker.Object, mockHttpClientFactory.Object, Mock.Of<ICatalogRegistrar>());
        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, mockStateManager.Object);

        await actor.ReceiveReminderAsync("sink-poll", null!, TimeSpan.Zero, TimeSpan.FromSeconds(1));

        Assert.NotNull(capturedBody);
        using var document = JsonDocument.Parse(capturedBody!);
        var properties = document.RootElement[0].GetProperty("applicationProperties");
        Assert.Equal("acme", properties.GetProperty("tenant").GetString());
    }
}
