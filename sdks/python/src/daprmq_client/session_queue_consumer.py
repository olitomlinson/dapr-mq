from __future__ import annotations

import builtins

import asyncio
import contextlib
import random
import time
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field, replace
from enum import Enum
from typing import Any, Protocol

from .errors import DaprMQError, LockNotFoundError, SessionLostError
from .payload import DeliveredPayload, OpenObject, PayloadStream
from .reconnect import (
    BREAK_NOTICED_WITHIN_SECONDS,
    MAX_BACKOFF_HOLDING_LOCKS_SECONDS,
    MAX_LOCK_TTL_SECONDS,
    MAX_RECONNECT_JITTER_SECONDS,
    STREAM_WORKED_AFTER_SECONDS,
    sleep_unless,
)
from .types import ConsumeStop, SessionDelivery, SessionResume


class SessionHandlerFailureAction(str, Enum):
    DEAD_LETTER_MESSAGE = "dead_letter_message"
    ABANDON_SESSION = "abandon_session"
    BOTH = "both"
    NACK_MESSAGE = "nack_message"
    """Return the message to the front of the session for redelivery."""


@dataclass
class SessionQueueConsumerOptions:
    max_concurrent_sessions: int = 4
    """Sticky routing to one specific session. Must pair with max_concurrent_sessions == 1."""
    target_session_id: str | None = None
    lease_seconds: int = 30
    """At most 300. Also how long the consumer has to reconnect after a break before it loses the session, and
    how long a session waits for another consumer after a crash."""
    prefetch_count: int = 1
    session_idle_timeout_seconds: int = 0
    """Releases a session once no message has arrived for this long, so the slot moves on to the
    next one. 0 = the server default (lease_seconds)."""
    min_backoff_seconds: int = 1
    max_backoff_seconds: int = 60
    on_handler_exception: SessionHandlerFailureAction = SessionHandlerFailureAction.DEAD_LETTER_MESSAGE
    drain_timeout_seconds: float = 30.0


@dataclass
class SessionMessageContext(DeliveredPayload):
    """No lease_id here (unlike the low-level unary session API) - the ConsumeSession wire
    protocol never exposes one to the client, since the server tracks the lease internally. See
    `SessionDelivery`."""

    queue_id: str
    session_id: str
    lock_id: str
    priority: int
    expiry_at: float | None = None
    """When the message expires, in Unix seconds; None if it never does."""
    expiry_ttl_seconds: int | None = None
    original_expiry_ttl_seconds: int | None = None
    """On a message from a dead-letter queue, the producer's original time to live."""
    application_properties: dict[str, str] = field(default_factory=dict)
    """The producer's application properties: string key/value pairs delivered with the item."""
    text: str | None = None
    """The payload as text, when it was sent as text."""
    bytes: builtins.bytes | None = None
    """The payload's raw bytes, when it was sent as bytes."""
    object_claim_token: str | None = None
    """Set, with ``payload_size``, when the payload is over the inline delivery cap (4 MiB by default):
    ``text`` and ``bytes`` are then None. Read it with ``open_payload()``."""
    payload_size: int | None = None
    """With ``object_claim_token``: the payload's size in bytes."""
    payload_is_text: bool | None = None
    """With ``object_claim_token``: whether the payload was sent as text rather than bytes."""
    content_type: str = "application/json"
    """The payload's media type."""
    _open_object: OpenObject | None = field(default=None, repr=False, compare=False)
    _lost_reason: Callable[[], str | None] = field(default=lambda: None, repr=False, compare=False)

    @property
    def lock_lost_reason(self) -> str | None:
        """Why the session was lost, or None while it is held. Once it is set, the handler is cancelled too: the
        session may already be with another consumer, and this message won't be settled. SESSION_LOST means its
        lease ran out or was taken, and STREAM_LOST that the consumer couldn't reconnect within
        lease_seconds."""
        return self._lost_reason()


class SessionCapableClient(Protocol):
    """The slice of DaprMQClient that SessionQueueConsumer needs - satisfied by DaprMQClient itself."""

    def consume_session(
        self,
        queue_id: str,
        *,
        session_id: str | None = None,
        lease_seconds: int = 30,
        prefetch_count: int = 1,
        session_idle_timeout_seconds: int = 0,
        resume: SessionResume | None = None,
        on_assigned: Callable[[str, str], None] | None = None,
        on_drained: Callable[[], None] | None = None,
        on_settle_failed: Callable[[str, DaprMQError], None] | None = None,
        stopping: ConsumeStop | None = None,
        cancel: asyncio.Event | None = None,
    ) -> Any: ...


