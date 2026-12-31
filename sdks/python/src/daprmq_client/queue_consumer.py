from __future__ import annotations

import builtins

import asyncio
import contextlib
import random
import time
from collections.abc import Awaitable, Callable, Sequence
from dataclasses import dataclass, field, replace
from enum import Enum
from typing import Any, Protocol

from .payload import DeliveredPayload, OpenObject, PayloadStream
from .types import ConsumeStop, HeldLock, QueueDelivery


class QueueHandlerFailureAction(str, Enum):
    NACK = "nack"
    """Return the message to its original position for redelivery (+1 delivery count)."""
    DEAD_LETTER = "dead_letter"


@dataclass
class QueueConsumerOptions:
    max_active_messages: int | None = None
    """Delivered but unsettled messages the server keeps in flight to this consumer: the stream's
    prefetch_count (1-1000). Messages over max_concurrent_handlers wait locked, and one still waiting after
    lock_ttl_seconds returns to the queue, counting as a delivery. Default max_concurrent_handlers, so
    nothing waits, or 100 when handlers are unlimited."""
    max_concurrent_handlers: int = 0
    """Handlers running at once. 0 = unlimited, which max_active_messages bounds."""
    lock_ttl_seconds: float = 30
    """Passed to the stream; the server renews each lock while its handler runs. Also how long the consumer
    has to reconnect after a break before its locks expire."""
    max_auto_lock_renewal_seconds: float = 300
    """How long the server keeps renewing a message's lock after its handler starts. A handler still running
    past it loses the lock, and is cancelled. 0 = no limit."""
    allow_competing_consumers: bool = True
    """Lets replicas share the queue, each holding its own locks."""
    strict_order: bool = False
    """Handles messages one at a time in queue order, including after a nack: forces a window of 1,
    one handler, and no competing consumers."""
    on_handler_error: QueueHandlerFailureAction = QueueHandlerFailureAction.NACK
    max_retriable_errors_per_sec: float = 10
    """Paces nacks after handler errors, so a failing handler doesn't spin. 0 = unpaced."""
    min_backoff_seconds: float = 1
    max_backoff_seconds: float = 60
    """Wait between failed attempts to connect, doubling to the max (at most 5 s while the consumer holds
    messages). A stream that was working and breaks is reopened at once."""
    drain_timeout_seconds: float = 30.0
    """How long stop() waits for running handlers before cancelling them."""


@dataclass
class QueueMessageContext(DeliveredPayload):
    queue_id: str
    lock_id: str
    priority: int
    delivery_count: int
    """1 on a first delivery, 2 on the first redelivery, and so on."""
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
        """Why the message's lock was lost, or None while it is held. Once it is set, the handler is cancelled
        too: the message may already be with another consumer, and this delivery won't be settled.
        RENEWAL_LIMIT means the handler ran past max_auto_lock_renewal_seconds, and STREAM_LOST that the
        consumer couldn't reconnect within lock_ttl_seconds."""
        return self._lost_reason()


class QueueCapableClient(Protocol):
    """The slice of DaprMQClient that QueueConsumer needs - satisfied by DaprMQClient itself."""

    def consume(
        self,
        queue_id: str,
        *,
        prefetch_count: int = 1,
        lock_ttl_seconds: float = 30,
        allow_competing_consumers: bool = False,
        renew_only_started: bool = False,
        max_auto_lock_renewal_seconds: float = 0,
        keep_locks_on_break: bool = False,
        held_locks: Sequence[HeldLock] = (),
        on_lock_lost: Callable[[str, str], None] | None = None,
        stopping: ConsumeStop | None = None,
        cancel: asyncio.Event | None = None,
    ) -> Any: ...


# How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything written
# before that was received.
_BREAK_NOTICED_WITHIN_SECONDS = 30.0
_STREAM_WORKED_AFTER_SECONDS = 10.0
_MAX_RECONNECT_JITTER_SECONDS = 0.5
# Held locks are running out, with as little as 10 seconds left when the stream breaks.
_MAX_BACKOFF_HOLDING_LOCKS_SECONDS = 5.0
_MAX_LOCK_TTL_SECONDS = 300.0  # the server's limit


@dataclass(eq=False)
class _Consumed:
    """One message, from its delivery until it is settled or its lock is lost. It outlives the stream that
    delivered it."""

    delivery: QueueDelivery
    """Settles on the latest stream, which is open only while connected."""
    connected: bool = True
    lost_reason: str | None = None
    """None while the lock is held."""

    started_at: float | None = None
    handler: asyncio.Task[None] | None = None
    """The handler's own task, which never writes to the stream: cancelling a write would cancel the stream."""

    settlement: str | None = None
    """How it was settled: the name of the delivery's method."""
    sent: bool = False
    """Whether the settlement has been written to a stream."""
    settled_at: float = 0.0


