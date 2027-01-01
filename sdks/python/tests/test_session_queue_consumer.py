from __future__ import annotations

import asyncio
import time
from collections.abc import AsyncIterator, Awaitable, Callable
from dataclasses import dataclass, replace

import pytest

from daprmq_client import DaprMQError, LockNotFoundError, NoSessionsAvailableError, SessionDelivery, SessionLostError
from daprmq_client.session_queue_consumer import (
    SessionHandlerFailureAction,
    SessionMessageContext,
    SessionQueueConsumer,
    SessionQueueConsumerOptions,
)


@dataclass
class DeliveryHandle:
    delivery: SessionDelivery
    acked: list[bool]
    dead_lettered: list[bool]
    nacked: list[bool]


def make_delivery(session_id: str, lock_id: str, **expiry: object) -> DeliveryHandle:
    acked = [False]
    dead_lettered = [False]
    nacked = [False]

    async def ack() -> None:
        acked[0] = True

    async def dead_letter() -> None:
        dead_lettered[0] = True

    async def nack() -> None:
        nacked[0] = True

    delivery = SessionDelivery(
        session_id=session_id,
        lock_id=lock_id,
        text="{}",
        priority=0,
        lock_expires_at=0,
        ack=ack,
        dead_letter=dead_letter,
        nack=nack,
        **expiry,
    )
    return DeliveryHandle(delivery=delivery, acked=acked, dead_lettered=dead_lettered, nacked=nacked)


async def macrotask_yield() -> None:
    await asyncio.sleep(0)


async def single_item_then_complete(delivery: SessionDelivery, **_kwargs: object) -> AsyncIterator[SessionDelivery]:
    await macrotask_yield()
    yield delivery


async def throwing_sequence(err: Exception, **_kwargs: object) -> AsyncIterator[SessionDelivery]:
    await macrotask_yield()
    raise err
    yield  # pragma: no cover - makes this an async generator


async def wait_until(condition, timeout: float = 2.0) -> None:
    start = time.monotonic()
    while not condition() and time.monotonic() - start < timeout:
        await asyncio.sleep(0.01)


class FakeClient:
    def __init__(self, factory) -> None:
        self.factory = factory
        self.call_count = 0

    def consume_session(self, queue_id: str, **kwargs: object) -> AsyncIterator[SessionDelivery]:
        self.call_count += 1
        return self.factory()


async def test_claims_delivers_handles_and_acks_on_the_happy_path() -> None:
    handle = make_delivery("s1", "L1")
    handler_called = asyncio.Event()

    client = FakeClient(lambda: single_item_then_complete(handle.delivery))

    async def handler(ctx: SessionMessageContext) -> None:
        assert ctx.session_id == "s1"
        assert ctx.lock_id == "L1"
        handler_called.set()

    consumer = SessionQueueConsumer(client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1), handler)

    consumer.start()
    await handler_called.wait()
    await wait_until(lambda: handle.acked[0])
    await consumer.stop()

    assert handle.acked[0] is True
    assert handle.dead_lettered[0] is False


async def test_backs_off_doubling_on_repeated_no_sessions_available_then_resets() -> None:
    delays: list[float] = []
    call_count = [0]

    def factory():
        call_count[0] += 1
        if call_count[0] <= 3:
            return throwing_sequence(NoSessionsAvailableError("none"))
        return single_item_then_complete(make_delivery("s1", "L1").delivery)

    client = FakeClient(factory)

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    consumer = SessionQueueConsumer(
        client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, min_backoff_seconds=1, max_backoff_seconds=60), handler
    )

    async def fake_delay(seconds: float) -> None:
        delays.append(seconds)
        await asyncio.sleep(0)

    consumer.delay = fake_delay

    consumer.start()
    await wait_until(lambda: len(delays) >= 3)
    await consumer.stop()

    assert len(delays) >= 3
    assert delays[0] == 1
    assert delays[1] == 2
    assert delays[2] == 4


async def test_caps_backoff_at_max_backoff_seconds() -> None:
    delays: list[float] = []

    client = FakeClient(lambda: throwing_sequence(NoSessionsAvailableError("none")))

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    consumer = SessionQueueConsumer(
        client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, min_backoff_seconds=1, max_backoff_seconds=4), handler
    )

    async def fake_delay(seconds: float) -> None:
        delays.append(seconds)
        await asyncio.sleep(0)

    consumer.delay = fake_delay

    consumer.start()
    await wait_until(lambda: len(delays) >= 5)
    await consumer.stop()

    assert len(delays) >= 5
    assert delays[0] == 1
    assert delays[1] == 2
    assert delays[2] == 4
    assert delays[3] == 4  # capped
    assert delays[4] == 4


