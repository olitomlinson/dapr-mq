from __future__ import annotations

import asyncio
import time
from collections.abc import Callable

import pytest

from daprmq_client import (
    DaprMQClient,
    json_item,
    SessionLockedError,
    SessionMessageContext,
    SessionQueueConsumer,
    SessionQueueConsumerOptions,
)

from .proxy import TcpProxy, gateway_to_roll, proxied_client, wait_for
from .stack import DaprMQServer

ITEMS_PER_SESSION = 5
SLOW_HANDLER_SECONDS = 0.3


async def test_k02_multi_session_preserves_per_session_order_and_isolates_throughput(
    client: DaprMQClient, queue_id: str
) -> None:
    for seq in range(1, ITEMS_PER_SESSION + 1):
        for session_id in ("fast", "slow"):
            await client.enqueue(
                queue_id, [json_item({"sessionId": session_id, "seq": seq}, priority=1, session_id=session_id)]
            )

    observed: dict[str, list[int]] = {"fast": [], "slow": []}
    done = {"fast": asyncio.Event(), "slow": asyncio.Event()}
    started = time.monotonic()
    fast_completed_at: list[float] = []

    async def handler(ctx: SessionMessageContext) -> None:
        if ctx.session_id == "slow":
            await asyncio.sleep(SLOW_HANDLER_SECONDS)

        observed[ctx.session_id].append(ctx.decode_json()["seq"])
        if len(observed[ctx.session_id]) == ITEMS_PER_SESSION:
            if ctx.session_id == "fast":
                fast_completed_at.append(time.monotonic() - started)
            done[ctx.session_id].set()

    options = SessionQueueConsumerOptions(
        max_concurrent_sessions=2,
        lease_seconds=30,
        prefetch_count=10,
        min_backoff_seconds=1,
        max_backoff_seconds=2,
    )

    async with SessionQueueConsumer(client, queue_id, options, handler):
        await asyncio.wait_for(asyncio.gather(done["fast"].wait(), done["slow"].wait()), timeout=30)

    expected = list(range(1, ITEMS_PER_SESSION + 1))
    assert observed["fast"] == expected
    assert observed["slow"] == expected

    # "slow" needs >= ITEMS_PER_SESSION * 0.3s (sequential within its own stream); "fast" must
    # finish well inside that, proving the sessions run on independent streams/slots.
    slow_floor = ITEMS_PER_SESSION * SLOW_HANDLER_SECONDS
    assert fast_completed_at, "fast session never completed"
    assert fast_completed_at[0] < slow_floor, (
        f"fast session took {fast_completed_at[0]:.2f}s, expected well under slow's {slow_floor:.2f}s floor"
    )


async def test_k09_stop_drains_in_flight_handlers_and_releases_sessions(client: DaprMQClient, queue_id: str) -> None:
    session_id = "drain-on-stop"
    await client.enqueue(queue_id, [json_item({"seq": 1}, priority=1, session_id=session_id)])
    entered = asyncio.Event()
    completed: list[bool] = []

    async def handler(_ctx: SessionMessageContext) -> None:
        entered.set()
        await asyncio.sleep(2)  # stop() lands while this runs; it must not be cancelled
        completed.append(True)

    consumer = SessionQueueConsumer(client, queue_id, SessionQueueConsumerOptions(max_concurrent_sessions=1), handler)
    consumer.start()
    await asyncio.wait_for(entered.wait(), timeout=30)

    started = time.monotonic()
    await consumer.stop()

    assert completed, "stop() returned before the in-flight handler finished"
    assert time.monotonic() - started < 30, "stop() ran past drain_timeout_seconds"
    # The session is released by the time stop() returns, and the handler's ack was applied first.
    lease = await client.accept_session(queue_id, session_id=session_id, lease_seconds=60)
    assert lease is not None
    assert await client.dequeue_locked(f"{queue_id}-session-{session_id}", lease_id=lease.lease_id) is None


async def enqueue_session(client: DaprMQClient, queue_id: str, session_id: str, *seqs: int) -> None:
    await client.enqueue(queue_id, [json_item({"seq": s}, session_id=session_id) for s in seqs])


def one_session() -> SessionQueueConsumerOptions:
    return SessionQueueConsumerOptions(max_concurrent_sessions=1, prefetch_count=5, session_idle_timeout_seconds=30)


