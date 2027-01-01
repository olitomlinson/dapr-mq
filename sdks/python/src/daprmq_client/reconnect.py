"""What QueueConsumer and SessionQueueConsumer share for moving to another stream."""

from __future__ import annotations

import asyncio
from collections.abc import Awaitable, Callable

# How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything written
# before that was received.
BREAK_NOTICED_WITHIN_SECONDS = 30.0
STREAM_WORKED_AFTER_SECONDS = 10.0
MAX_RECONNECT_JITTER_SECONDS = 0.5
# Held locks, or a session's lease, are running out, with as little as 10 seconds left when the stream breaks.
MAX_BACKOFF_HOLDING_LOCKS_SECONDS = 5.0
MAX_LOCK_TTL_SECONDS = 300.0  # the server's limit, for a session's lease too


async def sleep_unless(delay: Callable[[float], Awaitable[None]], event: asyncio.Event, seconds: float) -> bool:
    """Waits, but no longer than until ``event`` is set, and then returns False."""
    sleeping = asyncio.ensure_future(delay(seconds))
    interrupted = asyncio.ensure_future(event.wait())
    await asyncio.wait({sleeping, interrupted}, return_when=asyncio.FIRST_COMPLETED)
    sleeping.cancel()
    interrupted.cancel()
    return not event.is_set()
