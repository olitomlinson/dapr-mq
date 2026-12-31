from __future__ import annotations

import asyncio
import time
from collections.abc import AsyncIterator
from dataclasses import replace
from typing import Any

from daprmq_client import QueueDelivery, StreamClosedError
from daprmq_client.queue_consumer import (
    QueueConsumer,
    QueueConsumerOptions,
    QueueHandlerFailureAction,
    QueueMessageContext,
)


class FakeStream:
    """Stands in for one ``consume`` stream: the test pushes deliveries and settlements are
    recorded. Like the real stream, it first hands out the locks it was asked to reclaim, setting
    ``cancel`` ends it, settling afterwards raises, and cancelling a write breaks it."""

    def __init__(self) -> None:
        self._queue: asyncio.Queue[Any] = asyncio.Queue()
        self.settled: list[tuple[str, str]] = []
        self.started: list[str] = []
        self.stopping: list[list[str]] = []
        """Each time the consumer wound the stream down: the locks it still had to settle."""
        self.closed = False
        self.write_seconds = 0.0
        self._on_lock_lost: Any = None

    def _actions(self, lock_id: str) -> dict[str, Any]:
        async def send(record: list[Any], entry: Any) -> None:
            if self.closed:
                raise StreamClosedError("closed")
            try:
                await asyncio.sleep(self.write_seconds)
            except asyncio.CancelledError:
                self.break_()  # as grpc.aio does
                raise
            record.append(entry)

        return {
            "started": lambda: send(self.started, lock_id),
            "ack": lambda: send(self.settled, ("ack", lock_id)),
            "nack": lambda: send(self.settled, ("nack", lock_id)),
            "dead_letter": lambda: send(self.settled, ("dead_letter", lock_id)),
        }

    def lose_lock(self, lock_id: str, reason: str) -> None:
        self._queue.put_nowait(lambda: self._on_lock_lost(lock_id, reason))

    def end(self) -> None:
        """The server ends the stream, as when it shuts down."""
        self._queue.put_nowait(None)

    def deliver(self, lock_id: str, delivery_count: int = 1, **expiry: Any) -> None:
        self._queue.put_nowait(
            QueueDelivery(
                lock_id=lock_id,
                text='{"n":1}',
                priority=1,
                lock_expires_at=0,
                delivery_count=delivery_count,
                **self._actions(lock_id),
                **expiry,
            )
        )

    def break_(self) -> None:
        """The stream breaks, as when the gateway goes away."""
        self._queue.put_nowait(ConnectionError("stream broke"))

    async def read(
        self, *, cancel: asyncio.Event, held_locks: Any, stopping: Any, on_lock_lost: Any, **_: Any
    ) -> AsyncIterator[QueueDelivery]:
        self._on_lock_lost = on_lock_lost

        async def wind_down() -> None:
            await stopping.event.wait()
            self.stopping.append(stopping.still_to_settle())

        winding_down = asyncio.ensure_future(wind_down())
        try:
            for held in held_locks:
                yield replace(held.delivery, **self._actions(held.delivery.lock_id))
            while True:
                getter = asyncio.ensure_future(self._queue.get())
                stopper = asyncio.ensure_future(cancel.wait())
                done, _ = await asyncio.wait({getter, stopper}, return_when=asyncio.FIRST_COMPLETED)
                stopper.cancel()
                if getter not in done:
                    getter.cancel()
                    return
                item = getter.result()
                if item is None:
                    return
                if isinstance(item, Exception):
                    raise item
                if callable(item):
                    item()
                    continue
                yield item
        finally:
            winding_down.cancel()
            self.closed = True


class FakeClient:
    def __init__(self, *streams: FakeStream) -> None:
        self.streams = streams
        self.opened: list[dict[str, Any]] = []

    def consume(self, queue_id: str, **kwargs: Any) -> AsyncIterator[QueueDelivery]:
        assert queue_id == "q"
        self.opened.append(kwargs)
        stream = self.streams[min(len(self.opened), len(self.streams)) - 1]
        return stream.read(**kwargs)

    def held(self, stream: int) -> list[tuple[str, bool]]:
        """What the given stream was asked to reclaim: each lock, and whether its handler had started."""
        return [(h.delivery.lock_id, h.started_seconds_ago is not None) for h in self.opened[stream]["held_locks"]]