async def test_dead_letters_the_message_by_default_when_the_handler_throws() -> None:
    handle = make_delivery("s1", "L1")
    dead_letter_triggered = asyncio.Event()

    client = FakeClient(lambda: single_item_then_complete(handle.delivery))

    async def handler(_ctx: SessionMessageContext) -> None:
        dead_letter_triggered.set()
        raise RuntimeError("handler blew up")

    consumer = SessionQueueConsumer(
        client,
        "q",
        SessionQueueConsumerOptions(max_concurrent_sessions=1, on_handler_exception=SessionHandlerFailureAction.DEAD_LETTER_MESSAGE),
        handler,
    )

    consumer.start()
    await dead_letter_triggered.wait()
    await wait_until(lambda: handle.dead_lettered[0])
    await consumer.stop()

    assert handle.dead_lettered[0] is True
    assert handle.acked[0] is False


async def test_nack_message_nacks_instead_of_dead_lettering_when_the_handler_throws() -> None:
    handle = make_delivery("s1", "L1")

    client = FakeClient(lambda: single_item_then_complete(handle.delivery))

    async def handler(_ctx: SessionMessageContext) -> None:
        raise RuntimeError("handler blew up")

    consumer = SessionQueueConsumer(
        client,
        "q",
        SessionQueueConsumerOptions(max_concurrent_sessions=1, on_handler_exception=SessionHandlerFailureAction.NACK_MESSAGE),
        handler,
    )

    consumer.start()
    await wait_until(lambda: handle.nacked[0])
    await consumer.stop()

    assert handle.nacked[0] is True
    assert handle.dead_lettered[0] is False
    assert handle.acked[0] is False


async def test_abandon_session_does_not_dead_letter_and_keeps_the_slot_alive() -> None:
    handle = make_delivery("s1", "L1")
    client = FakeClient(lambda: single_item_then_complete(handle.delivery))

    handler_ran = asyncio.Event()

    async def handler(_ctx: SessionMessageContext) -> None:
        handler_ran.set()
        raise RuntimeError("handler blew up")

    consumer = SessionQueueConsumer(
        client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, on_handler_exception=SessionHandlerFailureAction.ABANDON_SESSION), handler
    )

    consumer.start()
    await handler_ran.wait()
    await wait_until(lambda: client.call_count >= 2)
    await consumer.stop()

    assert handle.dead_lettered[0] is False
    assert handle.acked[0] is False
    assert client.call_count >= 2


class StreamingClient:
    """Hands out ``items`` on each stream, then waits; like the real stream, it hands out nothing
    further once ``cancel`` is set, then ends. Records how each stream was closed."""

    def __init__(self, *items: SessionDelivery) -> None:
        self.items = items
        self.cancel_events: list[asyncio.Event] = []
        self.closed: list[bool] = []

    def consume_session(self, queue_id: str, *, cancel: asyncio.Event, **_kwargs: object) -> AsyncIterator[SessionDelivery]:
        self.cancel_events.append(cancel)
        index = len(self.closed)
        self.closed.append(False)
        return self._stream(cancel, index)

    async def _stream(self, cancel: asyncio.Event, index: int) -> AsyncIterator[SessionDelivery]:
        try:
            for item in self.items:
                if cancel.is_set():
                    return
                yield item
            await cancel.wait()
        finally:
            self.closed[index] = True


async def test_stop_during_a_handler_lets_it_finish_and_ack_before_closing_the_stream() -> None:
    handle = make_delivery("s1", "L1")
    client = StreamingClient(handle.delivery)
    entered = asyncio.Event()
    observed: dict[str, bool] = {}

    async def handler(_ctx: SessionMessageContext) -> None:
        entered.set()
        await asyncio.sleep(0.2)
        observed["stream_closed_under_handler"] = client.closed[0] or client.cancel_events[0].is_set()

    consumer = SessionQueueConsumer(client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1), handler)
    consumer.start()
    await entered.wait()
    await consumer.stop()

    assert observed == {"stream_closed_under_handler": False}
    assert handle.acked[0] is True, "stop() returned before the in-flight message was acked"
    assert client.closed[0] is True, "stop() returned before the stream closed"


