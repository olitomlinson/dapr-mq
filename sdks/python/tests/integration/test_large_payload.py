"""Phase 5 of proposals/done/large-payload-offload.md for the Python SDK: streaming enqueue and
dequeue over the HTTP endpoints, and claim-token payloads on buffered dequeue and Consume. Mirrors
the .NET SDK's LargePayloadTests."""

from __future__ import annotations

import asyncio
import contextlib
import json
import random

import pytest

from daprmq_client import (
    DaprMQClient,
    EnqueueItem,
    json_item,
    PayloadStream,
    QueueConsumer,
    QueueConsumerOptions,
    QueueMessageContext,
    ValidationError,
)

FIVE_MIB = 5 * 1024 * 1024


def big_json() -> dict:
    return {"data": "a" * FIVE_MIB}


async def read_all(payload: PayloadStream) -> bytes:
    async with payload:
        return await payload.read()


def data_length(body: bytes) -> int:
    return len(json.loads(body)["data"])


async def test_lp01_enqueue_stream_then_dequeue_stream_round_trips_binary(client: DaprMQClient, queue_id: str) -> None:
    payload = random.Random(1).randbytes(FIVE_MIB)

    enqueued = await client.enqueue_stream(queue_id, payload, "image/png", priority=2)
    assert enqueued.success

    result = await client.dequeue_stream(queue_id)
    assert result is not None and result.item is not None
    item = result.item
    assert (item.content_type, item.length, item.priority, item.delivery_count) == ("image/png", FIVE_MIB, 2, 1)
    assert await read_all(item) == payload
    await client.acknowledge(queue_id, item.lock_id)


async def test_lp02_dequeue_stream_empty_queue_returns_none(client: DaprMQClient, queue_id: str) -> None:
    assert await client.dequeue_stream(queue_id) is None


async def test_lp03_enqueue_stream_small_json_is_delivered_inline_by_dequeue_locked(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue_stream(queue_id, b'{"n":1}', "application/json")

    result = await client.dequeue_locked(queue_id)
    assert result is not None
    [item] = result.items
    assert item.text is None and item.bytes == b"{\"n\":1}"  # a stream's body is bytes
    assert item.decode_json() == {"n": 1}
    assert item.object_claim_token is None


async def test_lp04_dequeue_locked_over_the_delivery_cap_returns_a_claim_token_and_open_object_reads_it(
    client: DaprMQClient, queue_id: str
) -> None:
    await client.enqueue(queue_id, [json_item(big_json())])

    result = await client.dequeue_locked(queue_id)
    assert result is not None
    [item] = result.items
    assert item.text is None
    assert item.object_claim_token
    assert item.content_type == "application/json"
    assert item.payload_size > FIVE_MIB
    assert data_length(await read_all(await client.open_object(item.object_claim_token))) == FIVE_MIB


async def test_lp05_open_object_invalid_token_is_a_validation_error(client: DaprMQClient) -> None:
    with pytest.raises(ValidationError):
        await client.open_object("not-a-token")


async def test_lp06_consume_large_item_carries_a_token_and_open_payload_reads_either(
    client: DaprMQClient, queue_id: str
) -> None:
    await client.enqueue(queue_id, [json_item(big_json()), json_item({"n": 2})])

    async with contextlib.aclosing(client.consume(queue_id, prefetch_count=2)) as stream:
        big = await asyncio.wait_for(anext(stream), 30)
        small = await asyncio.wait_for(anext(stream), 30)

        assert big.text is None
        assert big.object_claim_token and big.content_type == "application/json"
        assert data_length(await read_all(await big.open_payload())) == FIVE_MIB
        assert small.object_claim_token is None
        assert json.loads(await read_all(await small.open_payload())) == {"n": 2}
        await big.ack()
        await small.ack()


async def test_lp07_consume_session_large_item_carries_a_token_and_open_payload_reads_it(
    client: DaprMQClient, queue_id: str
) -> None:
    await client.enqueue(queue_id, [json_item(big_json(), session_id="s1")])

    async with contextlib.aclosing(client.consume_session(queue_id, session_id="s1")) as stream:
        delivery = await asyncio.wait_for(anext(stream), 30)

        assert delivery.text is None and delivery.object_claim_token
        assert data_length(await read_all(await delivery.open_payload())) == FIVE_MIB
        await delivery.ack()


async def test_lp08_queue_consumer_handler_opens_a_large_payload(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue(queue_id, [json_item(big_json())])
    received: asyncio.Future[int] = asyncio.get_running_loop().create_future()

    async def handler(ctx: QueueMessageContext) -> None:
        length = data_length(await read_all(await ctx.open_payload()))
        if not received.done():
            received.set_result(length)

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(), handler):
        assert await asyncio.wait_for(received, 30) == FIVE_MIB


async def test_lp09_enqueue_stream_from_an_async_iterable_round_trips(client: DaprMQClient, queue_id: str) -> None:
    # No length up front: the body goes chunked.
    chunk = random.Random(2).randbytes(1024 * 1024)

    async def chunks():
        for _ in range(5):
            yield chunk

    await client.enqueue_stream(queue_id, chunks(), "application/octet-stream")

    result = await client.dequeue_stream(queue_id)
    assert result is not None and result.item is not None
    assert result.item.length == 5 * len(chunk)
    assert await read_all(result.item) == chunk * 5
    await client.acknowledge(queue_id, result.item.lock_id)
