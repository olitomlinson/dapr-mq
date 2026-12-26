using System.Text.Json;
using System.Net;
using DaprMQ.Client.Exceptions;
using Grpc.Net.Client;

namespace DaprMQ.Client.Tests;

public class DaprMQClientTests
{
    private static DaprMQClient CreateClient(FakeHttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") };
        var grpcChannel = GrpcChannel.ForAddress("http://localhost:5001");
        return new DaprMQClient(httpClient, grpcChannel);
    }

    // ---- Enqueue ----

    [Fact]
    public async Task EnqueueAsync_Success_MapsResponse()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"Enqueued 1 items to queue my-queue","itemsEnqueued":1,"itemsDeduplicated":0}""");
        var client = CreateClient(handler);

        var result = await client.EnqueueAsync("my-queue", [EnqueueItemDto.Json(new { task = "send_email" }, Priority: 0, SessionId: "order-42")]);

        Assert.True(result.Success);
        Assert.Equal(1, result.ItemsEnqueued);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://localhost:5000/queue/my-queue/enqueue", handler.LastRequest.RequestUri!.ToString());
        Assert.Contains("\"sessionId\":\"order-42\"", handler.LastRequestBody);
        Assert.Contains("\"priority\":0", handler.LastRequestBody);
    }

    [Fact]
    public async Task EnqueueAsync_Json_SendsPayloadText()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsEnqueued":1,"itemsDeduplicated":0}""");

        await CreateClient(handler).EnqueueAsync("q", [EnqueueItemDto.Json(new { orderId = 42 })]);

        var item = JsonDocument.Parse(handler.LastRequestBody!).RootElement.GetProperty("items")[0];
        Assert.Equal("""{"orderId":42}""", item.GetProperty("payload").GetString());
        Assert.False(item.TryGetProperty("payloadBase64", out var b64) && b64.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task EnqueueAsync_Bytes_SendsPayloadBase64AndContentType()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsEnqueued":1,"itemsDeduplicated":0}""");

        await CreateClient(handler).EnqueueAsync("q", [new EnqueueItemDto { Bytes = [1, 2, 3], ContentType = "image/png" }]);

        var item = JsonDocument.Parse(handler.LastRequestBody!).RootElement.GetProperty("items")[0];
        Assert.Equal("AQID", item.GetProperty("payloadBase64").GetString());
        Assert.Equal("image/png", item.GetProperty("contentType").GetString());
        Assert.False(item.TryGetProperty("payload", out var text) && text.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task DequeueLockedAsync_MapsPayloadFormsAndContentType()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"items":[{"payload":"hi","contentType":"text/plain","priority":1,"lockId":"L1","lockExpiresAt":1},{"payloadBase64":"AQID","contentType":"image/png","priority":1,"lockId":"L2","lockExpiresAt":1}],"locked":false}""");

        var result = await CreateClient(handler).DequeueLockedAsync("q", count: 2);

        Assert.Equal("hi", result!.Items[0].Text);
        Assert.Null(result.Items[0].Bytes);
        Assert.Equal("text/plain", result.Items[0].ContentType);
        Assert.Null(result.Items[1].Text);
        Assert.Equal([1, 2, 3], result.Items[1].Bytes);
        Assert.Equal("image/png", result.Items[1].ContentType);
    }

    [Fact]
    public async Task EnqueueAsync_ExpiryTtlSeconds_IsSent()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsEnqueued":1,"itemsDeduplicated":0}""");
        var client = CreateClient(handler);

        await client.EnqueueAsync("q", [EnqueueItemDto.Json(new { }, ExpiryTtlSeconds: 3600)]);

        Assert.Contains("\"expiryTtlSeconds\":3600", handler.LastRequestBody);
    }

    [Fact]
    public async Task DequeueLockedAsync_MapsEachItemsExpiry()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"items":[{"payload":"{}","priority":0,"lockId":"L1","lockExpiresAt":123.0,"expiryAt":1800003600.0,"expiryTtlSeconds":3600,"originalExpiryTtlSeconds":600},{"payload":"{}","priority":0,"lockId":"L2","lockExpiresAt":123.0}],"locked":false}""");
        var client = CreateClient(handler);

        var result = await client.DequeueLockedAsync("q", count: 2);

        Assert.Equal(1_800_003_600, result!.Items[0].ExpiryAt);
        Assert.Equal(3600, result.Items[0].ExpiryTtlSeconds);
        Assert.Equal(600, result.Items[0].OriginalExpiryTtlSeconds);
        Assert.Null(result.Items[1].ExpiryAt);
        Assert.Null(result.Items[1].ExpiryTtlSeconds);
        Assert.Null(result.Items[1].OriginalExpiryTtlSeconds);
    }

    [Fact]
    public async Task EnqueueAsync_DeliverAt_IsSentAsIso8601Utc()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsEnqueued":0,"itemsScheduled":1,"scheduleIds":["1794218700.0.k3Jq9xZ2LmA"]}""");
        var client = CreateClient(handler);

        await client.EnqueueAsync("q", [EnqueueItemDto.Json(new { }, DeliverAt: new DateTimeOffset(2026, 11, 9, 11, 5, 0, TimeSpan.FromHours(1)))]);

        Assert.Contains("\"deliverAt\":\"2026-11-09T10:05:00\u002B00:00\"", handler.LastRequestBody);
    }

    [Fact]
    public async Task EnqueueAsync_Scheduled_MapsScheduleIds()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsEnqueued":0,"itemsScheduled":2,"scheduleIds":["a","b"]}""");
        var client = CreateClient(handler);

        var result = await client.EnqueueAsync("q", [EnqueueItemDto.Json(new { }, DeliverAt: DateTimeOffset.UtcNow.AddHours(1)), EnqueueItemDto.Json(new { })]);

        Assert.Equal(2, result.ItemsScheduled);
        Assert.Equal(["a", "b"], result.ScheduleIds);
    }

    [Fact]
    public async Task EnqueueAsync_Immediate_HasNoScheduleIds()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsEnqueued":1,"itemsDeduplicated":0}""");
        var client = CreateClient(handler);

        var result = await client.EnqueueAsync("q", [EnqueueItemDto.Json(new { })]);

        Assert.Equal(0, result.ItemsScheduled);
        Assert.Null(result.ScheduleIds);
    }

    // ---- CancelScheduled ----

    [Fact]
    public async Task CancelScheduledAsync_SendsDeleteToTheScheduledPath()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"success":true}""");
        var client = CreateClient(handler);

        await client.CancelScheduledAsync("my queue", "1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI");

        Assert.Equal(HttpMethod.Delete, handler.LastRequest!.Method);
        Assert.Equal("http://localhost:5000/queue/my%20queue/scheduled/1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI", handler.LastRequest.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task EnqueueAsync_413_ThrowsPayloadTooLargeExceptionWithTheServersAdvice()
    {
        var client = CreateClient(new FakeHttpMessageHandler(HttpStatusCode.RequestEntityTooLarge,
            """{"message":"raise dapr.maxBodySize","success":false,"errorCode":"PAYLOAD_TOO_LARGE"}"""));

        var ex = await Assert.ThrowsAsync<PayloadTooLargeException>(() => client.EnqueueAsync("q", [EnqueueItemDto.Json(new { })]));

        Assert.Equal("raise dapr.maxBodySize", ex.Message);
    }

    [Fact]
    public async Task CancelScheduledAsync_404_ThrowsScheduleNotFoundException()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NotFound,
            """{"message":"Scheduled item not found","success":false,"errorCode":"SCHEDULE_NOT_FOUND"}""");
        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<ScheduleNotFoundException>(() => client.CancelScheduledAsync("q", "1.0.x"));

        Assert.Equal("SCHEDULE_NOT_FOUND", ex.ErrorCode);
    }

    [Fact]
    public async Task CancelScheduledAsync_400_ThrowsValidationException()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.BadRequest, """{"message":"Malformed scheduleId","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ValidationException>(() => client.CancelScheduledAsync("q", "garbage"));
    }

    [Fact]
    public async Task EnqueueAsync_400_ThrowsValidationException()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.BadRequest, """{"message":"bad item","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<ValidationException>(() => client.EnqueueAsync("q", [EnqueueItemDto.Json(new { })]));
    }

    // ---- DequeueLocked ----

    [Fact]
    public async Task DequeueLockedAsync_Success_SendsHeadersAndMapsItems()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"items":[{"payload":"{\"task\":\"x\"}","priority":0,"lockId":"L1","lockExpiresAt":123.0}],"locked":false}""");
        var client = CreateClient(handler);

        var result = await client.DequeueLockedAsync("q", count: 5, lockTtlSeconds: 60, leaseId: "lease-1");

        Assert.NotNull(result);
        Assert.Single(result!.Items);
        Assert.Equal("L1", result.Items[0].LockId);
        Assert.Equal("true", handler.LastRequest!.Headers.GetValues("daprmq-require-ack").First());
        Assert.Equal("5", handler.LastRequest.Headers.GetValues("daprmq-count").First());
        Assert.Equal("60", handler.LastRequest.Headers.GetValues("daprmq-ttl-seconds").First());
        Assert.Equal("lease-1", handler.LastRequest.Headers.GetValues("daprmq-lease-id").First());
    }

    [Fact]
    public async Task DequeueLockedAsync_CompetingConsumers_SendsHeaderOnlyWhenEnabled()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NoContent);
        var client = CreateClient(handler);

        await client.DequeueLockedAsync("q");
        Assert.False(handler.LastRequest!.Headers.Contains("daprmq-allow-competing-consumers"));

        await client.DequeueLockedAsync("q", allowCompetingConsumers: true);
        Assert.Equal("true", handler.LastRequest!.Headers.GetValues("daprmq-allow-competing-consumers").First());
    }

    [Fact]
    public async Task DequeueLockedAsync_204_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NoContent);
        var client = CreateClient(handler);

        var result = await client.DequeueLockedAsync("q");

        Assert.Null(result);
    }

    [Fact]
    public async Task DequeueLockedAsync_423_ReturnsLockedResult()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.Locked, """{"message":"locked","lockExpiresAt":999.0}""");
        var client = CreateClient(handler);

        var result = await client.DequeueLockedAsync("q");

        Assert.NotNull(result);
        Assert.True(result!.Locked);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task DequeueLockedAsync_410_ThrowsSessionLeaseExpired()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.Gone, """{"message":"lease expired","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<SessionLeaseExpiredException>(() => client.DequeueLockedAsync("q", leaseId: "stale"));
    }

    // ---- Acknowledge ----

    [Fact]
    public async Task AcknowledgeAsync_Success_SendsLeaseIdHeader()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"success":true,"message":"ok","itemsAcknowledged":1}""");
        var client = CreateClient(handler);

        await client.AcknowledgeAsync("q", "L1", leaseId: "lease-1");

        Assert.Equal("lease-1", handler.LastRequest!.Headers.GetValues("daprmq-lease-id").First());
        Assert.Contains("\"lockId\":\"L1\"", handler.LastRequestBody);
    }

    [Theory]
    [InlineData("LOCK_NOT_FOUND", typeof(LockNotFoundException))]
    [InlineData("LOCK_EXPIRED", typeof(LockExpiredException))]
    [InlineData("SESSION_LEASE_EXPIRED", typeof(SessionLeaseExpiredException))]
    [InlineData("INVALID_LEASE_ID", typeof(InvalidLeaseIdException))]
    public async Task AcknowledgeAsync_MapsErrorCodeToTypedException(string errorCode, Type expectedException)
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.BadRequest,
            $$"""{"success":false,"message":"failed","errorCode":"{{errorCode}}"}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync(expectedException, () => client.AcknowledgeAsync("q", "L1"));
    }

    // ---- ExtendLock ----

    [Fact]
    public async Task ExtendLockAsync_Success_SendsBody()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"newExpiresAt":123,"lockId":"L1"}""");
        var client = CreateClient(handler);

        await client.ExtendLockAsync("q", "L1", 30);

        Assert.Contains("\"additionalTtlSeconds\":30", handler.LastRequestBody);
    }

    [Fact]
    public async Task ExtendLockAsync_410_ThrowsLockExpired()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.Gone, """{"message":"expired","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<LockExpiredException>(() => client.ExtendLockAsync("q", "L1", 30));
    }

    // ---- DeadLetter ----

    [Fact]
    public async Task DeadLetterAsync_Success()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"success":true,"message":"moved","dlqId":"q-deadletter"}""");
        var client = CreateClient(handler);

        await client.DeadLetterAsync("q", "L1");
    }

    [Fact]
    public async Task DeadLetterAsync_ErrorCode_ThrowsTypedException()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NotFound,
            """{"success":false,"message":"not found","errorCode":"LOCK_NOT_FOUND"}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<LockNotFoundException>(() => client.DeadLetterAsync("q", "L1"));
    }

    // ---- AcknowledgeBatch ----

    [Fact]
    public async Task AcknowledgeBatchAsync_Success_ReturnsAnOutcomePerLock()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"ok","itemsAcknowledged":1,"results":[{"lockId":"L1","outcome":"ACKNOWLEDGED"},{"lockId":"L2","outcome":"LOCK_EXPIRED"}]}""");
        var client = CreateClient(handler);

        var result = await client.AcknowledgeBatchAsync("q", ["L1", "L2"], leaseId: "lease-1");

        Assert.Equal(1, result.ItemsAcknowledged);
        Assert.Equal([new LockAcknowledgeResult("L1", AcknowledgeOutcomes.Acknowledged), new LockAcknowledgeResult("L2", AcknowledgeOutcomes.LockExpired)], result.Results);
        Assert.EndsWith("/queue/q/acknowledge-batch", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal("lease-1", handler.LastRequest.Headers.GetValues("daprmq-lease-id").Single());
        Assert.Equal("""{"lockIds":["L1","L2"]}""", handler.LastRequestBody);
    }

    [Theory]
    [InlineData(HttpStatusCode.Gone, "SESSION_LEASE_EXPIRED", typeof(SessionLeaseExpiredException))]
    [InlineData(HttpStatusCode.BadRequest, "INVALID_LEASE_ID", typeof(InvalidLeaseIdException))]
    [InlineData(HttpStatusCode.BadRequest, "VALIDATION_ERROR", typeof(ValidationException))]
    public async Task AcknowledgeBatchAsync_WholeCallError_ThrowsTypedException(HttpStatusCode status, string errorCode, Type expected)
    {
        var handler = new FakeHttpMessageHandler(status,
            $$"""{"success":false,"message":"nope","itemsAcknowledged":0,"results":[],"errorCode":"{{errorCode}}"}""");
        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAnyAsync<DaprMQException>(() => client.AcknowledgeBatchAsync("q", ["L1"]));

        Assert.IsType(expected, ex);
    }

    // ---- Nack ----

    [Fact]
    public async Task NackAsync_Success_ReturnsResult()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"requeued","deadLettered":false,"deliveryCount":2}""");
        var client = CreateClient(handler);

        var result = await client.NackAsync("q", "L1", leaseId: "lease-1");

        Assert.False(result.DeadLettered);
        Assert.Equal(2, result.DeliveryCount);
        Assert.Null(result.DlqId);
        Assert.EndsWith("/queue/q/nack", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Equal("lease-1", handler.LastRequest.Headers.GetValues("daprmq-lease-id").Single());
    }

    [Fact]
    public async Task NackAsync_DeadLettered_ReturnsDlqId()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"success":true,"message":"dead-lettered","deadLettered":true,"deliveryCount":11,"dlqId":"q-deadletter"}""");
        var client = CreateClient(handler);

        var result = await client.NackAsync("q", "L1");

        Assert.True(result.DeadLettered);
        Assert.Equal("q-deadletter", result.DlqId);
    }

    [Fact]
    public async Task NackAsync_ErrorCode_ThrowsTypedException()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.Gone,
            """{"success":false,"message":"expired","errorCode":"LOCK_EXPIRED"}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<LockExpiredException>(() => client.NackAsync("q", "L1"));
    }

    // ---- Sessions ----

    [Fact]
    public async Task AcceptSessionAsync_Success_MapsResponse()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK,
            """{"sessionId":"order-42","leaseId":"lease-1","leaseExpiresAt":1780000200.0}""");
        var client = CreateClient(handler);

        var lease = await client.AcceptSessionAsync("q", "order-42", 30);

        Assert.NotNull(lease);
        Assert.Equal("order-42", lease!.SessionId);
        Assert.Equal("lease-1", lease.LeaseId);
        Assert.Equal("http://localhost:5000/queue/q/sessions/accept", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task AcceptSessionAsync_204_ReturnsNull()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.NoContent);
        var client = CreateClient(handler);

        Assert.Null(await client.AcceptSessionAsync("q"));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, typeof(SessionNotFoundException))]
    [InlineData(HttpStatusCode.Locked, typeof(SessionLockedException))]
    [InlineData(HttpStatusCode.BadGateway, typeof(SessionActorUnavailableException))]
    [InlineData(HttpStatusCode.BadRequest, typeof(ValidationException))]
    public async Task AcceptSessionAsync_MapsStatusToTypedException(HttpStatusCode status, Type expectedException)
    {
        var handler = new FakeHttpMessageHandler(status, """{"message":"failed","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync(expectedException, () => client.AcceptSessionAsync("q", "order-42"));
    }

    [Fact]
    public async Task RenewSessionLeaseAsync_Success()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"newExpiresAt":1780000230.0}""");
        var client = CreateClient(handler);

        var lease = await client.RenewSessionLeaseAsync("q", "order-42", "lease-1", 30);

        Assert.Equal(1780000230.0, lease.LeaseExpiresAt);
        Assert.Equal("http://localhost:5000/queue/q/sessions/order-42/renew", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task RenewSessionLeaseAsync_410_ThrowsSessionLeaseExpired()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.Gone, """{"message":"expired","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<SessionLeaseExpiredException>(() => client.RenewSessionLeaseAsync("q", "order-42", "lease-1"));
    }

    [Fact]
    public async Task ReleaseSessionAsync_Success()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.OK, """{"success":true}""");
        var client = CreateClient(handler);

        await client.ReleaseSessionAsync("q", "order-42", "lease-1");

        Assert.Equal("http://localhost:5000/queue/q/sessions/order-42/release", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task ReleaseSessionAsync_400_ThrowsInvalidLeaseId()
    {
        var handler = new FakeHttpMessageHandler(HttpStatusCode.BadRequest, """{"message":"bad lease","success":false}""");
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<InvalidLeaseIdException>(() => client.ReleaseSessionAsync("q", "order-42", "wrong"));
    }
}
