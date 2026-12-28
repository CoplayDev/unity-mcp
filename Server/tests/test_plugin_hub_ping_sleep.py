"""The server's ping loop after the machine slept: a gap the loop itself was paused through isn't Unity's silence."""
import asyncio
from unittest.mock import AsyncMock

import pytest

import transport.plugin_hub as hub_module
from transport.plugin_hub import PluginHub

SESSION = "s1"


@pytest.fixture
def hub(monkeypatch):
    ws = AsyncMock()
    clock = [1000.0]
    steps: list[float] = []

    async def fake_sleep(_seconds):
        if not steps:  # nothing left to simulate: end the loop the way a disconnect does
            PluginHub._connections.pop(SESSION, None)
            return
        clock[0] += steps.pop(0)

    monkeypatch.setattr(hub_module.time, "monotonic", lambda: clock[0])
    monkeypatch.setattr(hub_module.asyncio, "sleep", fake_sleep)
    PluginHub._lock = asyncio.Lock()
    PluginHub._connections[SESSION] = ws
    PluginHub._last_pong[SESSION] = clock[0]
    yield ws, clock, steps
    PluginHub._lock = None
    PluginHub._connections.pop(SESSION, None)
    PluginHub._last_pong.pop(SESSION, None)


@pytest.mark.asyncio
async def test_a_sleep_longer_than_the_timeout_pings_instead_of_closing(hub):
    ws, _clock, steps = hub
    steps.extend([540.0])  # the PC slept for 9 minutes between two ticks

    await PluginHub._ping_loop(SESSION, ws)

    ws.close.assert_not_called()
    ws.send_json.assert_awaited_once()
    assert PluginHub._last_pong[SESSION] == 1000.0  # no actual response


@pytest.mark.asyncio
async def test_a_client_that_stops_answering_is_still_closed(hub):
    ws, _clock, steps = hub
    steps.extend([10.0, 10.0, 10.0])  # ticks on time, but no pong comes back

    await PluginHub._ping_loop(SESSION, ws)

    ws.close.assert_awaited_once_with(code=1001)
    assert ws.send_json.await_count == 2  # pinged at 10 s and 20 s, closed at 30 s


@pytest.mark.asyncio
async def test_after_a_sleep_a_silent_client_is_closed_one_timeout_later(hub):
    ws, _clock, steps = hub
    steps.extend([540.0, 10.0, 10.0, 10.0])  # woke, then the client never answers

    await PluginHub._ping_loop(SESSION, ws)

    ws.close.assert_awaited_once_with(code=1001)
    assert ws.send_json.await_count == 3  # the ping after waking, then at 10 s and 20 s


@pytest.mark.asyncio
async def test_repeated_delayed_ticks_do_not_keep_a_dead_connection_alive(hub):
    ws, _clock, steps = hub
    steps.extend([540.0, 25.0, 25.0])

    await PluginHub._ping_loop(SESSION, ws)

    ws.close.assert_awaited_once_with(code=1001)
    ws.send_json.assert_awaited_once()


@pytest.mark.asyncio
async def test_a_real_pong_allows_another_sleep(hub):
    ws, clock, steps = hub
    steps.extend([540.0, 540.0])

    async def reply(_message):
        clock[0] += 0.1
        PluginHub._last_pong[SESSION] = clock[0]

    ws.send_json.side_effect = reply

    await PluginHub._ping_loop(SESSION, ws)

    ws.close.assert_not_called()
    assert ws.send_json.await_count == 2
