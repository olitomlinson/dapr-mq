from __future__ import annotations

import builtins

import asyncio
import contextlib
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from enum import Enum
from typing import Any, Protocol

import grpc

from .errors import (
    NoSessionsAvailableError,
    SessionActorUnavailableError,
    SessionLockedError,
    SessionLostError,
    SessionNotFoundError,
)
from .payload import DeliveredPayload, OpenObject, PayloadStream
from .types import SessionDelivery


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
        """SESSION_LOST once the session's lease has been lost, None while it is held. Once it is set, the
        handler is cancelled too: the session may already be with another consumer, and this message won't
        be settled."""
        return self._lost_reason()


@dataclass
class _Slot:
    handling: bool = False
    # Closes the slot's current stream: set when stopping begins if the slot is idle, otherwise the
    # slot leaves the stream once the running message is settled.
    close_stream: asyncio.Event = field(default_factory=asyncio.Event)
    session_lost: bool = False
    handler: asyncio.Task[None] | None = None
    """The running handler's own task, which never writes to the stream: cancelling a write would cancel it."""


class _SessionAbandoned(Exception):
    """A handler failed under ABANDON_SESSION or BOTH: ends the slot's current stream early."""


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
        cancel: asyncio.Event | None = None,
    ) -> Any: ...


class SessionQueueConsumer:
    """Manages a pool of `max_concurrent_sessions` independent slots, each looping over a
    `consume_session` stream: claim a session, hand each delivered item to the caller's handler,
    ack/dead_letter it, and repeat until the session drains - then claim another. Backoff on a
    failed claim doubles on a miss, resets on a successful claim, and is capped.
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

        self._stop_event = asyncio.Event()
        self._slots = [_Slot() for _ in range(options.max_concurrent_sessions)]
        self._slot_tasks: list[asyncio.Task[None]] | None = None

    def start(self) -> None:
        self._slot_tasks = [asyncio.ensure_future(self._run_slot(slot)) for slot in self._slots]

    async def stop(self) -> None:
        """Stops claiming new sessions, lets in-flight handlers finish and settle for up to
        drain_timeout_seconds (then cancels them), and returns once every stream has closed -
        closing the stream is itself what releases the session, no separate release_session call
        is needed here. Prefetched, unhandled messages return with their session."""
        self._stop_event.set()
        for slot in self._slots:
            if not slot.handling:
                slot.close_stream.set()

        if self._slot_tasks:
            _, pending = await asyncio.wait(self._slot_tasks, timeout=self.options.drain_timeout_seconds)
            for task in pending:
                task.cancel()  # cancels the running handler
            if pending:
                await asyncio.wait(pending)

    async def __aenter__(self) -> SessionQueueConsumer:
        self.start()
        return self

    async def __aexit__(self, *exc_info: object) -> None:
        await self.stop()

    async def _run_slot(self, slot: _Slot) -> None:
        backoff_seconds = self.options.min_backoff_seconds

        while not self._stop_event.is_set():
            session_was_claimed = False
            slot.close_stream = asyncio.Event()
            slot.session_lost = False
            reading: asyncio.Task[None] | None = None
            try:
                stream = self.client.consume_session(
                    self.queue_id,
                    session_id=self.options.target_session_id,
                    lease_seconds=self.options.lease_seconds,
                    prefetch_count=self.options.prefetch_count,
                    session_idle_timeout_seconds=self.options.session_idle_timeout_seconds,
                    cancel=slot.close_stream,
                )
                # Read even while a handler runs (the server sends at most prefetch_count), so a lost session is
                # seen at once.
                deliveries: asyncio.Queue[SessionDelivery | Exception | None] = asyncio.Queue()
                reading = asyncio.ensure_future(self._read_session(slot, stream, deliveries))
                while (delivery := await deliveries.get()) is not None:
                    if isinstance(delivery, Exception):
                        raise delivery
                    session_was_claimed = True
                    if self._stop_event.is_set() or slot.session_lost:
                        break  # stopping, or gone with the session: don't start another, even a prefetched one
                    slot.handling = True
                    try:
                        await self._handle_delivery(slot, delivery)
                    finally:
                        slot.handling = False
                    if self._stop_event.is_set():
                        break

                session_was_claimed = True  # stream ended cleanly after a successful claim (drained)
            except asyncio.CancelledError:
                raise
            except grpc.aio.AioRpcError as exc:
                if exc.code() == grpc.StatusCode.CANCELLED and self._stop_event.is_set():
                    break
                session_was_claimed = False
            except (NoSessionsAvailableError, SessionNotFoundError, SessionLockedError, SessionActorUnavailableError):
                pass  # claim itself failed - fall through to backoff below
            except SessionLostError:
                session_was_claimed = True  # claim succeeded; the lease was lost afterward
            except Exception:
                if self._stop_event.is_set():
                    break
                # Any other exception surfacing mid-stream - including
                # _handle_delivery's _SessionAbandoned - ends this slot's
                # current stream early. session_was_claimed is already true by the time the async
                # for body can raise, so the outer loop below retries immediately rather than
                # backing off as if the claim itself had failed.
            finally:
                # Closing the stream, and waiting for that, releases the session.
                slot.close_stream.set()
                if reading is not None:
                    await reading

            if self._stop_event.is_set():
                break

            if session_was_claimed:
                backoff_seconds = self.options.min_backoff_seconds
                continue

            try:
                await self.delay(backoff_seconds)
            except asyncio.CancelledError:
                break

            backoff_seconds = min(backoff_seconds * 2, self.options.max_backoff_seconds)

    async def _read_session(self, slot: _Slot, stream: Any, deliveries: asyncio.Queue[SessionDelivery | Exception | None]) -> None:
        """Moves a session's deliveries to ``deliveries``, then how its stream ended: None, or an exception."""
        ended: Exception | None = None
        try:
            async with contextlib.aclosing(stream):
                async for delivery in stream:
                    deliveries.put_nowait(delivery)
        except Exception as exc:
            ended = exc
            if isinstance(exc, SessionLostError):
                slot.session_lost = True
                if slot.handler is not None:
                    slot.handler.cancel()
        deliveries.put_nowait(ended)

    async def _handle_delivery(self, slot: _Slot, delivery: SessionDelivery) -> None:
        context = SessionMessageContext(
            queue_id=self.queue_id,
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
            _lost_reason=lambda: "SESSION_LOST" if slot.session_lost else None,
        )

        async def run() -> None:
            await self.handler(context)

        slot.handler = handler = asyncio.ensure_future(run())
        try:
            await asyncio.wait({handler})
        except asyncio.CancelledError:  # the drain timeout
            handler.cancel()
            await asyncio.wait({handler})
            raise
        finally:
            slot.handler = None
        failed = handler.cancelled() or handler.exception() is not None
        if slot.session_lost:
            return  # no longer this consumer's to settle

        if not failed:
            await delivery.ack()
            return
        if self._stop_event.is_set():
            return  # left unsettled, to return with the session
        action = self.options.on_handler_exception
        if action in (SessionHandlerFailureAction.DEAD_LETTER_MESSAGE, SessionHandlerFailureAction.BOTH):
            await delivery.dead_letter()
        if action == SessionHandlerFailureAction.NACK_MESSAGE:
            await delivery.nack()
        if action in (SessionHandlerFailureAction.ABANDON_SESSION, SessionHandlerFailureAction.BOTH):
            raise _SessionAbandoned