async def test_stop_past_the_drain_timeout_cancels_the_handler() -> None:
    handle = make_delivery("s1", "L1")
    client = StreamingClient(handle.delivery)
    entered = asyncio.Event()
    cancelled = asyncio.Event()

    async def handler(_ctx: SessionMessageContext) -> None:
        entered.set()
        try:
            await asyncio.sleep(3600)
        except asyncio.CancelledError:
            cancelled.set()
            raise

    consumer = SessionQueueConsumer(
        client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, drain_timeout_seconds=0.1), handler
    )
    consumer.start()
    await entered.wait()
    started = time.monotonic()
    await consumer.stop()

    assert time.monotonic() - started < 2
    assert cancelled.is_set()
    assert handle.acked[0] is False
    assert handle.dead_lettered[0] is False


async def test_a_lost_session_cancels_its_handler_and_settles_nothing_more() -> None:
    first, second = make_delivery("s1", "L1"), make_delivery("s1", "L2")
    lose = asyncio.Event()

    async def losing_session() -> AsyncIterator[SessionDelivery]:
        yield first.delivery
        yield second.delivery
        await lose.wait()
        raise SessionLostError("lease lost")

    client = FakeClient(lambda: losing_session() if client.call_count == 1 else throwing_sequence(NoSessionsAvailableError("none")))
    handled: list[str] = []
    reasons: list[str | None] = []

    async def handler(ctx: SessionMessageContext) -> None:
        handled.append(ctx.lock_id)
        reasons.append(ctx.lock_lost_reason)
        lose.set()
        try:
            await asyncio.sleep(5)
        finally:
            reasons.append(ctx.lock_lost_reason)

    consumer = SessionQueueConsumer(client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, prefetch_count=2), handler)
    consumer.delay = lambda _seconds: asyncio.sleep(0.001)
    consumer.start()
    await wait_until(lambda: client.call_count >= 2)
    await consumer.stop()

    assert reasons == [None, "SESSION_LOST"]
    assert handled == ["L1"]  # L2 went with the session
    assert not any(flag[0] for d in (first, second) for flag in (d.acked, d.dead_lettered, d.nacked))


async def test_stop_while_idle_closes_the_stream_promptly() -> None:
    client = StreamingClient()

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    consumer = SessionQueueConsumer(client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1), handler)
    consumer.start()
    await wait_until(lambda: len(client.cancel_events) == 1)
    started = time.monotonic()
    await consumer.stop()

    assert time.monotonic() - started < 1
    assert client.cancel_events[0].is_set()
    assert client.closed[0] is True


async def test_stop_during_a_handler_does_not_start_a_prefetched_message() -> None:
    first = make_delivery("s1", "L1")
    second = make_delivery("s1", "L2")
    client = StreamingClient(first.delivery, second.delivery)
    entered = asyncio.Event()
    handled: list[str] = []

    async def handler(ctx: SessionMessageContext) -> None:
        handled.append(ctx.lock_id)
        entered.set()
        await asyncio.sleep(0.1)

    consumer = SessionQueueConsumer(
        client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, prefetch_count=2), handler
    )
    consumer.start()
    await entered.wait()
    await consumer.stop()

    assert handled == ["L1"]
    assert first.acked[0] is True
    assert second.acked[0] is False


async def test_stop_drains_gracefully_without_throwing() -> None:
    client = FakeClient(lambda: throwing_sequence(NoSessionsAvailableError("none")))

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    consumer = SessionQueueConsumer(client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=2), handler)
    consumer.delay = lambda _seconds: macrotask_yield()

    consumer.start()
    await asyncio.sleep(0.02)
    await consumer.stop()  # must not raise


async def test_passes_session_idle_timeout_seconds_to_each_stream() -> None:
    calls: list[dict[str, object]] = []
    claimed = asyncio.Event()

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    class RecordingClient:
        def consume_session(self, queue_id: str, **kwargs: object) -> AsyncIterator[SessionDelivery]:
            calls.append(kwargs)
            claimed.set()
            return throwing_sequence(NoSessionsAvailableError("none"))

    consumer = SessionQueueConsumer(
        RecordingClient(), "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, session_idle_timeout_seconds=2), handler
    )
    consumer.start()
    await claimed.wait()
    await consumer.stop()

    assert calls[0]["session_idle_timeout_seconds"] == 2


def test_raises_when_target_session_id_set_without_max_concurrent_sessions_1() -> None:
    client = FakeClient(lambda: single_item_then_complete(make_delivery("s1", "L1").delivery))

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    with pytest.raises(ValueError):
        SessionQueueConsumer(
            client, "q", SessionQueueConsumerOptions(target_session_id="s1", max_concurrent_sessions=2), handler
        )


# --- Resuming a session on another stream ---


