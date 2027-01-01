"""Breaking a consumer's connection, or rolling its gateway, under a test."""

from __future__ import annotations

import asyncio
import contextlib
import time
from collections.abc import AsyncIterator, Awaitable, Callable

from daprmq_client import DaprMQClient

from .stack import DaprMQServer


async def wait_for(condition, because: str, timeout: float = 30) -> None:
    deadline = time.monotonic() + timeout
    while not condition():
        assert time.monotonic() < deadline, f"timed out waiting for {because}"
        await asyncio.sleep(0.05)


class TcpProxy:
    """Forwards a local port to the server so a test can break or silently cut every open connection without
    restarting a container, which would re-map its host ports."""

    def __init__(self, target: str) -> None:
        self.target = target  # where new connections go
        self.accepted = 0
        self._silent_to = 0  # connections up to this one have gone silent
        self._writers: list[asyncio.StreamWriter] = []
        self._server: asyncio.Server | None = None

    async def start(self) -> str:
        self._server = await asyncio.start_server(self._accept, "127.0.0.1", 0)
        return f"127.0.0.1:{self._server.sockets[0].getsockname()[1]}"

    async def _accept(self, in_reader: asyncio.StreamReader, in_writer: asyncio.StreamWriter) -> None:
        host, port = self.target.rsplit(":", 1)
        out_reader, out_writer = await asyncio.open_connection(host, int(port))
        self._writers += [in_writer, out_writer]
        self.accepted += 1
        n = self.accepted
        await asyncio.gather(self._pipe(n, in_reader, out_writer), self._pipe(n, out_reader, in_writer))

    async def _pipe(self, n: int, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            while data := await reader.read(65536):
                if n > self._silent_to:
                    writer.write(data)
                    await writer.drain()
        except Exception:
            pass
        finally:
            writer.close()

    def break_connections(self) -> None:
        """Drops every connection open now; new ones are still accepted."""
        for writer in self._writers:
            writer.transport.abort()
        self._writers.clear()

    def go_silent(self) -> None:
        """Discards everything sent either way on the connections open now and closes nothing, as when a node
        or its network disappears: neither end is told. New connections work."""
        self._silent_to = self.accepted

    async def close(self) -> None:
        self.break_connections()
        if self._server is not None:
            self._server.close()


@contextlib.asynccontextmanager
async def proxied_client(daprmq_server: DaprMQServer, target: str) -> AsyncIterator[tuple[TcpProxy, DaprMQClient]]:
    proxy = TcpProxy(target)
    try:
        async with DaprMQClient(http_base_url=daprmq_server.http_url, grpc_address=await proxy.start()) as client:
            yield proxy, client
    finally:
        await proxy.close()


@contextlib.asynccontextmanager
async def gateway_to_roll(daprmq_server: DaprMQServer) -> AsyncIterator[tuple[DaprMQClient, Callable[[], Awaitable[float]]]]:
    """A client whose connections go to a gateway of its own, and a function that terminates that gateway as a
    Kubernetes rollout does, with new connections going to the stack's own API server, and returns how long it
    took to exit."""
    gateway = await asyncio.to_thread(daprmq_server.start_gateway)
    async with proxied_client(daprmq_server, gateway.grpc_address) as (proxy, client):

        async def roll() -> float:
            proxy.target = daprmq_server.grpc_address
            began = time.monotonic()
            await asyncio.to_thread(gateway.terminate)
            return time.monotonic() - began

        yield client, roll