async def wait_until(condition, timeout: float = 2.0) -> None:
    start = time.monotonic()
    while not condition():
        assert time.monotonic() - start < timeout, "condition not met"
        await asyncio.sleep(0.005)


def make_consumer(client: FakeClient, options: QueueConsumerOptions, handler) -> tuple[QueueConsumer, list[float]]:
    consumer = QueueConsumer(client, "q", options, handler)
    delays: list[float] = []

    async def fake_delay(seconds: float) -> None:
        delays.append(seconds)
        await asyncio.sleep(0)

    consumer.delay = fake_delay
    return consumer, delays


async def noop(_ctx: QueueMessageContext) -> None:
    pass


async def boom(_ctx: QueueMessageContext) -> None:
    raise RuntimeError("boom")


async def test_opens_the_stream_with_the_defaults() -> None:
    client = FakeClient(FakeStream())
    consumer, _ = make_consumer(client, QueueConsumerOptions(), noop)

    consumer.start()
    await wait_until(lambda: len(client.opened) == 1)
    await consumer.stop()

    opened = client.opened[0]
    assert (opened["prefetch_count"], opened["lock_ttl_seconds"], opened["allow_competing_consumers"]) == (100, 30, True)
    assert (opened["renew_only_started"], opened["max_auto_lock_renewal_seconds"], opened["keep_locks_on_break"]) == (True, 300, True)


async def test_the_window_defaults_to_the_handler_count() -> None:
    client = FakeClient(FakeStream())
    consumer, _ = make_consumer(client, QueueConsumerOptions(max_concurrent_handlers=7), noop)

    consumer.start()
    await wait_until(lambda: len(client.opened) == 1)
    await consumer.stop()

    assert client.opened[0]["prefetch_count"] == 7  # nothing waits locked, unrenewed


async def test_handler_success_acks_and_the_context_carries_the_delivery() -> None:
    stream = FakeStream()
    contexts: list[QueueMessageContext] = []

    async def handler(ctx: QueueMessageContext) -> None:
        contexts.append(ctx)

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(), handler)
    consumer.start()
    stream.deliver("L1", delivery_count=3)
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert stream.settled == [("ack", "L1")]
    (ctx,) = contexts
    assert (ctx.queue_id, ctx.lock_id, ctx.decode_json(), ctx.priority, ctx.delivery_count) == ("q", "L1", {"n": 1}, 1, 3)


async def test_handler_error_nacks_by_default() -> None:
    stream = FakeStream()
    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(), boom)
    consumer.start()
    stream.deliver("L1")
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert stream.settled == [("nack", "L1")]


async def test_handler_error_dead_letters_when_configured() -> None:
    stream = FakeStream()
    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(on_handler_error=QueueHandlerFailureAction.DEAD_LETTER), boom)
    consumer.start()
    stream.deliver("L1")
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert stream.settled == [("dead_letter", "L1")]


async def test_handler_errors_pace_nacks_at_max_retriable_errors_per_sec() -> None:
    stream = FakeStream()
    consumer, delays = make_consumer(FakeClient(stream), QueueConsumerOptions(max_retriable_errors_per_sec=10, strict_order=True), boom)
    consumer.start()
    for lock_id in ("L1", "L2", "L3"):
        stream.deliver(lock_id)
    await wait_until(lambda: len(stream.settled) == 3)
    await consumer.stop()

    # The first nack goes straight away; each later one waits for its own slot, 100 ms after the
    # previous one (the fake delay doesn't pass that time).
    assert len(delays) == 2
    assert 0.05 <= delays[0] <= 0.1
    assert 0.15 <= delays[1] <= 0.2


async def test_max_concurrent_handlers_is_never_exceeded() -> None:
    stream = FakeStream()
    running = 0
    peak = 0

    async def handler(_ctx: QueueMessageContext) -> None:
        nonlocal running, peak
        running += 1
        peak = max(peak, running)
        await asyncio.sleep(0.03)
        running -= 1

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(max_concurrent_handlers=2), handler)
    consumer.start()
    for i in range(8):
        stream.deliver(f"L{i}")
    await wait_until(lambda: len(stream.settled) == 8)
    await consumer.stop()

    assert peak == 2