class SessionQueueConsumer:
    """Manages a pool of `max_concurrent_sessions` independent slots, each looping over a
    `consume_session` stream: claim a session, hand each delivered item to the caller's handler,
    ack/dead_letter it, and repeat until the session drains - then claim another. Backoff on a
    failed claim doubles on a miss, resets on a successful claim, and is capped.

    If a stream breaks, or its server shuts down, the handler carries on: the slot resumes the session on
    another stream, and settles the message there. The handler is cancelled if the session is lost (see
    :attr:`SessionMessageContext.lock_lost_reason`), or when stop() gives up waiting for it.
    """

    def __init__(
        self,
        client: SessionCapableClient,
        queue_id: str,
        options: SessionQueueConsumerOptions,
        handler: Callable[[SessionMessageContext], Awaitable[None]],
    ) -> None:
        if options.target_session_id is not None and options.max_concurrent_sessions != 1:
            raise ValueError("target_session_id requires max_concurrent_sessions == 1.")

        self.client = client
        self.queue_id = queue_id
        self.options = options
        self.handler = handler

        # Test seam - substituted by tests to assert on requested backoff durations without
        # waiting real time.
        self.delay: Callable[[float], Awaitable[None]] = asyncio.sleep

        self._stop_event = asyncio.Event()  # no more sessions or messages are started
        self._drain_expired = asyncio.Event()
        self._sessions: set[_ClaimedSession] = set()
        self._slot_tasks: list[asyncio.Task[None]] | None = None

    def start(self) -> None:
        self._slot_tasks = [asyncio.ensure_future(self._run_slot()) for _ in range(self.options.max_concurrent_sessions)]

    async def stop(self) -> None:
        """Stops claiming new sessions, lets in-flight handlers finish and settle for up to
        drain_timeout_seconds (then cancels them), reconnecting if it has to, and returns once every stream
        has closed - closing the stream is itself what releases the session, no separate release_session call
        is needed here. Prefetched, unhandled messages return to the session at once, without counting as
        deliveries."""
        self._stop_event.set()
        for session in self._sessions:
            session.close_if_done()

        if self._slot_tasks:
            _, pending = await asyncio.wait(self._slot_tasks, timeout=self.options.drain_timeout_seconds)
            if pending:
                self._drain_expired.set()
                for session in self._sessions:
                    session.cancel_handler()
                    session.close_if_done()
                await asyncio.wait(pending)

    async def __aenter__(self) -> SessionQueueConsumer:
        self.start()
        return self

    async def __aexit__(self, *exc_info: object) -> None:
        await self.stop()

    async def _run_slot(self) -> None:
        backoff_seconds = self.options.min_backoff_seconds

        while not self._stop_event.is_set():
            session = _ClaimedSession(self)
            self._sessions.add(session)
            try:
                claimed = await session.run()
            finally:
                self._sessions.discard(session)

            if claimed:
                backoff_seconds = self.options.min_backoff_seconds
                continue
            await sleep_unless(self.delay, self._stop_event, backoff_seconds)
            backoff_seconds = min(backoff_seconds * 2, self.options.max_backoff_seconds)


@dataclass(eq=False)
class _SessionMessage:
    """One message, from its delivery until it is settled. It outlives the stream that delivered it."""

    delivery: SessionDelivery
    """Settles on the latest stream, which is open only while connected."""
    connected: bool = True
    settlement: str | None = None
    """How it was settled: the name of the delivery's method."""
    sent: bool = False
    """Whether the settlement has been written to a stream."""
    settled_at: float = 0.0