class ScriptedClient:
    """A client whose nth consume_session stream hands out the lock ids of scripts[n], assigned session s1 with
    token T. As the real client does, it hands held deliveries out again first, and hands out nothing once
    ``cancel`` is set. Settlements are recorded by stream."""

    def __init__(self, *scripts: Callable[..., AsyncIterator[str]]) -> None:
        self.scripts = list(scripts)
        self.opened: list[dict] = []
        self.settles: list[str] = []

    async def consume_session(self, queue_id: str, **options) -> AsyncIterator[SessionDelivery]:
        self.opened.append(options)
        n = len(self.opened)
        if not self.scripts:
            raise NoSessionsAvailableError("none")
        script = self.scripts.pop(0)
        options["on_assigned"]("s1", "T")
        for held in options["resume"].held if options["resume"] else ():
            yield self._delivery(held.lock_id, n)
        async for lock_id in script(options["cancel"]):
            yield self._delivery(lock_id, n)

    def _delivery(self, lock_id: str, n: int) -> SessionDelivery:
        def record(how: str) -> Callable[[], Awaitable[None]]:
            async def settle() -> None:
                self.settles.append(f"{how} {lock_id} on {n}")

            return settle

        return replace(make_delivery("s1", lock_id).delivery, ack=record("ack"), nack=record("nack"), dead_letter=record("dead-letter"))


def deliver_then_end(when: asyncio.Event, error: Exception | None, *lock_ids: str):
    """Hands out the lock ids, then fails (or, for a server shutting down, just ends) once told."""

    async def script(cancel: asyncio.Event) -> AsyncIterator[str]:
        for lock_id in lock_ids:
            yield lock_id
        waits = [asyncio.ensure_future(when.wait()), asyncio.ensure_future(cancel.wait())]
        await asyncio.wait(waits, return_when=asyncio.FIRST_COMPLETED)
        for wait in waits:
            wait.cancel()
        if error is not None and not cancel.is_set():
            raise error

    return script


def stays_open(*lock_ids: str):
    return deliver_then_end(asyncio.Event(), None, *lock_ids)


def broken() -> Exception:
    return ConnectionResetError("reset")


def already() -> asyncio.Event:
    event = asyncio.Event()
    event.set()
    return event


async def until(condition, what: str) -> None:
    await wait_until(condition)
    assert condition(), f"timed out waiting for {what}"


def resuming_consumer(client, handler, *, delay=None, **options) -> SessionQueueConsumer:
    consumer = SessionQueueConsumer(
        client, "q", SessionQueueConsumerOptions(max_concurrent_sessions=1, prefetch_count=2, drain_timeout_seconds=1, **options), handler
    )
    consumer.delay = delay or (lambda _seconds: asyncio.sleep(0.01))
    return consumer


@pytest.mark.parametrize("error", [broken(), None], ids=["broken", "server shutting down"])
async def test_stream_ends_under_a_handler_it_carries_on_and_settles_on_the_stream_that_resumed_the_session(error) -> None:
    end, finish = asyncio.Event(), asyncio.Event()
    client = ScriptedClient(deliver_then_end(end, error, "L1", "L2"), stays_open("L3"))
    contexts: list[SessionMessageContext] = []

    async def handler(ctx: SessionMessageContext) -> None:
        contexts.append(ctx)
        if ctx.lock_id == "L1":
            await finish.wait()

    async with resuming_consumer(client, handler):
        await until(lambda: len(contexts) == 1, "L1 to start")
        end.set()
        await until(lambda: len(client.opened) == 2, "the session to be resumed")
        finish.set()
        await until(lambda: len(client.settles) == 3, "every message to be settled")

    assert client.settles == ["ack L1 on 2", "ack L2 on 2", "ack L3 on 2"]
    first, second = client.opened
    assert first["resume"] is None
    assert (second["session_id"], second["resume"].token) == ("s1", "T")
    assert [d.lock_id for d in second["resume"].held] == ["L1", "L2"]
    assert [c.lock_id for c in contexts] == ["L1", "L2", "L3"]  # in order, once each
    assert [c.lock_lost_reason for c in contexts] == [None] * 3


async def test_an_ack_made_while_disconnected_is_sent_on_the_next_stream_and_nothing_else_starts_until_then() -> None:
    end, finish, reconnect = asyncio.Event(), asyncio.Event(), asyncio.Event()
    client = ScriptedClient(deliver_then_end(end, broken(), "L1", "L2"), stays_open())
    handled: list[str] = []

    async def handler(ctx: SessionMessageContext) -> None:
        handled.append(ctx.lock_id)
        await finish.wait()

    async with resuming_consumer(client, handler, delay=lambda _seconds: reconnect.wait()):
        await until(lambda: handled == ["L1"], "L1 to start")
        end.set()
        await asyncio.sleep(0.03)
        finish.set()
        await asyncio.sleep(0.05)
        assert handled == ["L1"]
        assert client.settles == []

        reconnect.set()
        await until(lambda: len(client.settles) == 2, "both to be settled")

    assert client.settles == ["ack L1 on 2", "ack L2 on 2"]