class QueueConsumer:
    """Runs a handler over a plain queue's ``consume`` stream: success acks the message, and an exception
    nacks or dead-letters it. If the stream breaks, or its server shuts down, handlers carry on: the
    consumer opens another, reclaims their locks, and settles their messages there. A handler is cancelled
    if its message's lock is lost (see :attr:`QueueMessageContext.lock_lost_reason`), or when stop() gives
    up waiting for it."""

    def __init__(
        self,
        client: QueueCapableClient,
        queue_id: str,
        options: QueueConsumerOptions,
        handler: Callable[[QueueMessageContext], Awaitable[None]],
    ) -> None:
        self.client = client
        self.queue_id = queue_id
        self.options = options
        self.handler = handler

        # Test seam for the reconnect backoff and nack pacing.
        self.delay: Callable[[float], Awaitable[None]] = asyncio.sleep

        strict = options.strict_order
        self._handler_limit = 1 if strict else options.max_concurrent_handlers
        window = options.max_active_messages
        if window is None:
            window = self._handler_limit if self._handler_limit > 0 else 100
        self._window = 1 if strict else max(window, 1)
        self._allow_competing_consumers = not strict and options.allow_competing_consumers

        self._stop_event = asyncio.Event()  # no more messages are started, and the server returns those waiting
        self._drain_expired = asyncio.Event()
        self._done = asyncio.Event()  # stopping is over: closes the stream
        self._task: asyncio.Task[None] | None = None
        self._next_nack = 0.0

        # Everything below outlives any one stream.
        self._held: dict[str, _Consumed] = {}  # delivered and not yet settled, by lock id: running, or in waiting
        self._waiting: list[_Consumed] = []  # for a handler, in order
        self._settled: list[_Consumed] = []  # oldest first, until the server must have received it
        self._handling: dict[_Consumed, asyncio.Task[None]] = {}  # including those whose lock was lost

    def start(self) -> None:
        if self._task is None:
            self._task = asyncio.ensure_future(self._run())

    async def stop(self) -> None:
        """Stops handing out messages, and has the server return those no handler has started straight away,
        without counting it as a delivery. Lets running handlers finish and settle for up to
        drain_timeout_seconds (then cancels them), reconnecting if it has to, and closes the stream."""
        self._stop_event.set()  # the stream tells the server
        self._finish_if_idle()
        if self._task is None:
            return

        done, _ = await asyncio.wait({self._task}, timeout=self.options.drain_timeout_seconds)
        if not done:
            self._drain_expired.set()
            for message in self._handling:
                if message.handler is not None:
                    message.handler.cancel()
            self._finish_if_idle()
            await asyncio.wait({self._task})
        self._task.result()

    async def __aenter__(self) -> QueueConsumer:
        self.start()
        return self

    async def __aexit__(self, *exc_info: object) -> None:
        await self.stop()

    async def _run(self) -> None:
        backoff_seconds = self.options.min_backoff_seconds

        while not self._done.is_set():
            opened_at = time.monotonic()
            worked = await self._serve_stream()
            holding = self._stream_ended()
            if self._done.is_set():
                return

            # A stream that worked is reopened at once, but for a short random delay, so that a gateway's
            # consumers don't all reconnect together when it goes away.
            wait_seconds = backoff_seconds
            if worked or time.monotonic() - opened_at >= _STREAM_WORKED_AFTER_SECONDS:
                wait_seconds = random.uniform(0, _MAX_RECONNECT_JITTER_SECONDS)
                backoff_seconds = self.options.min_backoff_seconds
            else:
                backoff_seconds = min(backoff_seconds * 2, self.options.max_backoff_seconds)
            if holding:
                wait_seconds = min(wait_seconds, _MAX_BACKOFF_HOLDING_LOCKS_SECONDS)
            await self._sleep_unless(self._done, wait_seconds)

    async def _serve_stream(self) -> bool:
        """Runs one stream until it breaks, the server ends it, or the consumer is done. Returns whether it
        worked: it delivered something, or the server ended it."""
        reclaiming = self._take_reclaimable()
        now = time.monotonic()
        worked = False
        try:
            stream = self.client.consume(
                self.queue_id,
                prefetch_count=self._window,
                lock_ttl_seconds=self.options.lock_ttl_seconds,
                allow_competing_consumers=self._allow_competing_consumers,
                # As Service Bus's processor: only messages in a handler are renewed.
                renew_only_started=True,
                max_auto_lock_renewal_seconds=self.options.max_auto_lock_renewal_seconds,
                keep_locks_on_break=True,
                held_locks=[
                    HeldLock(m.delivery, None if m.started_at is None else now - m.started_at) for m in reclaiming.values()
                ],
                on_lock_lost=self._lose,
                stopping=ConsumeStop(self._stop_event, self._still_to_settle),
                cancel=self._done,
            )
            async with contextlib.aclosing(stream):
                # The stream is always read, even with every handler busy, so a lost lock is seen at once.
                async for delivery in stream:
                    known = reclaiming.pop(delivery.lock_id, None)
                    if known is not None:
                        await self._reclaimed(known, delivery)
                        continue
                    worked = True
                    # Once stopping, it's never started: the server returns it.
                    message = _Consumed(delivery)
                    self._held[delivery.lock_id] = message
                    self._waiting.append(message)
                    self._start_waiting()
            return True
        except Exception:
            return worked

    def _take_reclaimable(self) -> dict[str, _Consumed]:
        """What the next stream reclaims, by lock id: every message still held, every settlement not sent yet,
        and the last ones sent, which the server may not have received. It never delivers past the window, so
        each delivery shows that earlier settlements arrived: at most a window of messages is in doubt."""
        in_doubt = self._window - len(self._held) - sum(not m.sent for m in self._settled)
        keep: list[_Consumed] = []
        for message in reversed(self._settled):
            if message.sent:
                if in_doubt <= 0:
                    continue
                in_doubt -= 1
            keep.append(message)
        self._settled = keep[::-1]

        started = [m for m in self._held.values() if m.started_at is not None]
        return {m.delivery.lock_id: m for m in (*self._settled, *started, *self._waiting)}

    async def _reclaimed(self, message: _Consumed, delivery: QueueDelivery) -> None:
        """A message from an earlier stream is on this one, so carry on from wherever it had got to."""
        if message.settlement is not None:
            delivery = _without_payload(delivery)
        message.delivery, message.connected, message.sent = delivery, True, False
        if message.settlement is not None:
            await self._send_settlement(message)
            self._finish_if_idle()
        elif message.lost_reason is not None:
            with contextlib.suppress(Exception):
                await delivery.nack()  # given up on while reconnecting
        elif message.started_at is not None:
            with contextlib.suppress(Exception):
                await delivery.started()  # its handler may have started after the locks to reclaim were listed
        else:
            self._start_waiting()

    def _stream_ended(self) -> bool:
        """Leaves everything held for the next stream to reclaim, and gives up on it once its locks must have
        expired. Returns whether there is anything to reclaim."""
        now = time.monotonic()
        self._settled = [
            m for m in self._settled if not (m.connected and m.sent and now - m.settled_at > _BREAK_NOTICED_WITHIN_SECONDS)
        ]
        for message in self._settled:
            message.connected = False
        # A delivery is replaced on reclaiming, so it tells a later break from this one.
        disconnected = [(m, m.delivery) for m in self._held.values() if m.connected]
        for message, _ in disconnected:
            message.connected = False

        def give_up() -> None:
            for message, delivery in disconnected:
                if message.delivery is delivery:
                    self._lose(delivery.lock_id, "STREAM_LOST")

        if disconnected:
            asyncio.get_running_loop().call_later(min(self.options.lock_ttl_seconds, _MAX_LOCK_TTL_SECONDS), give_up)
        return bool(self._held or self._settled)

    def _lose(self, lock_id: str, reason: str) -> None:
        """Drops a waiting message, or cancels a running one's handler. One already settled is past caring."""
        message = self._held.pop(lock_id, None)
        if message is None:
            return
        message.lost_reason = reason
        if message.started_at is None:
            self._waiting.remove(message)
        elif message.handler is not None:
            message.handler.cancel()

    def _still_to_settle(self) -> list[str]:
        """What the server mustn't return when this consumer stops: messages with a running handler, and ones
        whose settlement it may not have received."""
        started = [m for m in self._held.values() if m.started_at is not None]
        return [m.delivery.lock_id for m in (*started, *self._settled)]

    def _start_waiting(self) -> None:
        """Starts waiting messages, in order, while there are handlers free. One whose stream broke waits to be
        reclaimed first, as its lock may be gone."""
        while (
            self._waiting
            and self._waiting[0].connected
            and not self._stop_event.is_set()
            and (self._handler_limit <= 0 or len(self._handling) < self._handler_limit)
        ):
            message = self._waiting.pop(0)
            message.started_at = time.monotonic()
            self._handling[message] = asyncio.ensure_future(self._handle(message))

    def _finish_if_idle(self) -> None:
        """Once stopping, closes the stream when no handler is running and every settlement has been sent. Past
        the drain timeout it no longer waits for a stream to send them on."""
        if self._stop_event.is_set() and not self._handling and (self._drain_expired.is_set() or all(m.sent for m in self._settled)):
            self._done.set()

    async def _handle(self, message: _Consumed) -> None:
        try:
            await self._run_handler(message)
        finally:
            del self._handling[message]
            self._start_waiting()
            self._finish_if_idle()

    async def _run_handler(self, message: _Consumed) -> None:
        """Runs the handler and settles the message, unless its lock was lost: the message is then no longer
        this consumer's to settle, and nacking it would only pace the others."""
        delivery = message.delivery
        with contextlib.suppress(Exception):
            await delivery.started()  # if the stream breaks here, the next one says so
        if message.lost_reason is not None or self._drain_expired.is_set():
            return
        context = QueueMessageContext(
            queue_id=self.queue_id,
            lock_id=delivery.lock_id,
            text=delivery.text,
            bytes=delivery.bytes,
            priority=delivery.priority,
            delivery_count=delivery.delivery_count,
            expiry_at=delivery.expiry_at,
            expiry_ttl_seconds=delivery.expiry_ttl_seconds,
            original_expiry_ttl_seconds=delivery.original_expiry_ttl_seconds,
            application_properties=delivery.application_properties,
            object_claim_token=delivery.object_claim_token,
            payload_size=delivery.payload_size,
            payload_is_text=delivery.payload_is_text,
            content_type=delivery.content_type,
            _open_object=delivery._open_object,
            _lost_reason=lambda: message.lost_reason,
        )

        async def run() -> None:
            await self.handler(context)

        message.handler = asyncio.ensure_future(run())
        await asyncio.wait({message.handler})
        if not message.handler.cancelled() and message.handler.exception() is None:
            await self._settle(message, "ack")
        elif self._stop_event.is_set() or message.lost_reason is not None:
            pass  # left unsettled: returned when the stream closes, or already lost
        elif self.options.on_handler_error == QueueHandlerFailureAction.DEAD_LETTER:
            await self._settle(message, "dead_letter")
        elif await self._pace_nack():
            await self._settle(message, "nack")

    async def _settle(self, message: _Consumed, settlement: str) -> None:
        """Settles the message on its stream, or on the next one if that has broken. Does nothing if the lock
        was lost."""
        if message.lost_reason is not None:
            return
        del self._held[message.delivery.lock_id]
        message.delivery = _without_payload(message.delivery)
        message.settlement, message.settled_at = settlement, time.monotonic()
        self._settled.append(message)
        if len(self._settled) > 2 * self._window:
            # Halved now and then rather than trimmed each time, which would copy the list per message.
            drop = 0
            while drop < len(self._settled) - self._window and self._settled[drop].sent:
                drop += 1
            del self._settled[:drop]
        if message.connected:
            await self._send_settlement(message)  # else the next stream sends it

    async def _send_settlement(self, message: _Consumed) -> None:
        """Writes the settlement. If the stream has broken, the next one sends it."""
        delivery = message.delivery
        with contextlib.suppress(Exception):
            await getattr(delivery, message.settlement)()
            if message.delivery is delivery:
                message.sent = True

    async def _pace_nack(self) -> bool:
        """Waits for this nack's slot: at most max_retriable_errors_per_sec nacks a second. False if the drain
        timeout passes first."""
        rate = self.options.max_retriable_errors_per_sec
        if rate <= 0:
            return True
        now = time.monotonic()
        slot = max(self._next_nack, now)
        self._next_nack = slot + 1 / rate
        return slot <= now or await self._sleep_unless(self._drain_expired, slot - now)

    async def _sleep_unless(self, event: asyncio.Event, seconds: float) -> bool:
        """Waits, but no longer than until ``event`` is set, and then returns False."""
        sleeping = asyncio.ensure_future(self.delay(seconds))
        interrupted = asyncio.ensure_future(event.wait())
        await asyncio.wait({sleeping, interrupted}, return_when=asyncio.FIRST_COMPLETED)
        sleeping.cancel()
        interrupted.cancel()
        return not event.is_set()


def _without_payload(delivery: QueueDelivery) -> QueueDelivery:
    """A settled message may be kept to settle again, which doesn't need the payload."""
    return replace(delivery, text=None, bytes=None, application_properties={}, _open_object=None)