async def test_strict_order_opens_a_window_of_one_without_competing_consumers_and_handles_one_at_a_time() -> None:
    stream = FakeStream()
    client = FakeClient(stream)
    running = 0
    peak = 0

    async def handler(_ctx: QueueMessageContext) -> None:
        nonlocal running, peak
        running += 1
        peak = max(peak, running)
        await asyncio.sleep(0.01)
        running -= 1

    consumer, _ = make_consumer(client, QueueConsumerOptions(strict_order=True), handler)
    consumer.start()
    for i in range(4):
        stream.deliver(f"L{i}")
    await wait_until(lambda: len(stream.settled) == 4)
    await consumer.stop()

    assert (client.opened[0]["prefetch_count"], client.opened[0]["allow_competing_consumers"]) == (1, False)
    assert peak == 1
    assert [lock_id for _, lock_id in stream.settled] == ["L0", "L1", "L2", "L3"]


async def test_stop_lets_the_running_handler_ack_before_closing_the_stream_and_starts_no_more() -> None:
    stream = FakeStream()
    started: list[str] = []
    release = asyncio.Event()

    async def handler(ctx: QueueMessageContext) -> None:
        started.append(ctx.lock_id)
        await release.wait()

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(max_concurrent_handlers=1), handler)
    consumer.start()
    stream.deliver("L1")
    stream.deliver("L2")  # prefetched; waits for the one handler slot
    await wait_until(lambda: len(started) == 1)

    stopping = asyncio.ensure_future(consumer.stop())
    await asyncio.sleep(0.05)
    assert not stream.closed, "the stream must stay open while a handler runs"
    release.set()
    await asyncio.wait_for(stopping, timeout=2)

    assert started == ["L1"]
    assert stream.settled == [("ack", "L1")]
    assert stream.closed


async def test_stop_cancels_handlers_once_the_drain_timeout_runs_out() -> None:
    stream = FakeStream()
    cancelled = asyncio.Event()

    async def handler(_ctx: QueueMessageContext) -> None:
        try:
            await asyncio.sleep(3600)
        finally:
            cancelled.set()

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(drain_timeout_seconds=0.1), handler)
    consumer.start()
    stream.deliver("L1")
    await asyncio.sleep(0.05)
    await asyncio.wait_for(consumer.stop(), timeout=2)

    assert cancelled.is_set()
    assert stream.settled == []  # left unsettled: the server returns it when the stream closes


async def test_a_broken_stream_reopens_backing_off_until_a_delivery_resets_it() -> None:
    broken1, broken2, delivering, broken3, last = FakeStream(), FakeStream(), FakeStream(), FakeStream(), FakeStream()
    broken1.break_()
    broken2.break_()
    delivering.deliver("L1")
    client = FakeClient(broken1, broken2, delivering, broken3, last)
    consumer, delays = make_consumer(client, QueueConsumerOptions(min_backoff_seconds=1, max_backoff_seconds=60), noop)

    consumer.start()
    await wait_until(lambda: len(delivering.settled) == 1)
    delivering.break_()
    await wait_until(lambda: len(client.opened) == 4)
    broken3.break_()
    await wait_until(lambda: len(client.opened) == 5)
    await consumer.stop()

    # A stream that delivered is reopened at once, but for a short random delay.
    assert (delays[0], delays[1], delays[3]) == (1, 2, 1)
    assert delays[2] <= 0.5


def hold_reconnect(consumer: QueueConsumer) -> tuple[asyncio.Event, asyncio.Event]:
    """Makes the consumer's wait before reconnecting last until the test releases it."""
    waiting, release = asyncio.Event(), asyncio.Event()

    async def held_delay(_seconds: float) -> None:
        waiting.set()
        await release.wait()

    consumer.delay = held_delay
    return waiting, release


