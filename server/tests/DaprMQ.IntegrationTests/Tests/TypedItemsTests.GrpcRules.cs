using DaprMQ.ApiServer.Grpc;
using Grpc.Core;
using GrpcEnqueueItem = DaprMQ.ApiServer.Grpc.EnqueueItem;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>gRPC and HTTP agree on the form, claim tokens carry no payload, and the item is validated.</summary>
public partial class TypedItemsTests
{
    [Fact]
    public async Task Grpc_PayloadBytes_IsDeliveredOverHttpAsPayloadBase64()
    {
        var form = Png(200);
        var queueId = NewQueueId("grpc-to-http");
        await GrpcEnqueueAsync(CreateGrpcClient(), queueId, form);

        AssertDelivered(form, (await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task Http_PayloadBase64_IsDeliveredOverGrpcAsPayloadBytes()
    {
        var form = Png(200);
        var queueId = NewQueueId("http-to-grpc");
        await EnqueueAsync(queueId, Item(form));

        var success = (await CreateGrpcClient().DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 })).Success;

        AssertGrpcPayload(form, Assert.Single(success.Payload), Assert.Single(success.ContentType));
    }

    [Fact]
    public async Task Grpc_TextWithABinaryContentType_StaysText()
    {
        // The form is the field it was sent in, never worked out from the content type.
        var form = Text(200) with { ContentType = "application/octet-stream" };
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-text-binary-ct");
        await GrpcEnqueueAsync(client, queueId, form);

        var success = (await client.DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 })).Success;

        AssertGrpcPayload(form, Assert.Single(success.Payload), Assert.Single(success.ContentType));
    }

    [Fact]
    public async Task Grpc_OverTheDeliveryCap_IsAClaimTokenWithNoPayload()
    {
        var form = Png(5 * OneMiB);
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-token");
        await EnqueueAsync(queueId, Item(form)); // over gRPC's 4 MiB message limit, so sent over HTTP

        var success = (await client.DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 })).Success;

        Assert.Equal(ItemPayload.BodyOneofCase.None, Assert.Single(success.Payload).BodyCase);
        Assert.Equal("image/png", Assert.Single(success.ContentType));
        Assert.Equal(form.Bytes.Length, Assert.Single(success.PayloadSize));
        Assert.False(string.IsNullOrEmpty(Assert.Single(success.ObjectClaimToken)));
    }

    public static TheoryData<string, GrpcEnqueueItem> InvalidGrpcItems() => new()
    {
        { "neither payload field", new GrpcEnqueueItem { Priority = 1 } },
        { "content type too long", new GrpcEnqueueItem { Payload = "a", ContentType = "text/" + new string('x', 251) } },
    };

    [Theory]
    [MemberData(nameof(InvalidGrpcItems))]
    public async Task Grpc_Enqueue_AnInvalidItem_IsInvalidArgument(string _, GrpcEnqueueItem item)
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await CreateGrpcClient().EnqueueAsync(
            new EnqueueRequest { QueueId = NewQueueId("grpc-invalid"), Items = { item } }));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }
}