async def next_on_session(client: DaprMQClient, queue_id: str, session_id: str) -> int | None:
    """Claims the session, which must be free, and returns the seq of its first item."""
    lease = await client.accept_session(queue_id, session_id=session_id)
    assert lease is not None
    left = await client.dequeue_locked(f"{queue_id}-session-{session_id}", lease_id=lease.lease_id)
    return None if left is None else left.items[0].decode_json()["seq"]


async def test_k12_broken_connections_resume_the_session_and_every_message_is_handled_once_in_order(
    daprmq_server: DaprMQServer, client: DaprMQClient, queue_id: str
) -> None:
    await enqueue_session(client, queue_id, "broken", *range(1, 41))
    handled: list[int] = []

    async def handler(ctx: SessionMessageContext) -> None:
        await asyncio.sleep(0.05)
        handled.append(ctx.decode_json()["seq"])

    async with proxied_client(daprmq_server, daprmq_server.grpc_address) as (proxy, proxied):
        async with SessionQueueConsumer(proxied, queue_id, one_session(), handler):
            for so_far in (5, 20):
                await wait_for(lambda: len(handled) >= so_far, "some messages to be handled before the break")
                proxy.break_connections()
            await wait_for(lambda: len(handled) >= 40, "every message to be handled after reconnecting")

    assert handled == list(range(1, 41))
    assert await next_on_session(client, queue_id, "broken") is None


@pytest.mark.parametrize(
    "lose",
    [
        pytest.param(TcpProxy.break_connections, id="broken"),
        pytest.param(TcpProxy.go_silent, id="silent"),  # nothing is told: only the client's keepalive pings notice
    ],
)
async def test_k13_connection_lost_under_a_handler_it_carries_on_and_the_session_stays_its_own(
    daprmq_server: DaprMQServer, client: DaprMQClient, queue_id: str, lose: Callable[[TcpProxy], None]
) -> None:
    await enqueue_session(client, queue_id, "held", 1, 2)
    started, finish = asyncio.Event(), asyncio.Event()
    handled: list[int] = []

    async def handler(ctx: SessionMessageContext) -> None:
        started.set()
        await finish.wait()
        handled.append(ctx.decode_json()["seq"])

    async with proxied_client(daprmq_server, daprmq_server.grpc_address) as (proxy, proxied):
        async with SessionQueueConsumer(proxied, queue_id, one_session(), handler):
            await asyncio.wait_for(started.wait(), timeout=30)
            lose(proxy)
            await wait_for(lambda: proxy.accepted == 2, "the consumer to reconnect under the running handler", timeout=40)

            with pytest.raises(SessionLockedError):
                await client.accept_session(queue_id, session_id="held")
            finish.set()
            await wait_for(lambda: len(handled) == 2, "the next message over the new stream")

    assert handled == [1, 2]
    assert await next_on_session(client, queue_id, "held") is None


@pytest.mark.parametrize("stopping", [False, True], ids=["consumer carries on", "consumer stopping too"])
async def test_k14_gateway_rollout_the_session_moves_to_the_other_gateway_under_its_running_handler(
    daprmq_server: DaprMQServer, client: DaprMQClient, queue_id: str, stopping: bool
) -> None:
    await enqueue_session(client, queue_id, "s1", *range(1, 21))
    started, finish = asyncio.Event(), asyncio.Event()
    handled: list[int] = []
    reasons: set[str | None] = set()

    async def handler(ctx: SessionMessageContext) -> None:
        started.set()
        await finish.wait()
        reasons.add(ctx.lock_lost_reason)
        handled.append(ctx.decode_json()["seq"])

    async with gateway_to_roll(daprmq_server) as (proxied, roll):
        consumer = SessionQueueConsumer(proxied, queue_id, one_session(), handler)
        consumer.start()
        await asyncio.wait_for(started.wait(), timeout=30)
        stopped = asyncio.ensure_future(consumer.stop()) if stopping else None
        exit_seconds = await roll()
        assert stopped is None or not stopped.done()
        finish.set()
        expected = 1 if stopping else 20
        await wait_for(lambda: len(handled) == expected, "the session to be handled through the other gateway")
        await (stopped or consumer.stop())

    assert reasons == {None}
    assert handled == list(range(1, expected + 1))
    assert await next_on_session(client, queue_id, "s1") == (2 if stopping else None)  # the rest, still in order
    assert exit_seconds < 10  # it didn't wait out its 30 s shutdown timeout
