"""The SDK must receive a Consume delivery larger than gRPC's default 4 MB message limit. The largest
payload delivered inline is 4 MiB (DAPRMQ_INLINE_DELIVERY_MAX_BYTES); with its frame around it, the
message passes 4 MB. Mirrors the .NET SDK's TransportLimitTests."""

from __future__ import annotations

import asyncio

from daprmq_client import DaprMQClient, EnqueueItem, json_item, QueueConsumer, QueueConsumerOptions, QueueMessageContext


async def test_tl01_consume_delivers_an_item_at_the_delivery_cap(client: DaprMQClient, queue_id: str) -> None:
    # {"data":"..."} adds 11 bytes, so the payload is exactly the delivery cap.
    data_length = 4 * 1024 * 1024 - 11
    # The SDK's own channel, with no options from the test.
    await client.enqueue(queue_id, [json_item({"data": "a" * data_length})])
    received: asyncio.Future[int] = asyncio.get_running_loop().create_future()

    async def handler(ctx: QueueMessageContext) -> None:
        if not received.done():
            received.set_result(len(ctx.decode_json()["data"]))

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(), handler):
        assert await asyncio.wait_for(received, 30) == data_length
