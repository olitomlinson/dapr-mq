"""Scheduled delivery (proposals/open/scheduled-delivery.md): deliver_at on enqueue, schedule ids on the
result, and cancel_scheduled."""

from __future__ import annotations

import json
from datetime import datetime, timedelta, timezone

import pytest

from daprmq_client import EnqueueItem, ScheduleNotFoundError, ValidationError

from .test_client import make_client


async def test_enqueue_sends_deliver_at_as_utc_iso8601_only_when_set() -> None:
    client, transport = make_client(200, {"success": True, "message": "ok", "itemsEnqueued": 0, "itemsScheduled": 2, "scheduleIds": ["a", "b"]})
    due = datetime(2026, 11, 9, 11, 5, tzinfo=timezone(timedelta(hours=1)))

    await client.enqueue("q", [EnqueueItem(item=1, deliver_at=due), EnqueueItem(item=2)])

    first, second = json.loads(transport.last_request.content)["items"]
    assert first["deliverAt"] == "2026-11-09T10:05:00+00:00"
    assert "deliverAt" not in second


async def test_enqueue_rejects_a_naive_deliver_at() -> None:
    client, _ = make_client(200, {"success": True, "message": "ok", "itemsEnqueued": 1})

    with pytest.raises(ValueError):
        await client.enqueue("q", [EnqueueItem(item=1, deliver_at=datetime(2026, 11, 9, 10, 5))])


async def test_enqueue_maps_schedule_ids() -> None:
    client, _ = make_client(200, {"success": True, "message": "ok", "itemsEnqueued": 0, "itemsScheduled": 2, "scheduleIds": ["a", "b"]})

    result = await client.enqueue("q", [EnqueueItem(item=1, deliver_at=datetime.now(timezone.utc)), EnqueueItem(item=2)])

    assert result.items_scheduled == 2
    assert result.schedule_ids == ["a", "b"]


async def test_an_immediate_enqueue_has_no_schedule_ids() -> None:
    client, _ = make_client(200, {"success": True, "message": "ok", "itemsEnqueued": 1, "itemsDeduplicated": 0})

    result = await client.enqueue("q", [EnqueueItem(item=1)])

    assert result.items_scheduled == 0
    assert result.schedule_ids is None


async def test_cancel_scheduled_sends_delete_to_the_scheduled_path() -> None:
    client, transport = make_client(200, {"success": True})

    await client.cancel_scheduled("my queue", "1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI")

    assert transport.last_request.method == "DELETE"
    assert transport.last_request.url.raw_path == b"/queue/my%20queue/scheduled/1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI"


async def test_cancel_scheduled_404_raises_schedule_not_found() -> None:
    client, _ = make_client(404, {"message": "Scheduled item not found", "success": False, "errorCode": "SCHEDULE_NOT_FOUND"})

    with pytest.raises(ScheduleNotFoundError):
        await client.cancel_scheduled("q", "1.0.x")


async def test_cancel_scheduled_400_raises_validation_error() -> None:
    client, _ = make_client(400, {"message": "Malformed scheduleId", "success": False})

    with pytest.raises(ValidationError):
        await client.cancel_scheduled("q", "garbage")