class _ClaimedSession:
    """One session, from its claim until it is drained, lost or given up. It outlives its streams: if one
    breaks, or its server shuts down, a running handler carries on while another stream resumes the session."""

    def __init__(self, consumer: SessionQueueConsumer) -> None:
        self._consumer = consumer
        self._options = consumer.options
        self._stop_event = consumer._stop_event
        self._drain_expired = consumer._drain_expired
        self._window = max(consumer.options.prefetch_count, 1)
        self._close = asyncio.Event()  # closes the stream, and ends the session with it

        self._session_id = consumer.options.target_session_id
        self._resume_token: str | None = None
        self._drained = False
        self._abandoned = False
        self._lost_reason: str | None = None

        self._waiting: list[_SessionMessage] = []  # for the handler, in order
        self._running: _SessionMessage | None = None  # until its settlement is recorded
        self._handling: asyncio.Task[None] | None = None  # until its settlement is sent
        self._handler: asyncio.Task[None] | None = None
        """The handler's own task, which never writes to the stream: cancelling a write would cancel the stream."""
        self._settled: list[_SessionMessage] = []  # oldest first, until the server must have received it
        self._reconnect_timer: asyncio.TimerHandle | None = None  # gives the session up; set while there's no stream

    async def run(self) -> bool:
        """Returns once the session is over and its handler has finished: whether one was claimed at all."""
        claimed = False
        backoff_seconds = 1.0
        while not self._close.is_set():
            opened_at = time.monotonic()
            worked = await self._serve_stream()
            claimed = claimed or worked or self._resume_token is not None
            if self._resume_token is None or self._drained or self._lost_reason is not None or self._close.is_set():
                break
            self._stream_ended()

            # A stream that worked is reopened at once, but for a short random delay, so that a gateway's
            # consumers don't all reconnect together when it goes away.
            wait_seconds = backoff_seconds
            if worked or time.monotonic() - opened_at >= STREAM_WORKED_AFTER_SECONDS:
                wait_seconds, backoff_seconds = random.uniform(0, MAX_RECONNECT_JITTER_SECONDS), 1.0
            else:
                backoff_seconds = min(backoff_seconds * 2, MAX_BACKOFF_HOLDING_LOCKS_SECONDS)
            await sleep_unless(self._consumer.delay, self._close, wait_seconds)

        self._abandoned = True  # start nothing more
        self._stop_reconnect_timer()
        if self._handling is not None:
            await self._handling
        return claimed

    async def _serve_stream(self) -> bool:
        """Runs one stream until it breaks, the server ends it, or the session is to be closed. Returns whether
        it worked: it delivered something, or the server ended it."""
        reclaiming = self._take_reclaimable()
        worked = False
        try:
            stream = self._consumer.client.consume_session(
                self._consumer.queue_id,
                session_id=self._session_id,
                lease_seconds=self._options.lease_seconds,
                prefetch_count=self._options.prefetch_count,
                session_idle_timeout_seconds=self._options.session_idle_timeout_seconds,
                resume=None
                if self._resume_token is None
                else SessionResume(self._resume_token, [m.delivery for m in reclaiming.values()]),
                on_assigned=self._assigned,
                on_drained=self._on_drained,
                on_settle_failed=self._settle_failed,
                stopping=ConsumeStop(self._stop_event, self._still_to_settle),
                cancel=self._close,
            )
            async with contextlib.aclosing(stream):
                # The stream is always read, even while a handler runs, so a lost session is seen at once.
                async for delivery in stream:
                    known = reclaiming.pop(delivery.lock_id, None)
                    if known is not None:
                        await self._reclaimed(known, delivery)
                        continue
                    worked = True
                    # Once stopping, it's never started: the server returns it.
                    self._waiting.append(_SessionMessage(delivery))
                    self._start_next()
            return True
        except SessionLostError:
            self._lose("SESSION_LOST")
            return True
        except Exception:
            return worked  # nothing to claim, or the stream broke

    def _assigned(self, session_id: str, resume_token: str) -> None:
        self._session_id, self._resume_token = session_id, resume_token
        self._stop_reconnect_timer()

    def _on_drained(self) -> None:
        self._drained = True

    def _stop_reconnect_timer(self) -> None:
        if self._reconnect_timer is not None:
            self._reconnect_timer.cancel()
            self._reconnect_timer = None

    def _stream_ended(self) -> None:
        """Leaves the session for the next stream to resume, and gives it up once its lease must have run out."""
        now = time.monotonic()
        self._settled = [
            m for m in self._settled if not (m.connected and m.sent and now - m.settled_at > BREAK_NOTICED_WITHIN_SECONDS)
        ]
        for message in (*self._settled, *self._held()):
            message.connected = False

        def give_up() -> None:
            self._lose("STREAM_LOST")
            self._close.set()

        if self._reconnect_timer is None:
            lease = min(max(self._options.lease_seconds, 1), MAX_LOCK_TTL_SECONDS)
            self._reconnect_timer = asyncio.get_running_loop().call_later(lease, give_up)

    def _held(self) -> list[_SessionMessage]:
        """Messages not yet settled, in order."""
        return [*([self._running] if self._running is not None else []), *self._waiting]

    def _take_reclaimable(self) -> dict[str, _SessionMessage]:
        """What the next stream reclaims, by lock id: every message still held, every settlement not sent yet,
        and the last ones sent, which the server may not have received. It never delivers past the window, so
        each delivery shows that earlier settlements arrived: at most a window of messages is in doubt."""
        held = self._held()
        in_doubt = self._window - len(held) - sum(not m.sent for m in self._settled)
        keep: list[_SessionMessage] = []
        for message in reversed(self._settled):
            if message.sent:
                if in_doubt <= 0:
                    continue
                in_doubt -= 1
            keep.append(message)
        self._settled = keep[::-1]
        return {m.delivery.lock_id: m for m in (*self._settled, *held)}

    async def _reclaimed(self, message: _SessionMessage, delivery: SessionDelivery) -> None:
        """A message from an earlier stream is on this one, so carry on from wherever it had got to."""
        if message.settlement is not None:
            delivery = _without_payload(delivery)
        message.delivery, message.connected, message.sent = delivery, True, False
        if message.settlement is not None:
            await self._send_settlement(message)
            self.close_if_done()
        self._start_next()

    def _still_to_settle(self) -> list[str]:
        """What the server mustn't return when this consumer stops: the message with a running handler, and ones
        whose settlement it may not have received."""
        running = [self._running] if self._running is not None else []
        return [m.delivery.lock_id for m in (*self._settled, *running)]

    def _settle_failed(self, _lock_id: str, error: DaprMQError) -> None:
        if isinstance(error, LockNotFoundError):
            return  # settled already: a settlement is sent again when the first may not have arrived
        # The item stays locked for as long as the session is held, so let the session go: it is then
        # delivered again, in order.
        self._abandoned = True
        self.close_if_done()

    def _lose(self, reason: str) -> None:
        """Records why the session was lost, and cancels its handler. Only the first reason counts."""
        if self._lost_reason is None:
            self._lost_reason = reason
            self.cancel_handler()

    def cancel_handler(self) -> None:
        if self._handler is not None:
            self._handler.cancel()

    def _start_next(self) -> None:
        """Starts the next message if no handler is running. One whose stream broke waits to be reclaimed first,
        as the session may be gone."""
        if (
            self._handling is None
            and not self._abandoned
            and not self._stop_event.is_set()
            and self._lost_reason is None
            and self._waiting
            and self._waiting[0].connected
        ):
            self._running = self._waiting.pop(0)
            self._handling = asyncio.ensure_future(self._handle(self._running))

    async def _handle(self, message: _SessionMessage) -> None:
        settlement, abandon = await self._run_handler(message.delivery)
        self._running = None
        self._abandoned = self._abandoned or abandon
        if settlement is not None:
            message.delivery = _without_payload(message.delivery)
            message.settlement, message.settled_at = settlement, time.monotonic()
            self._settled.append(message)
            while len(self._settled) > self._window and self._settled[0].sent:
                self._settled.pop(0)
            if message.connected:
                await self._send_settlement(message)  # else the next stream sends it
        self._handling = None
        self._start_next()
        self.close_if_done()

    async def _send_settlement(self, message: _SessionMessage) -> None:
        """Writes the settlement. If the stream has broken, the next one sends it."""
        delivery = message.delivery
        with contextlib.suppress(Exception):
            await getattr(delivery, message.settlement)()
            if message.delivery is delivery:
                message.sent = True

    def close_if_done(self) -> None:
        """Once stopping, or giving the session up, closes the stream when no handler is running and every
        settlement has been sent. Past the drain timeout it no longer waits for a stream to send them on."""
        if (
            (self._abandoned or self._stop_event.is_set())
            and self._handling is None
            and (self._drain_expired.is_set() or all(m.sent for m in self._settled))
        ):
            self._close.set()

    async def _run_handler(self, delivery: SessionDelivery) -> tuple[str | None, bool]:
        """Returns how to settle the message (None to leave it: it returns, or has returned, with the session),
        and whether to give the session up."""
        if self._lost_reason is not None or self._drain_expired.is_set():
            return None, True
        context = SessionMessageContext(
            queue_id=self._consumer.queue_id,
            session_id=delivery.session_id,
            lock_id=delivery.lock_id,
            text=delivery.text,
            bytes=delivery.bytes,
            priority=delivery.priority,
            expiry_at=delivery.expiry_at,
            expiry_ttl_seconds=delivery.expiry_ttl_seconds,
            original_expiry_ttl_seconds=delivery.original_expiry_ttl_seconds,
            application_properties=delivery.application_properties,
            object_claim_token=delivery.object_claim_token,
            payload_size=delivery.payload_size,
            payload_is_text=delivery.payload_is_text,
            content_type=delivery.content_type,
            _open_object=delivery._open_object,
            _lost_reason=lambda: self._lost_reason,
        )

        async def run() -> None:
            await self._consumer.handler(context)

        self._handler = handler = asyncio.ensure_future(run())
        await asyncio.wait({handler})
        self._handler = None
        failed = handler.cancelled() or handler.exception() is not None
        if self._lost_reason is not None:
            return None, True  # no longer this consumer's to settle
        if not failed:
            return "ack", False
        if self._stop_event.is_set():
            return None, True  # left unsettled, to return with the session
        action = self._options.on_handler_exception
        if action == SessionHandlerFailureAction.NACK_MESSAGE:
            return "nack", False
        if action == SessionHandlerFailureAction.ABANDON_SESSION:
            return None, True
        return "dead_letter", action == SessionHandlerFailureAction.BOTH


def _without_payload(delivery: SessionDelivery) -> SessionDelivery:
    """A settled message may be kept to settle again, which doesn't need the payload."""
    return replace(delivery, text=None, bytes=None, application_properties={}, _open_object=None)
