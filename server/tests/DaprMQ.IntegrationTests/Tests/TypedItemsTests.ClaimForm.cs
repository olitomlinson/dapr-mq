using DaprMQ.ApiServer.Grpc;
using Grpc.Core;
using Xunit;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// A claim token says which form its payload was sent in (payloadIsText), since the fetch returns only
/// the raw bytes: a consumer can then hand the payload on in its form, as the pub/sub component does.
/// </summary>
public partial class TypedItemsTests
{
    public static TheoryData<Form> ClaimedForms() => [Text(5 * OneMiB), Png(5 * OneMiB), TextAsBase64(5 * OneMiB)];

    [Theory]
    [MemberData(nameof(ClaimedForms))]
    public async Task ClaimToken_SaysWhetherThePayloadWasSentAsText(Form form)
    {
        var queueId = NewQueueId("claim-form");
        await EnqueueAsync(queueId, Item(form));

        var delivered = (await DequeueAsync(queueId))!.Value;

        Assert.True(delivered.TryGetProperty("objectClaimToken", out _));
        Assert.Equal(IsText(form), delivered.GetProperty("payloadIsText").GetBoolean());
    }

    [Fact]
    public async Task InlinePayload_HasNoPayloadIsText()
    {
        var queueId = NewQueueId("inline-form");
        await EnqueueAsync(queueId, Item(Text(200)));

        var delivered = (await DequeueAsync(queueId))!.Value;

        Assert.False(delivered.TryGetProperty("payloadIsText", out _));
    }

    [Theory]
    [MemberData(nameof(ClaimedForms))]
    public async Task Grpc_DequeueClaimToken_SaysWhetherThePayloadWasSentAsText(Form form)
    {
        var queueId = NewQueueId("grpc-claim-form");
        await EnqueueAsync(queueId, Item(form)); // over gRPC's 4 MiB message limit, so sent over HTTP

        var success = (await CreateGrpcClient().DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 })).Success;

        Assert.False(string.IsNullOrEmpty(Assert.Single(success.ObjectClaimToken)));
        Assert.Equal(IsText(form), Assert.Single(success.PayloadIsText));
    }

    [Theory]
    [MemberData(nameof(ClaimedForms))]
    public async Task Grpc_ConsumeClaimToken_SaysWhetherThePayloadWasSentAsText(Form form)
    {
        var queueId = NewQueueId("consume-claim-form");
        await EnqueueAsync(queueId, Item(form));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var call = CreateGrpcClient().Consume(cancellationToken: cts.Token);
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

        Assert.False(string.IsNullOrEmpty(delivered.ObjectClaimToken));
        Assert.Equal(IsText(form), delivered.PayloadIsText);
    }

    [Theory]
    [MemberData(nameof(ClaimedForms))]
    public async Task Grpc_ConsumeSessionClaimToken_SaysWhetherThePayloadWasSentAsText(Form form)
    {
        var queueId = NewQueueId("session-claim-form");
        var item = Item(form);
        item["sessionId"] = "s1";
        await EnqueueAsync(queueId, item);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var call = CreateGrpcClient().ConsumeSession(cancellationToken: cts.Token);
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

        Assert.False(string.IsNullOrEmpty(delivered!.ObjectClaimToken));
        Assert.Equal(IsText(form), delivered.PayloadIsText);
    }
}