async def test_a_lost_lock_cancels_only_that_handler_and_drops_a_waiting_message() -> None:
    stream = FakeStream()
    reasons: list[str | None] = []
    finish = asyncio.Event()

    async def handler(ctx: QueueMessageContext) -> None:
        if ctx.lock_id != "L1":
            return
        reasons.append(ctx.lock_lost_reason)
        try:
            await asyncio.sleep(3600)
        finally:
            reasons.append(ctx.lock_lost_reason)
            await finish.wait()

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(max_concurrent_handlers=1, max_active_messages=3), handler)
    consumer.start()
    for lock_id in ("L1", "L2", "L3"):
        stream.deliver(lock_id)
    await wait_until(lambda: len(reasons) == 1)
    stream.lose_lock("L2", "NOT_STARTED")  # seen even though the only handler is busy
    stream.lose_lock("L1", "RENEWAL_LIMIT")
    await wait_until(lambda: len(reasons) == 2)
    finish.set()
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert reasons == [None, "RENEWAL_LIMIT"]
    assert stream.started == ["L1", "L3"]
    assert stream.settled == [("ack", "L3")]  # neither L1 nor L2


async def test_reclaims_its_locks_under_a_running_handler_when_the_stream_breaks() -> None:
    first, second = FakeStream(), FakeStream()
    client = FakeClient(first, second)
    handled: list[str] = []
    finish = asyncio.Event()

    async def handler(ctx: QueueMessageContext) -> None:
        handled.append(ctx.lock_id)
        await finish.wait()

    consumer, _ = make_consumer(client, QueueConsumerOptions(max_concurrent_handlers=1, max_active_messages=2), handler)
    consumer.start()
    first.deliver("L1")
    first.deliver("L2")
    await wait_until(lambda: len(handled) == 1)
    first.break_()
    await wait_until(lambda: second.started == ["L1"])  # its handler is running: said again on the new stream
    finish.set()
    await wait_until(lambda: len(second.settled) == 2)
    await consumer.stop()

    assert client.held(1) == [("L1", True), ("L2", False)]
    assert (first.settled, second.settled) == ([], [("ack", "L1"), ("ack", "L2")])
    assert handled == ["L1", "L2"]  # neither ran twice


async def test_an_ack_made_while_disconnected_goes_on_the_next_stream_even_when_stopping() -> None:
    first, second = FakeStream(), FakeStream()
    client = FakeClient(first, second)
    finish = asyncio.Event()

    async def handler(_ctx: QueueMessageContext) -> None:
        await finish.wait()

    consumer, _ = make_consumer(client, QueueConsumerOptions(), handler)
    waiting, release = hold_reconnect(consumer)
    consumer.start()
    first.deliver("L1")
    await wait_until(lambda: len(first.started) == 1)
    first.break_()
    await asyncio.wait_for(waiting.wait(), timeout=2)
    stopping = asyncio.ensure_future(consumer.stop())
    finish.set()
    await asyncio.sleep(0.02)
    release.set()
    await asyncio.wait_for(stopping, timeout=2)

    assert client.held(1) == [("L1", True)]
    assert second.stopping == [["L1"]]  # the server mustn't return it before its ack arrives
    assert second.settled == [("ack", "L1")]


async def test_resends_only_the_acks_the_server_may_have_missed() -> None:
    first, second = FakeStream(), FakeStream()
    client = FakeClient(first, second)
    consumer, _ = make_consumer(client, QueueConsumerOptions(max_concurrent_handlers=1, max_active_messages=2), noop)
    consumer.start()
    for lock_id in ("L1", "L2", "L3"):
        first.deliver(lock_id)
    await wait_until(lambda: len(first.settled) == 3)
    first.break_()
    await wait_until(lambda: len(second.settled) == 2)
    await consumer.stop()

    # L3 was delivered to a window of 2, so L1 had been settled by then.
    assert client.held(1) == [("L2", True), ("L3", True)]
    assert second.settled == [("ack", "L2"), ("ack", "L3")]
    assert all(h.delivery.text is None for h in client.opened[1]["held_locks"])  # payloads aren't kept for it


async def test_gives_up_on_its_locks_when_it_cant_reconnect_within_the_lock_ttl() -> None:
    first = FakeStream()
    client = FakeClient(first, FakeStream())
    reasons: list[str | None] = []

    async def handler(ctx: QueueMessageContext) -> None:
        try:
            await asyncio.sleep(3600)
        finally:
            reasons.append(ctx.lock_lost_reason)

    consumer, _ = make_consumer(client, QueueConsumerOptions(lock_ttl_seconds=0.1), handler)
    _, release = hold_reconnect(consumer)
    consumer.start()
    first.deliver("L1")
    await wait_until(lambda: len(first.started) == 1)
    first.break_()
    await wait_until(lambda: len(reasons) == 1)
    release.set()
    await wait_until(lambda: len(client.opened) == 2)
    await consumer.stop()

    assert reasons == ["STREAM_LOST"]
    assert client.held(1) == []