async def test_an_ack_sent_just_before_the_break_is_sent_again_as_it_may_not_have_arrived() -> None:
    end = asyncio.Event()
    client = ScriptedClient(deliver_then_end(end, broken(), "L1"), stays_open())

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    async with resuming_consumer(client, handler):
        await until(lambda: len(client.settles) == 1, "the first ack")
        end.set()
        await until(lambda: len(client.settles) == 2, "the second ack")
        # The server says it was settled already; that's no reason to let go of the session.
        client.opened[1]["on_settle_failed"]("L1", LockNotFoundError("gone"))
        await asyncio.sleep(0.05)
        assert len(client.opened) == 2

    assert client.settles == ["ack L1 on 1", "ack L1 on 2"]


async def test_not_reconnected_within_the_lease_cancels_the_handler_and_claims_anew() -> None:
    client = ScriptedClient(deliver_then_end(already(), broken(), "L1"))

    class RefusingClient:
        def consume_session(self, queue_id: str, **options) -> AsyncIterator[SessionDelivery]:
            if options.get("resume") is None:
                return client.consume_session(queue_id, **options)
            client.opened.append(options)
            return throwing_sequence(broken())

    reasons: list[str | None] = []

    async def handler(ctx: SessionMessageContext) -> None:
        try:
            await asyncio.sleep(60)
        finally:
            reasons.append(ctx.lock_lost_reason)

    async with resuming_consumer(RefusingClient(), handler, lease_seconds=1):
        await until(lambda: len(reasons) == 1, "the handler to be cancelled")
        await until(lambda: client.opened[-1]["resume"] is None, "a new claim")

    assert reasons == ["STREAM_LOST"]
    assert sum(o["resume"] is not None for o in client.opened) > 1  # it kept trying until then
    assert client.opened[-1]["session_id"] is None  # any session


async def test_session_lost_while_resuming_tells_the_handler_and_claims_anew() -> None:
    async def lost(_cancel: asyncio.Event) -> AsyncIterator[str]:
        raise SessionLostError("lease ran out")
        yield  # pragma: no cover - makes this an async generator

    client = ScriptedClient(deliver_then_end(already(), broken(), "L1"), lost)
    reasons: list[str | None] = []

    async def handler(ctx: SessionMessageContext) -> None:
        try:
            await asyncio.sleep(60)
        finally:
            reasons.append(ctx.lock_lost_reason)

    async with resuming_consumer(client, handler):
        await until(lambda: len(client.opened) > 2, "a new claim")

    assert reasons == ["SESSION_LOST"]
    assert (client.opened[2]["session_id"], client.opened[2]["resume"]) == (None, None)
    assert client.settles == []


async def test_stop_while_disconnected_still_acks_through_the_next_stream() -> None:
    end, finish = asyncio.Event(), asyncio.Event()
    client = ScriptedClient(deliver_then_end(end, broken(), "L1", "L2"), stays_open())
    handled: list[str] = []

    async def handler(ctx: SessionMessageContext) -> None:
        handled.append(ctx.lock_id)
        await finish.wait()

    consumer = resuming_consumer(client, handler)
    consumer.start()
    await until(lambda: handled == ["L1"], "L1 to start")
    stopping = asyncio.ensure_future(consumer.stop())
    await asyncio.sleep(0)
    end.set()
    await until(lambda: len(client.opened) == 2, "the session to be resumed")
    stop = client.opened[1]["stopping"]
    assert stop.event.is_set()
    assert stop.still_to_settle() == ["L1"]  # L2 is the server's to return
    finish.set()
    await asyncio.wait_for(stopping, timeout=2)

    assert client.settles == ["ack L1 on 2"]
    assert handled == ["L1"]


async def test_a_rejected_settlement_lets_the_session_go_so_the_item_is_delivered_again_in_order() -> None:
    client = ScriptedClient(stays_open("L1"))

    async def handler(_ctx: SessionMessageContext) -> None:
        pass

    async with resuming_consumer(client, handler):
        await until(lambda: len(client.settles) == 1, "the ack")
        client.opened[0]["on_settle_failed"]("L1", DaprMQError("dead-letter queue unreachable", "DLQ_ENQUEUE_FAILED"))
        await until(lambda: len(client.opened) > 1, "a new claim")

    assert client.opened[1]["resume"] is None
