from __future__ import annotations

import asyncio
import builtins
import json
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from datetime import datetime
from typing import Any

from .payload import DeliveredPayload, OpenObject, PayloadStream


@dataclass
class EnqueueItem:
    """One item to enqueue: ``text`` or ``bytes``, exactly one, with a ``content_type``
    (application/json when None). Each comes back in the form it was sent. :func:`json_item`
    builds a JSON item."""

    text: str | None = None
    """The payload as text, sent as is."""
    bytes: builtins.bytes | None = None
    """The payload as raw bytes (base64 on the HTTP wire)."""
    content_type: str | None = None
    """A media type, at most 255 characters; None means application/json."""
    priority: int = 1
    idempotency_key: str | None = None
    # Routes the item to that session of the queue. Every item in one enqueue call must have the
    # same session_id (or none); the server rejects a call that mixes them.
    session_id: str | None = None
    expiry_ttl_seconds: int | None = None
    """The message's time to live. None uses the server's default (one year unless configured); the
    server rejects values below its minimum (10 minutes by default) or over 10 years. An item still
    queued past its expiry is never delivered."""
    deliver_at: datetime | None = None
    """Deliver no sooner than this time (timezone-aware). If any item in a call has a future deliver_at,
    the whole call is scheduled and its other items are delivered about a second later. The item's
    expiry then counts from deliver_at."""
    application_properties: dict[str, str] | None = None
    """String key/value pairs stored and delivered with the item. Keys are case-insensitive HTTP header
    names; the server rejects more than 64, or more than 64 KiB in all."""


def json_item(value: Any, **fields: Any) -> EnqueueItem:
    """An item whose payload is ``value`` serialized as JSON, as application/json; ``fields`` are
    the item's other fields (priority, session_id, ...)."""
    return EnqueueItem(text=json.dumps(value, separators=(",", ":"), ensure_ascii=False), **fields)


@dataclass
class EnqueueResult:
    success: bool
    message: str
    items_enqueued: int
    items_deduplicated: int
    items_scheduled: int = 0
    schedule_ids: list[str] | None = None
    """One per item when the call was scheduled (None otherwise); pass one to cancel_scheduled."""


@dataclass
class DequeueLockedItem(DeliveredPayload):
    priority: int
    lock_id: str
    lock_expires_at: float
    delivery_count: int = 1
    """How many times the item has been delivered, counting this delivery (1 on the first)."""
    expiry_at: float | None = None
    """When the message expires, in Unix seconds; None if it never does."""
    expiry_ttl_seconds: int | None = None
    """The time to live expiry_at was computed from."""
    original_expiry_ttl_seconds: int | None = None
    """On an item from a dead-letter queue, the producer's original time to live; None otherwise."""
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


@dataclass
class DequeueLockedResult:
    items: list[DequeueLockedItem]
    locked: bool
    message: str | None = None


class AcknowledgeOutcome:
    """Per-lock outcomes of a batch acknowledge."""

    ACKNOWLEDGED = "ACKNOWLEDGED"
    """Settled by this call."""
    LOCK_NOT_FOUND = "LOCK_NOT_FOUND"
    """No such lock: never existed, or already settled. After the client retried a batch whose
    outcome was unknown, this can mean the earlier attempt acknowledged it."""
    LOCK_EXPIRED = "LOCK_EXPIRED"
    """Plain queue only: the lock's TTL passed, so the item is returning to the queue."""
    INVALID_LOCK_ID = "INVALID_LOCK_ID"
    """Empty lock id."""


@dataclass
class LockAcknowledgeResult:
    lock_id: str
    outcome: str
    """One of the ``AcknowledgeOutcome`` values."""


@dataclass
class AcknowledgeBatchResult:
    items_acknowledged: int
    results: list[LockAcknowledgeResult]
    """One entry per requested lock, in request order."""


@dataclass
class NackResult:
    dead_lettered: bool
    """True if the nack exceeded the server's max delivery count, so the item was dead-lettered."""
    delivery_count: int
    dlq_id: str | None = None


@dataclass
class SessionLease:
    session_id: str
    lease_id: str
    lease_expires_at: float


