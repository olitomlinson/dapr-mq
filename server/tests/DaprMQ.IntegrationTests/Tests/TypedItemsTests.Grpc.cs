using DaprMQ.ApiServer.Grpc;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using GrpcEnqueueItem = DaprMQ.ApiServer.Grpc.EnqueueItem;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Typed items over gRPC: text in `payload`, raw bytes in `payload_bytes` (where HTTP uses
/// `payloadBase64`), and `content_type` on every delivered item.
/// </summary>
public partial class TypedItemsTests
{
    private GrpcService.DaprMQClient CreateGrpcClient()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var channel = GrpcChannel.ForAddress(fixture.GrpcUrl, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler(),
            MaxReceiveMessageSize = 16 * OneMiB,
            MaxSendMessageSize = 16 * OneMiB
        });
        return new GrpcService.DaprMQClient(channel);
    }

    private static bool IsText(Form form) => form.Field == "payload";

    private static GrpcEnqueueItem GrpcItem(Form form, string? sessionId = null)
    {
        var item = new GrpcEnqueueItem { Priority = 1 };
        if (IsText(form)) item.Payload = form.Value;
        else item.PayloadBytes = ByteString.CopyFrom(form.Bytes);
        if (form.ContentType != null) item.ContentType = form.ContentType;
        if (sessionId != null) item.SessionId = sessionId;
        return item;
    }

    private async Task GrpcEnqueueAsync(GrpcService.DaprMQClient client, string queueId, Form form, string? sessionId = null)
    {
        var response = await client.EnqueueAsync(new EnqueueRequest { QueueId = queueId, Items = { GrpcItem(form, sessionId) } });
        Assert.True(response.Success, response.Message);
    }

    /// <summary>A text item comes back in `payload`, a byte item in `payload_bytes`, with its content type.</summary>
    private static void AssertGrpcPayload(Form form, string text, ByteString bytes, bool isText, string contentType)
    {
        Assert.Equal(IsText(form), isText);
        if (IsText(form)) Assert.Equal(form.Value, text);
        else Assert.Equal(form.Bytes, bytes.ToByteArray());
        Assert.Equal(form.ExpectedContentType, contentType);
    }

    private static void AssertGrpcPayload(Form form, ItemPayload payload, string contentType) =>
        AssertGrpcPayload(form, payload.Payload, payload.PayloadBytes, payload.BodyCase == ItemPayload.BodyOneofCase.Payload, contentType);

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Grpc_Dequeue_ReturnsThePayloadInItsForm(Form form)
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-dequeue");
        await GrpcEnqueueAsync(client, queueId, form);

        var success = (await client.DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 })).Success;

        AssertGrpcPayload(form, Assert.Single(success.Payload), Assert.Single(success.ContentType));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Grpc_DequeueLocked_ReturnsThePayloadInItsForm(Form form)
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-locked");
        await GrpcEnqueueAsync(client, queueId, form);

        var success = (await client.DequeueLockedAsync(new DequeueLockedRequest { QueueId = queueId, Count = 1, TtlSeconds = 30 })).Success;

        AssertGrpcPayload(form, Assert.Single(success.Payload), Assert.Single(success.ContentType));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Grpc_Consume_DeliversThePayloadInItsForm(Form form)
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-consume");
        await GrpcEnqueueAsync(client, queueId, form);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var call = client.Consume(cancellationToken: cts.Token);
        await call.RequestStream.WriteAsync(new ConsumeRequest
        {
            Start = new ConsumeStart { QueueId = queueId, PrefetchCount = 1, LockTtlSeconds = 30 }
        });
        ConsumeDelivered? delivered = null;
        while (delivered == null && await call.ResponseStream.MoveNext(cts.Token))
        {
            if (call.ResponseStream.Current.PayloadCase == ConsumeResponse.PayloadOneofCase.Delivered)
                delivered = call.ResponseStream.Current.Delivered;
        }
        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = delivered!.LockId } });
        await call.RequestStream.CompleteAsync();

        AssertGrpcPayload(form, delivered.Payload, delivered.PayloadBytes,
            delivered.BodyCase == ConsumeDelivered.BodyOneofCase.Payload, delivered.ContentType);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Grpc_ConsumeSession_DeliversThePayloadInItsForm(Form form)
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-session");
        await GrpcEnqueueAsync(client, queueId, form, sessionId: "s1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var call = client.ConsumeSession(cancellationToken: cts.Token);
        await call.RequestStream.WriteAsync(new ConsumeSessionRequest
        {
            Start = new ConsumeSessionStart { QueueId = queueId, SessionId = "s1", LeaseSeconds = 30, PrefetchCount = 1 }
        });
        SessionDelivered? delivered = null;
        while (delivered == null && await call.ResponseStream.MoveNext(cts.Token))
        {
            if (call.ResponseStream.Current.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.Delivered)
                delivered = call.ResponseStream.Current.Delivered;
        }
        await call.RequestStream.CompleteAsync();

        AssertGrpcPayload(form, delivered!.Payload, delivered.PayloadBytes,
            delivered.BodyCase == SessionDelivered.BodyOneofCase.Payload, delivered.ContentType);
    }
}
