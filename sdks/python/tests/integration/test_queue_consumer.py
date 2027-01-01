"""QC-01..QC-10 from sdks/testing/INTEGRATION_TESTS.md - the managed QueueConsumer."""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import Callable

import pytest

from daprmq_client import (
    DaprMQClient,
    EnqueueItem,
    json_item,
    QueueConsumer,
    QueueConsumerOptions,
    QueueHandlerFailureAction,
    QueueMessageContext,
)

from .proxy import TcpProxy, gateway_to_roll, proxied_client, wait_for
from .stack import DaprMQServer


async def enqueue_seqs(client: DaprMQClient, queue_id: str, *seqs: int) -> None:
    await client.enqueue(queue_id, [json_item({"seq": s}) for s in seqs])


async def test_qc01_handler_success_acks_and_the_queue_ends_empty(client: DaprMQClient, queue_id: str) -> None:
    await enqueue_seqs(client, queue_id, *range(1, 21))
    handled: list[int] = []

    async def handler(ctx: QueueMessageContext) -> None:
        handled.append(ctx.decode_json()["seq"])

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(), handler):
        await wait_for(lambda: len(handled) == 20, "every message to be handled")

    assert sorted(handled) == list(range(1, 21))
    assert await client.dequeue_locked(queue_id, allow_competing_consumers=True) is None


async def test_qc02_handler_error_nack_redelivers_with_delivery_count_2(client: DaprMQClient, queue_id: str) -> None:
    await enqueue_seqs(client, queue_id, 1)
    counts: list[int] = []

    async def handler(ctx: QueueMessageContext) -> None:
        counts.append(ctx.delivery_count)
        if ctx.delivery_count == 1:
            raise RuntimeError("first attempt fails")

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(), handler):
        await wait_for(lambda: len(counts) == 2, "the nacked message to be redelivered")

    assert counts == [1, 2]
    assert await client.dequeue_locked(queue_id, allow_competing_consumers=True) is None


async def test_qc02_handler_error_dead_letter_moves_it_to_the_dead_letter_queue(client: DaprMQClient, queue_id: str) -> None:
    await enqueue_seqs(client, queue_id, 7)

    async def handler(_ctx: QueueMessageContext) -> None:
        raise RuntimeError("poison")

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(on_handler_error=QueueHandlerFailureAction.DEAD_LETTER), handler):
        dead = None
        deadline = time.monotonic() + 30
        while dead is None:
            assert time.monotonic() < deadline, "timed out waiting for the dead-letter queue"
            dead = await client.dequeue_locked(f"{queue_id}-deadletter")
            await asyncio.sleep(0.1)

    assert [i.decode_json()["seq"] for i in dead.items] == [7]


async def test_qc03_max_concurrent_handlers_is_never_exceeded(client: DaprMQClient, queue_id: str) -> None:
    await enqueue_seqs(client, queue_id, *range(1, 11))
    running = peak = handled = 0

    async def handler(_ctx: QueueMessageContext) -> None:
        nonlocal running, peak, handled
        running += 1
        peak = max(peak, running)
        await asyncio.sleep(0.1)
        running -= 1
        handled += 1

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(max_concurrent_handlers=2), handler):
        await wait_for(lambda: handled == 10, "every message to be handled")

    assert peak == 2


async def test_qc04_strict_order_handles_in_queue_order_including_after_a_nack(client: DaprMQClient, queue_id: str) -> None:
    await enqueue_seqs(client, queue_id, 1, 2, 3, 4, 5)
    succeeded: list[int] = []
    failed_once = False

    async def handler(ctx: QueueMessageContext) -> None:
        nonlocal failed_once
        if ctx.decode_json()["seq"] == 2 and not failed_once:
            failed_once = True
            raise RuntimeError("nack 2 once")
        succeeded.append(ctx.decode_json()["seq"])

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(strict_order=True), handler):
        await wait_for(lambda: len(succeeded) == 5, "every message to be handled")

    assert succeeded == [1, 2, 3, 4, 5]


async def assert_settled(client: DaprMQClient, queue_id: str) -> None:
    """Neither queued nor locked."""
    assert await client.dequeue_locked(queue_id) is None


async def test_qc05_stop_drains_running_handlers_and_returns_unstarted_messages_straight_away(
    client: DaprMQClient, queue_id: str
) -> None:
    await enqueue_seqs(client, queue_id, 1, 2, 3)
    finish = asyncio.Event()
    started: list[int] = []

    async def handler(ctx: QueueMessageContext) -> None:
        started.append(ctx.decode_json()["seq"])
        await finish.wait()

    options = QueueConsumerOptions(max_concurrent_handlers=1, max_active_messages=10, lock_ttl_seconds=300)
    consumer = QueueConsumer(client, queue_id, options, handler)
    consumer.start()
    await wait_for(lambda: len(started) == 1, "the first handler to start")
    await asyncio.sleep(0.5)  # for the other two to be delivered, and wait for the handler
    stopping = asyncio.ensure_future(consumer.stop())

    # Another consumer gets them while the handler is still running, and they don't count as delivered.
    async def next_two() -> list[tuple[int, int]]:
        returned: list[tuple[int, int]] = []
        async with contextlib.aclosing(client.consume(queue_id, allow_competing_consumers=True)) as stream:
            async for delivery in stream:
                returned.append((delivery.decode_json()["seq"], delivery.delivery_count))
                await delivery.ack()
                if len(returned) == 2:
                    break
        return returned

    assert await asyncio.wait_for(next_two(), timeout=10) == [(2, 1), (3, 1)]
    assert not stopping.done()

    finish.set()
    await stopping
    assert started == [1]
    await assert_settled(client, queue_id)