@dataclass
class SessionDelivery(DeliveredPayload):
    """One delivered, locked item from consume_session.

    There is no lease_id here - the ConsumeSession wire protocol never exposes one to the client
    (the server tracks the lease internally and applies it when it calls Acknowledge/DeadLetter/Nack
    on the caller's behalf), so ack()/dead_letter()/nack() are the only way to resolve this item.
    """

    session_id: str
    lock_id: str
    priority: int
    lock_expires_at: float
    ack: Callable[[], Awaitable[None]]
    dead_letter: Callable[[], Awaitable[None]]
    nack: Callable[[], Awaitable[None]]
    """Returns the item to the front of the session for redelivery."""
    expiry_at: float | None = None
    """When the message expires, in Unix seconds; None if it never does."""
    expiry_ttl_seconds: int | None = None
    """The time to live expiry_at was computed from."""
    original_expiry_ttl_seconds: int | None = None
    """On an item from a dead-letter queue, the producer's original time to live; None otherwise."""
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


@dataclass
class QueueDelivery(DeliveredPayload):
    """One delivered, locked item from :meth:`DaprMQClient.consume`. The server renews its lock
    until it is settled. A rejected settlement arrives later through ``on_settle_failed``; the
    awaitables here only cover sending the frame."""

    lock_id: str
    priority: int
    lock_expires_at: float
    delivery_count: int
    """1 on a first delivery, 2 on the first redelivery after a nack or a lapsed lock, and so on."""
    started: Callable[[], Awaitable[None]]
    """Reports that a handler has started the item, so the server renews its lock: needed only with
    ``renew_only_started``."""
    ack: Callable[[], Awaitable[None]]
    nack: Callable[[], Awaitable[None]]
    """Returns the item to its original position for redelivery (+1 delivery count)."""
    dead_letter: Callable[[], Awaitable[None]]
    expiry_at: float | None = None
    """When the message expires, in Unix seconds; None if it never does."""
    expiry_ttl_seconds: int | None = None
    """The time to live expiry_at was computed from."""
    original_expiry_ttl_seconds: int | None = None
    """On an item from a dead-letter queue, the producer's original time to live; None otherwise."""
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


@dataclass(frozen=True)
class HeldLock:
    """A lock kept from a stream that broke, for the next stream to reclaim."""

    delivery: QueueDelivery
    started_seconds_ago: float | None = None
    """How long ago its handler started; None if none has."""


@dataclass(frozen=True)
class SessionResume:
    """A session to carry on with, claimed by a stream that broke or whose server shut down."""

    token: str
    """From that stream's ``on_assigned``. It stays the same however often the session is resumed."""
    held: list[SessionDelivery]
    """Deliveries still held, or settled without knowing that the settlement arrived (at most 1000). The server
    returns the session's other items to their positions, without counting a delivery."""


@dataclass(frozen=True)
class ConsumeStop:
    """Winds a stream down before it is closed. When ``event`` is set, the server delivers nothing more,
    and at once returns every unsettled item except ``still_to_settle()`` (lock ids), without counting it
    as a delivery. The stream stays open to settle those."""

    event: asyncio.Event
    still_to_settle: Callable[[], list[str]]


@dataclass(frozen=True)
class RetryOptions:
    """How calls ride out a DaprMQ that can't serve them yet (sdks/testing/RETRIES_AND_READINESS.md)."""

    #: Seconds one call may keep retrying a DaprMQ that can't serve it (also sent to the server as
    #: its retry window). Never cuts a call that was delivered short. 0 turns client retries off.
    timeout: float = 30.0
    #: Give each enqueued item without an idempotency key a fresh one, so an enqueue whose outcome
    #: is unknown is retried safely. Costs the server one extra state write per item.
    auto_idempotency_keys: bool = False
    #: Tuning (normally left alone): no attempt starts with less than this many seconds left, since
    #: the server takes ~5 s to report it can't serve; and the backoff bounds.
    min_attempt_window: float = 6.0
    initial_backoff: float = 0.1
    max_backoff: float = 2.0
