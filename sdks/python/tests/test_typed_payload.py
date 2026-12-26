from __future__ import annotations

import json

from daprmq_client import DaprMQClient, EnqueueItem, json_item
from daprmq_client.grpc import daprmq_pb2

from .fake_grpc_stub import FakeStreamStreamCall, FakeStub
from .fake_transport import fake_client


def http_client(json_body):
    http, transport = fake_client(200, json_body)
    return DaprMQClient(http_base_url="http://localhost:5000", http_client=http, grpc_stub=object()), transport


def test_json_item_serializes_the_value_into_text() -> None:
    item = json_item({"orderId": 42}, priority=0)
    assert (item.text, item.bytes, item.content_type, item.priority) == ('{"orderId":42}', None, None, 0)


async def test_enqueue_sends_text_as_payload_and_bytes_as_base64_with_content_type() -> None:
    client, transport = http_client({"success": True, "message": "ok", "itemsEnqueued": 2, "itemsDeduplicated": 0})

    await client.enqueue("q", [EnqueueItem(text="hi", content_type="text/plain"), EnqueueItem(bytes=b"\x01\x02\x03", content_type="image/png")])

    text, raw = json.loads(transport.last_request.content)["items"]
    assert (text.get("payload"), text.get("payloadBase64"), text.get("contentType")) == ("hi", None, "text/plain")
    assert (raw.get("payload"), raw.get("payloadBase64"), raw.get("contentType")) == (None, "AQID", "image/png")


async def test_dequeue_locked_returns_each_form_with_its_content_type() -> None:
    client, _ = http_client({
        "items": [
            {"payload": "hi", "contentType": "text/plain", "priority": 1, "lockId": "L1", "lockExpiresAt": 1},
            {"payloadBase64": "AQID", "contentType": "image/png", "priority": 1, "lockId": "L2", "lockExpiresAt": 1},
        ],
        "locked": False,
    })

    result = await client.dequeue_locked("q", count=2)

    text, raw = result.items
    assert (text.text, text.bytes, text.content_type, text.payload()) == ("hi", None, "text/plain", b"hi")
    assert (raw.text, raw.bytes, raw.content_type) == (None, b"\x01\x02\x03", "image/png")
    opened = await raw.open_payload()
    assert (await opened.read(), opened.content_type) == (b"\x01\x02\x03", "image/png")


async def test_consume_delivers_payload_raw_as_bytes_with_content_type() -> None:
    call = FakeStreamStreamCall()
    call.emit(daprmq_pb2.ConsumeResponse(delivered=daprmq_pb2.ConsumeDelivered(
        lock_id="L1", payload_raw=b"\x01\x02\x03", content_type="image/png", priority=1, lock_expires_at=1, delivery_count=1)))
    call.emit_end()

    deliveries = [d async for d in DaprMQClient(http_base_url="http://localhost:5000", grpc_stub=FakeStub(call)).consume("q")]

    (d,) = deliveries
    assert (d.text, d.bytes, d.content_type) == (None, b"\x01\x02\x03", "image/png")


async def test_dequeue_locked_says_whether_a_claim_tokens_payload_was_sent_as_text() -> None:
    client, _ = http_client({
        "items": [
            {"objectClaimToken": "t1", "payloadSize": 9, "payloadIsText": True, "contentType": "text/plain", "priority": 1, "lockId": "L1", "lockExpiresAt": 1},
            {"objectClaimToken": "t2", "payloadSize": 9, "contentType": "image/png", "priority": 1, "lockId": "L2", "lockExpiresAt": 1},
            {"payload": "hi", "contentType": "text/plain", "priority": 1, "lockId": "L3", "lockExpiresAt": 1},
        ],
        "locked": False,
    })  # fmt: skip

    result = await client.dequeue_locked("q", count=3)

    assert result is not None
    assert [i.payload_is_text for i in result.items] == [True, False, None]


async def test_consume_says_whether_a_claim_tokens_payload_was_sent_as_text() -> None:
    call = FakeStreamStreamCall()
    call.emit(daprmq_pb2.ConsumeResponse(delivered=daprmq_pb2.ConsumeDelivered(
        lock_id="L1", content_type="text/plain", priority=1, lock_expires_at=1, delivery_count=1,
        object_claim_token="t1", payload_size=9, payload_is_text=True)))  # fmt: skip
    call.emit_end()

    deliveries = [d async for d in DaprMQClient(http_base_url="http://localhost:5000", grpc_stub=FakeStub(call)).consume("q")]

    (d,) = deliveries
    assert d.payload_is_text is True