async def test_qc06_broken_stream_reconnects_and_every_message_is_handled_exactly_once(daprmq_server: DaprMQServer, queue_id: str) -> None:
    handled: list[int] = []

    async def handler(ctx: QueueMessageContext) -> None:
        await asyncio.sleep(0.05)
        handled.append(ctx.decode_json()["seq"])

    async with proxied_client(daprmq_server, daprmq_server.grpc_address) as (proxy, client):
        await enqueue_seqs(client, queue_id, *range(1, 41))
        options = QueueConsumerOptions(max_active_messages=5, max_concurrent_handlers=2, lock_ttl_seconds=20)
        async with QueueConsumer(client, queue_id, options, handler):
            for so_far in (5, 20):
                await wait_for(lambda: len(handled) >= so_far, "some messages to be handled before the break")
                proxy.break_connections()
            # A message lost on its way here when the connection broke comes back only when its lock expires.
            await wait_for(lambda: len(handled) >= 40, "every message to be handled after reconnecting")

        assert sorted(handled) == list(range(1, 41))
        await assert_settled(client, queue_id)


async def test_qc07_a_handler_past_the_renewal_limit_is_cancelled_and_the_message_is_redelivered(
    client: DaprMQClient, queue_id: str
) -> None:
    await enqueue_seqs(client, queue_id, 1)
    counts: list[int] = []
    reasons: list[str | None] = []

    async def handler(ctx: QueueMessageContext) -> None:
        counts.append(ctx.delivery_count)
        if ctx.delivery_count == 1:
            try:
                await asyncio.sleep(60)
            finally:
                reasons.append(ctx.lock_lost_reason)

    async with QueueConsumer(client, queue_id, QueueConsumerOptions(lock_ttl_seconds=2, max_auto_lock_renewal_seconds=1), handler):
        await wait_for(lambda: len(counts) == 2, "the message to be redelivered once its handler was cancelled")

    assert reasons == ["RENEWAL_LIMIT"]
    assert counts == [1, 2]
    await assert_settled(client, queue_id)


@pytest.mark.parametrize(
    "lose",
    [
        pytest.param(TcpProxy.break_connections, id="broken"),
        pytest.param(TcpProxy.go_silent, id="silent"),  # nothing is told: only the client's keepalive pings notice
    ],
)
async def test_qc08_connection_lost_under_a_handler_it_carries_on_and_its_message_is_acked_once(
    daprmq_server: DaprMQServer, queue_id: str, lose: Callable[[TcpProxy], None]
) -> None:
    started, finish = asyncio.Event(), asyncio.Event()
    handled: list[int] = []

    async def handler(ctx: QueueMessageContext) -> None:
        if ctx.decode_json()["seq"] == 1:
            started.set()
            await finish.wait()
        handled.append(ctx.decode_json()["seq"])

    async with proxied_client(daprmq_server, daprmq_server.grpc_address) as (proxy, client):
        await enqueue_seqs(client, queue_id, 1)
        async with QueueConsumer(client, queue_id, QueueConsumerOptions(lock_ttl_seconds=60), handler):
            await asyncio.wait_for(started.wait(), timeout=30)
            lose(proxy)
            await wait_for(lambda: proxy.accepted == 2, "the consumer to reconnect under the running handler", timeout=40)

            # Another message arrives over the new stream while the first is still being handled.
            await enqueue_seqs(client, queue_id, 2)
            await wait_for(lambda: handled == [2], "the new stream to deliver")
            finish.set()

        assert handled == [2, 1]
        await assert_settled(client, queue_id)


async def test_qc09_gateway_rollout_no_handler_notices_and_every_message_is_handled_once(
    daprmq_server: DaprMQServer, queue_id: str
) -> None:
    finish_first = asyncio.Event()
    handled: list[tuple[int, int]] = []

    async def handler(ctx: QueueMessageContext) -> None:
        seq = ctx.decode_json()["seq"]
        if seq == 1:
            await finish_first.wait()
        else:
            await asyncio.sleep(0.1)
        handled.append((seq, ctx.delivery_count))

    async with gateway_to_roll(daprmq_server) as (client, roll):
        await enqueue_seqs(client, queue_id, *range(1, 61))
        async with QueueConsumer(client, queue_id, QueueConsumerOptions(max_concurrent_handlers=3, max_active_messages=6), handler):
            await wait_for(lambda: len(handled) >= 10, "handling to be under way")
            exit_seconds = await roll()
            await wait_for(lambda: len(handled) == 59, "the rest to be handled through the other gateway")
            finish_first.set()  # its handler ran right through the rollout
            await wait_for(lambda: len(handled) == 60, "the message whose handler spanned the rollout")

        assert sorted(handled) == [(seq, 1) for seq in range(1, 61)]
        await assert_settled(client, queue_id)
    assert exit_seconds < 10  # it didn't wait out its 30 s shutdown timeout


async def test_qc10_consumer_stops_during_a_gateway_rollout_its_handler_still_acks(daprmq_server: DaprMQServer, queue_id: str) -> None:
    started, finish = asyncio.Event(), asyncio.Event()

    async def handler(_ctx: QueueMessageContext) -> None:
        started.set()
        await finish.wait()

    async with gateway_to_roll(daprmq_server) as (client, roll):
        await enqueue_seqs(client, queue_id, 1)
        consumer = QueueConsumer(client, queue_id, QueueConsumerOptions(), handler)
        consumer.start()
        await asyncio.wait_for(started.wait(), timeout=30)
        stopping = asyncio.ensure_future(consumer.stop())
        assert await roll() < 10  # the running handler doesn't hold the old gateway open
        assert not stopping.done()
        finish.set()
        await stopping

        await assert_settled(client, queue_id)  # acked through the other gateway
