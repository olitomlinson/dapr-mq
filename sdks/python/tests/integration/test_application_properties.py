"""AP-01..AP-03 from sdks/testing/INTEGRATION_TESTS.md: application properties through the Python SDK."""

from __future__ import annotations

import contextlib

import pytest

from daprmq_client import DaprMQClient, EnqueueItem, ValidationError

PROPS = {"tenant": "acme", "greeting": "héllo ✓"}


async def test_ap01_properties_reach_dequeue_locked_and_consume(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue(queue_id, [EnqueueItem(item={"seq": 1}, application_properties=PROPS), EnqueueItem(item={"seq": 2})])

    locked = await client.dequeue_locked(queue_id, count=2, allow_competing_consumers=True)
    assert locked is not None
    assert locked.items[0].application_properties == PROPS
    assert locked.items[1].application_properties == {}
    for item in locked.items:
        await client.nack(queue_id, item.lock_id)

    async with contextlib.aclosing(client.consume(queue_id, prefetch_count=1, allow_competing_consumers=True)) as stream:
        async for delivery in stream:
            assert delivery.application_properties == PROPS
            await delivery.ack()
            break


async def test_ap02_properties_round_trip_through_the_streaming_calls(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue_stream(queue_id, b"payload", "text/plain", application_properties=PROPS)

    result = await client.dequeue_stream(queue_id, allow_competing_consumers=True)

    assert result is not None and result.item is not None
    async with result.item as item:
        assert item.application_properties == PROPS
    await client.acknowledge(queue_id, result.item.lock_id)


async def test_ap03_invalid_properties_raise_validation(client: DaprMQClient, queue_id: str) -> None:
    with pytest.raises(ValidationError):
        await client.enqueue(queue_id, [EnqueueItem(item={"seq": 1}, application_properties={"has space": "v"})])
