"""Large payloads over HTTP: enqueue_stream, dequeue_stream, open_object and open_payload."""

from __future__ import annotations

import asyncio
import io
import json
from collections.abc import AsyncIterator
from datetime import datetime, timezone

import httpx
import pytest

from daprmq_client import (
    DaprMQUnavailableError,
    ObjectClaimExpiredError,
    ObjectNotFoundError,
    ObjectStoreFullError,
    PayloadTooLargeError,
    QueueDelivery,
    ValidationError,
)

from .test_retry import FAST, OK, SequenceTransport, make_client, not_delivered, ok


async def noop() -> None:
    pass


async def test_enqueue_stream_sends_the_body_and_options_as_headers() -> None:
    transport = SequenceTransport(ok(OK))
    at = datetime(2030, 1, 2, 3, 4, 5, tzinfo=timezone.utc)

    await make_client(transport).enqueue_stream(
        "my queue", b"abcd", "image/png",
        priority=0, idempotency_key="k1", session_id="s1", expiry_ttl_seconds=600, deliver_at=at,
    )  # fmt: skip

    [request] = transport.requests
    assert request.url.raw_path == b"/queue/my%20queue/enqueue-stream"
    assert request.content == b"abcd"
    assert {h: request.headers[h] for h in ("content-type", "daprmq-priority", "daprmq-idempotency-key", "daprmq-session-id", "daprmq-expiry-ttl-seconds", "daprmq-deliver-at")} == {
        "content-type": "image/png", "daprmq-priority": "0", "daprmq-idempotency-key": "k1", "daprmq-session-id": "s1",
        "daprmq-expiry-ttl-seconds": "600", "daprmq-deliver-at": at.isoformat(),
    }  # fmt: skip


async def test_enqueue_stream_from_a_seekable_file_is_retried_with_the_whole_body() -> None:
    transport = SequenceTransport(not_delivered, ok(OK))
    file = io.BytesIO(b"xxpayload")
    file.seek(2)  # sent from where it stands

    await make_client(transport).enqueue_stream("q", file, "text/plain")

    assert [r.content for r in transport.requests] == [b"payload", b"payload"]


async def test_enqueue_stream_from_an_async_iterable_is_sent_once() -> None:
    transport = SequenceTransport(not_delivered, ok(OK))

    async def chunks() -> AsyncIterator[bytes]:
        yield b"a"
        yield b"b"

    with pytest.raises(DaprMQUnavailableError):
        await make_client(transport).enqueue_stream("q", chunks(), "text/plain")
    assert [r.content for r in transport.requests] == [b"ab"]


@pytest.mark.parametrize(
    ("status", "error"), [(413, PayloadTooLargeError), (507, ObjectStoreFullError), (400, ValidationError)]
)
async def test_enqueue_stream_maps_failures(status: int, error: type) -> None:
    transport = SequenceTransport(lambda r: httpx.Response(status, json={"message": "no"}, request=r))

    with pytest.raises(error, match="no"):
        await make_client(transport).enqueue_stream("q", b"x", "text/plain")


class HeadersFirstTransport(httpx.AsyncBaseTransport):
    """Sends the headers at once and the body only when ``release`` is set."""

    def __init__(self) -> None:
        self.release = asyncio.Event()
        self.request: httpx.Request | None = None

    async def handle_async_request(self, request: httpx.Request) -> httpx.Response:
        self.request = request
        release = self.release

        class Body(httpx.AsyncByteStream):
            async def __aiter__(self) -> AsyncIterator[bytes]:
                await release.wait()
                yield bytes([9, 8, 7, 6])

        headers = {
            "content-type": "video/mp4", "content-length": "4", "daprmq-lock-id": "l1", "daprmq-lock-expires-at": "1234.5",
            "daprmq-priority": "2", "daprmq-delivery-count": "3", "daprmq-expiry-at": "9999.25",
        }  # fmt: skip
        return httpx.Response(200, headers=headers, stream=Body(), request=request)


