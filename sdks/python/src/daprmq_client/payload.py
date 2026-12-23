"""Large payloads: streamed payloads and claim tokens (proposals/done/large-payload-offload.md)."""

from __future__ import annotations

import json
from collections.abc import AsyncIterator, Awaitable, Callable
from dataclasses import dataclass
from types import TracebackType
from typing import Any

import httpx


class PayloadStream:
    """A payload read as it arrives, from :meth:`DaprMQClient.dequeue_stream`,
    :meth:`DaprMQClient.open_object` or a delivery's ``open_payload()``. Read it once, with
    :meth:`read` or :meth:`aiter_bytes`, and close it (``async with`` does both)."""

    def __init__(self, response: httpx.Response | None, content_type: str | None, length: int | None, data: bytes | None = None) -> None:
        self._response = response
        self._data = data
        self.content_type = content_type
        """The payload's media type, as given at enqueue."""
        self.length = length
        """The payload's size in bytes; None if the server didn't say."""

    async def aiter_bytes(self, chunk_size: int | None = None) -> AsyncIterator[bytes]:
        """The payload in chunks, as they arrive."""
        if self._response is None:
            if self._data:
                yield self._data
            return
        async for chunk in self._response.aiter_bytes(chunk_size):
            yield chunk

    async def read(self) -> bytes:
        """The whole payload, held in memory."""
        if self._response is None:
            return self._data or b""
        return await self._response.aread()

    async def aclose(self) -> None:
        """Closes the HTTP response. On a streamed item, this does not release its lock."""
        if self._response is not None:
            await self._response.aclose()

    async def __aenter__(self) -> PayloadStream:
        return self

    async def __aexit__(self, exc_type: type[BaseException] | None, exc: BaseException | None, tb: TracebackType | None) -> None:
        await self.aclose()


class StreamedItem(PayloadStream):
    """One locked item from :meth:`DaprMQClient.dequeue_stream`, its payload unread. The lock started
    when the call returned: read the payload, then settle by ``lock_id``."""

    def __init__(
        self,
        response: httpx.Response,
        *,
        content_type: str | None,
        length: int | None,
        lock_id: str,
        priority: int,
        lock_expires_at: float,
        delivery_count: int,
        expiry_at: float | None,
        application_properties: dict[str, str] | None = None,
    ) -> None:
        super().__init__(response, content_type, length)
        self.lock_id = lock_id
        self.priority = priority
        self.lock_expires_at = lock_expires_at
        """In Unix seconds."""
        self.delivery_count = delivery_count
        """1 on a first delivery, 2 on the first redelivery, and so on."""
        self.expiry_at = expiry_at
        """When the message expires, in Unix seconds; None if it never does."""
        self.application_properties = application_properties or {}
        """The producer's application properties: string key/value pairs delivered with the item."""


@dataclass
class DequeueStreamResult:
    """A locked queue (``locked``) has no ``item``; an empty one returns None instead of a result."""

    item: StreamedItem | None
    locked: bool = False
    message: str | None = None


OpenObject = Callable[[str], Awaitable[PayloadStream]]


def json_payload(item: Any) -> PayloadStream:
    """An inline item's JSON, as a payload stream."""
    data = json.dumps(item, separators=(",", ":"), ensure_ascii=False).encode()
    return PayloadStream(None, "application/json", len(data), data)


async def open_payload(item: Any, object_claim_token: str | None, open_object: OpenObject | None) -> PayloadStream:
    """The payload behind a claim token, or else the inline item's JSON."""
    if object_claim_token is None:
        return json_payload(item)
    if open_object is None:
        raise RuntimeError("No client to open the object claim token with.")
    return await open_object(object_claim_token)
