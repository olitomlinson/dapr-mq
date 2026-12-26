"""Typed items (proposals/done/typed-items.md): text and bytes payloads with a content type, each
delivered back in the form it was sent. Mirrors the .NET SDK's TypedPayloadTests."""

from __future__ import annotations

from daprmq_client import DaprMQClient, EnqueueItem, json_item

PNG = bytes([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF])


async def test_t01_json_text_and_bytes_round_trip_through_dequeue_locked(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue(queue_id, [
        json_item({"id": 42, "status": "shipped"}),
        EnqueueItem(text="Order 42 shipped", content_type="text/plain"),
        EnqueueItem(bytes=PNG, content_type="image/png"),
    ])

    result = await client.dequeue_locked(queue_id, count=3)

    assert result is not None
    as_json, text, raw = result.items
    assert (as_json.decode_json(), as_json.content_type) == ({"id": 42, "status": "shipped"}, "application/json")
    assert (text.text, text.bytes, text.content_type) == ("Order 42 shipped", None, "text/plain")
    assert (raw.text, raw.bytes, raw.content_type) == (None, PNG, "image/png")


async def test_t02_bytes_arrive_as_bytes_over_consume(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue(queue_id, [EnqueueItem(bytes=PNG, content_type="image/png")])

    async for d in client.consume(queue_id):
        assert (d.text, d.bytes, d.content_type) == (None, PNG, "image/png")
        opened = await d.open_payload()
        assert (await opened.read(), opened.content_type) == (PNG, "image/png")
        await d.ack()
        break


async def test_t03_a_small_enqueue_stream_body_is_delivered_inline_as_bytes(client: DaprMQClient, queue_id: str) -> None:
    await client.enqueue_stream(queue_id, PNG, "image/png")

    result = await client.dequeue_locked(queue_id)

    assert result is not None
    [item] = result.items
    assert (item.object_claim_token, item.bytes, item.content_type) == (None, PNG, "image/png")