async def test_moves_to_another_server_with_its_locks_when_its_own_ends_the_stream() -> None:
    first, second = FakeStream(), FakeStream()
    client = FakeClient(first, second)
    finish = asyncio.Event()

    async def handler(_ctx: QueueMessageContext) -> None:
        await finish.wait()

    consumer, delays = make_consumer(client, QueueConsumerOptions(), handler)
    consumer.start()
    first.deliver("L1")
    await wait_until(lambda: len(first.started) == 1)
    first.end()
    await wait_until(lambda: len(client.opened) == 2)
    finish.set()
    await wait_until(lambda: len(second.settled) == 1)
    await consumer.stop()

    assert client.held(1) == [("L1", True)]
    assert second.settled == [("ack", "L1")]
    assert delays[0] <= 0.5


async def test_stop_tells_the_server_what_is_still_running() -> None:
    stream = FakeStream()
    finish = asyncio.Event()

    async def handler(_ctx: QueueMessageContext) -> None:
        await finish.wait()

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(max_concurrent_handlers=1, max_active_messages=2), handler)
    consumer.start()
    stream.deliver("L1")
    stream.deliver("L2")
    await wait_until(lambda: len(stream.started) == 1)
    stopping = asyncio.ensure_future(consumer.stop())
    await wait_until(lambda: len(stream.stopping) == 1)

    assert stream.stopping == [["L1"]]
    assert not stream.closed
    finish.set()
    await asyncio.wait_for(stopping, timeout=2)
    assert stream.settled == [("ack", "L1")]


async def test_stop_with_nothing_running_winds_the_stream_down_before_closing_it() -> None:
    stream = FakeStream()
    client = FakeClient(stream)
    consumer, _ = make_consumer(client, QueueConsumerOptions(), noop)
    consumer.start()
    await wait_until(lambda: len(client.opened) == 1)
    await asyncio.sleep(0.01)
    await consumer.stop()

    assert stream.stopping == [[]]  # else messages on their way would count as delivered


async def test_stop_gives_up_reconnecting_at_the_drain_timeout() -> None:
    stream = FakeStream()
    finish = asyncio.Event()

    async def handler(_ctx: QueueMessageContext) -> None:
        await finish.wait()

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(drain_timeout_seconds=0.1), handler)
    waiting, _release = hold_reconnect(consumer)
    consumer.start()
    stream.deliver("L1")
    await wait_until(lambda: len(stream.started) == 1)
    stream.break_()
    await asyncio.wait_for(waiting.wait(), timeout=2)
    finish.set()
    began = time.monotonic()
    await asyncio.wait_for(consumer.stop(), timeout=2)  # its ack has no stream to go on

    assert time.monotonic() - began >= 0.09


async def test_cancelling_a_handler_never_cancels_a_write_which_would_break_the_stream() -> None:
    stream = FakeStream()
    stream.write_seconds = 0.05
    client = FakeClient(stream)
    ran: list[str] = []

    async def handler(ctx: QueueMessageContext) -> None:
        ran.append(ctx.lock_id)

    consumer, _ = make_consumer(client, QueueConsumerOptions(), handler)
    consumer.start()
    stream.deliver("L1")
    stream.deliver("L2")
    await asyncio.sleep(0.02)  # reporting that they started
    stream.lose_lock("L1", "LOCK_NOT_FOUND")
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert ran == ["L2"]
    assert stream.settled == [("ack", "L2")]
    assert len(client.opened) == 1


async def test_a_handler_whose_own_work_was_cancelled_counts_as_failed() -> None:
    stream = FakeStream()

    async def handler(_ctx: QueueMessageContext) -> None:
        raise asyncio.CancelledError

    consumer, _ = make_consumer(FakeClient(stream), QueueConsumerOptions(), handler)
    consumer.start()
    stream.deliver("L1")
    await wait_until(lambda: len(stream.settled) == 1)
    await consumer.stop()

    assert stream.settled == [("nack", "L1")]
