"""Application properties (proposals/done/pubsub-application-properties.md): string key/value pairs set on
enqueue and delivered with the item on every path."""

from __future__ import annotations

import asyncio
import json

import httpx

from daprmq_client import EnqueueItem, json_item, QueueConsumerOptions, SessionQueueConsumer, SessionQueueConsumerOptions
from daprmq_client.grpc import daprmq_pb2

from .fake_grpc_stub import FakeStreamStreamCall
from .test_client import make_client
from .test_consume import make_client as make_stream_client
from .test_queue_consumer import FakeClient, FakeStream, make_consumer, wait_until
from .test_retry import OK, SequenceTransport, ok
from .test_retry import make_client as make_http_client
from .test_session_queue_consumer import FakeClient as SessionFakeClient
from .test_session_queue_consumer import make_delivery, single_item_then_complete

PROPS = {"tenant": "acme", "greeting": "héllo ✓"}


async def test_enqueue_sends_the_properties_only_when_set() -> None:
    client, transport = make_client(200, {"success": True, "message": "ok", "itemsEnqueued": 2, "itemsDeduplicated": 0})

    await client.enqueue("q", [json_item(1, application_properties=PROPS), json_item(2)])

    first, second = json.loads(transport.last_request.content)["items"]
    assert first["applicationProperties"] == PROPS
    assert "applicationProperties" not in second


async def test_dequeue_locked_maps_each_items_properties() -> None:
    client, _ = make_client(
        200,
        {
            "items": [
                {"payload": "1", "priority": 1, "lockId": "L1", "lockExpiresAt": 1.0, "applicationProperties": PROPS},
                {"payload": "2", "priority": 1, "lockId": "L2", "lockExpiresAt": 1.0},
            ],
            "locked": False,
        },
    )

    result = await client.dequeue_locked("q", count=2)

    assert result.items[0].application_properties == PROPS
    assert result.items[1].application_properties == {}


async def test_enqueue_stream_sends_a_percent_encoded_header_per_property() -> None:
    transport = SequenceTransport(ok(OK))

    await make_http_client(transport).enqueue_stream("q", b"x", "text/plain", application_properties=PROPS)

    [request] = transport.requests
    assert request.headers["app-property-tenant"] == "acme"
    assert request.headers["app-property-greeting"] == "h%C3%A9llo%20%E2%9C%93"


async def test_dequeue_stream_reads_the_property_headers() -> None:
    headers = {"daprmq-lock-id": "l1", "app-property-tenant": "acme", "app-property-greeting": "h%C3%A9llo%20%E2%9C%93"}
    transport = SequenceTransport(lambda request: httpx.Response(200, headers=headers, content=b"x", request=request))

    result = await make_http_client(transport).dequeue_stream("q")

    assert result is not None and result.item is not None
    async with result.item as item:
        assert item.application_properties == PROPS


async def test_consume_deliveries_carry_their_properties() -> None:
    call = FakeStreamStreamCall()
    client = make_stream_client(call)
    call.emit(daprmq_pb2.ConsumeResponse(delivered=daprmq_pb2.ConsumeDelivered(
        lock_id="L1", payload="{}", priority=1, lock_expires_at=1.0, delivery_count=1, application_properties=PROPS)))
    call.emit(daprmq_pb2.ConsumeResponse(delivered=daprmq_pb2.ConsumeDelivered(
        lock_id="L2", payload="{}", priority=1, lock_expires_at=1.0, delivery_count=1)))
    call.emit_end()

    deliveries = [d async for d in client.consume("q")]

    assert deliveries[0].application_properties == PROPS
    assert deliveries[1].application_properties == {}


async def test_consume_session_deliveries_carry_their_properties() -> None:
    call = FakeStreamStreamCall()
    client = make_stream_client(call)
    call.emit(daprmq_pb2.ConsumeSessionResponse(session_assigned=daprmq_pb2.SessionAssigned(session_id="s1", lease_expires_at=1.0)))
    call.emit(daprmq_pb2.ConsumeSessionResponse(delivered=daprmq_pb2.SessionDelivered(
        lock_id="L1", payload="{}", application_properties=PROPS)))
    call.emit_end()

    deliveries = [d async for d in client.consume_session("q")]

    assert deliveries[0].application_properties == PROPS


async def test_queue_consumer_context_carries_the_properties() -> None:
    stream = FakeStream()
    contexts = []

    async def handler(ctx) -> None:
        contexts.append(ctx)

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(), handler)
    consumer.start()
    stream.deliver("L1", application_properties=PROPS)
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert contexts[0].application_properties == PROPS


async def test_session_queue_consumer_context_carries_the_properties() -> None:
    handle = make_delivery("s1", "L1", application_properties=PROPS)
    seen: asyncio.Future = asyncio.get_running_loop().create_future()

    async def handler(ctx) -> None:
        if not seen.done():
            seen.set_result(ctx)

    client = SessionFakeClient(lambda: single_item_then_complete(handle.delivery))
    consumer = SessionQueueConsumer(client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1), handler)
    consumer.start()
    ctx = await asyncio.wait_for(seen, 2)
    await consumer.stop()

    assert ctx.application_properties == PROPS
