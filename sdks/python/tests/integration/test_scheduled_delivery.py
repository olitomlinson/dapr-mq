"""SD-01..SD-02 from sdks/testing/INTEGRATION_TESTS.md - scheduled delivery."""

from __future__ import annotations

import asyncio
import time
from datetime import datetime, timedelta, timezone

import pytest

from daprmq_client import DaprMQClient, EnqueueItem, json_item, ScheduleNotFoundError


async def test_sd01_scheduled_item_is_delivered_only_after_it_is_due(client: DaprMQClient, queue_id: str) -> None:
    result = await client.enqueue(queue_id, [json_item({"seq": 1}, deliver_at=datetime.now(timezone.utc) + timedelta(seconds=3))])

    assert len(result.schedule_ids) == 1
    assert await client.dequeue_locked(queue_id) is None

    deadline = time.monotonic() + 20
    delivered = None
    while delivered is None and time.monotonic() < deadline:
        await asyncio.sleep(0.5)
        delivered = await client.dequeue_locked(queue_id)
    assert delivered is not None
    assert len(delivered.items) == 1


async def test_sd02_cancelled_item_is_never_delivered_and_a_second_cancel_is_not_found(client: DaprMQClient, queue_id: str) -> None:
    result = await client.enqueue(queue_id, [json_item({"seq": 1}, deliver_at=datetime.now(timezone.utc) + timedelta(seconds=2))])
    (schedule_id,) = result.schedule_ids

    await client.cancel_scheduled(queue_id, schedule_id)
    with pytest.raises(ScheduleNotFoundError):
        await client.cancel_scheduled(queue_id, schedule_id)

    await asyncio.sleep(5)
    assert await client.dequeue_locked(queue_id) is None