async def test_dequeue_stream_returns_on_the_headers_before_the_body_is_sent() -> None:
    transport = HeadersFirstTransport()

    # Nothing is sent until it returns, so waiting for the body would time out.
    result = await asyncio.wait_for(
        make_client(transport).dequeue_stream("q", lock_ttl_seconds=90, lease_id="lease-1", allow_competing_consumers=True), 5
    )

    assert result is not None and result.item is not None
    item = result.item
    assert (item.content_type, item.length, item.lock_id, item.priority, item.delivery_count, item.lock_expires_at, item.expiry_at) == (
        "video/mp4", 4, "l1", 2, 3, 1234.5, 9999.25,
    )  # fmt: skip
    transport.release.set()
    async with item:
        assert await item.read() == bytes([9, 8, 7, 6])
    assert transport.request is not None
    assert {h: transport.request.headers[h] for h in ("daprmq-require-ack", "daprmq-ttl-seconds", "daprmq-lease-id", "daprmq-allow-competing-consumers")} == {
        "daprmq-require-ack": "true", "daprmq-ttl-seconds": "90", "daprmq-lease-id": "lease-1", "daprmq-allow-competing-consumers": "true",
    }  # fmt: skip


async def test_dequeue_stream_empty_and_locked() -> None:
    assert await make_client(SequenceTransport(lambda r: httpx.Response(204, request=r))).dequeue_stream("q") is None

    locked = await make_client(
        SequenceTransport(lambda r: httpx.Response(423, json={"message": "locked"}, request=r))
    ).dequeue_stream("q")
    assert locked is not None and locked.locked and locked.item is None and locked.message == "locked"


async def test_open_object_escapes_the_token_and_reads_the_payload() -> None:
    transport = SequenceTransport(lambda r: httpx.Response(200, json={"a": 1}, request=r))

    payload = await make_client(transport).open_object("a/b c")

    async with payload:
        assert json.loads(await payload.read()) == {"a": 1}
    assert payload.content_type == "application/json"
    assert transport.requests[0].method == "GET"
    assert transport.requests[0].url.raw_path == b"/object/a%2Fb%20c"


@pytest.mark.parametrize(
    ("status", "error"), [(400, ValidationError), (410, ObjectClaimExpiredError), (404, ObjectNotFoundError)]
)
async def test_open_object_maps_failures(status: int, error: type) -> None:
    transport = SequenceTransport(lambda r: httpx.Response(status, json={"message": "no"}, request=r))

    with pytest.raises(error, match="no"):
        await make_client(transport).open_object("tok")


async def test_dequeue_locked_item_over_the_cap_carries_a_token_instead_of_the_item() -> None:
    body = {
        "items": [{"priority": 1, "lockId": "l1", "lockExpiresAt": 1.0, "objectClaimToken": "tok", "payloadSize": 10, "contentType": "image/png"}],
        "locked": False,
    }  # fmt: skip
    transport = SequenceTransport(ok(body), lambda r: httpx.Response(200, content=b"png!", headers={"content-type": "image/png"}, request=r))

    result = await make_client(transport, FAST).dequeue_locked("q")

    assert result is not None
    [item] = result.items
    assert (item.text, item.object_claim_token, item.payload_size, item.content_type) == (None, "tok", 10, "image/png")
    async with await item.open_payload() as payload:
        assert await payload.read() == b"png!"
    assert transport.requests[1].url.path == "/object/tok"


async def test_open_payload_of_an_inline_item_is_its_json() -> None:
    delivery = QueueDelivery(lock_id="l1", text='{"n":1}', priority=1, lock_expires_at=0, delivery_count=1, started=noop, ack=noop, nack=noop, dead_letter=noop)

    async with await delivery.open_payload() as payload:
        assert await payload.read() == b'{"n":1}'
    assert payload.content_type == "application/json"
