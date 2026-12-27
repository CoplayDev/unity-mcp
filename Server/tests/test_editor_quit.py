"""Only an explicit quit of each editor's latest session may stop a managed server."""

import asyncio
from unittest.mock import AsyncMock, Mock, patch

import pytest

from core.config import config
from transport.models import RegisterMessage
from transport.plugin_hub import PluginHub
from transport.plugin_registry import PluginRegistry


pytestmark = pytest.mark.asyncio


@pytest.fixture
def registry(monkeypatch: pytest.MonkeyPatch) -> PluginRegistry:
    monkeypatch.setattr(config, "http_remote_hosted", False)
    registry = PluginRegistry(managed=True)
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_connections", {})
    monkeypatch.setattr(PluginHub, "_ping_tasks", {})
    monkeypatch.setattr(PluginHub, "_last_pong", {})
    return registry


async def test_reload_and_stale_quit_cannot_stop_another_editor(registry: PluginRegistry) -> None:
    stop = Mock()
    await registry.register("a1", "A", "a", "6000")
    await registry.register("b1", "B", "b", "6000")
    with patch.object(asyncio.get_running_loop(), "call_later") as later:
        await registry.unregister("b1")  # Domain reload, not editor quit.
        await registry.unregister("a1")
        assert registry.request_quit("a", "a1", stop)
        assert not registry.request_quit("a", "a1", stop)
        assert not registry.request_quit("b", "a1", stop)
        later.assert_not_called()

        await registry.register("b2", "B", "b", "6000")
        await registry.unregister("b2")
        assert not registry.request_quit("b", "b1", stop)
        later.assert_not_called()
        assert registry.request_quit("b", "b2", stop)
        later.assert_called_once()
        later.call_args.args[1]()
    stop.assert_called_once_with()


async def test_quit_before_disconnect_waits_for_all_sockets(registry: PluginRegistry) -> None:
    stopped = asyncio.Event()
    await registry.register("a1", "A", "a", "6000")
    await registry.register("b1", "B", "b", "6000")
    with patch.object(asyncio.get_running_loop(), "call_later") as later:
        assert registry.request_quit("a", "a1", stopped.set)
        assert registry.request_quit("b", "b1", stopped.set)
        await registry.unregister("a1")
        later.assert_not_called()
    await registry.unregister("b1")
    await asyncio.wait_for(stopped.wait(), timeout=2)

    ws = AsyncMock()
    hub = PluginHub({"type": "websocket"}, receive=AsyncMock(), send=AsyncMock())
    await hub.on_connect(ws)
    ws.accept.assert_not_awaited()
    ws.close.assert_awaited_once_with(code=1013)
    ws.reset_mock()
    await hub._handle_register(ws, RegisterMessage(project_hash="c"))
    ws.close.assert_awaited_once_with(code=1013)
    ws.send_json.assert_not_awaited()


@pytest.mark.parametrize("ack_fails", [False, True])
async def test_registration_reserves_server_before_ack(registry: PluginRegistry, ack_fails: bool) -> None:
    stop = Mock()
    await registry.register("a1", "A", "a", "6000")
    await registry.unregister("a1")
    with patch.object(asyncio.get_running_loop(), "call_later") as later:
        assert registry.request_quit("a", "a1", stop)
        deadline = later.call_args.args[1]

    async def ack(_message: dict) -> None:
        # The old deadline falls inside send_json, while the registry is still empty.
        assert not await registry.list_sessions()
        deadline()
        stop.assert_not_called()
        if ack_fails:
            raise ConnectionError

    hub = PluginHub({"type": "websocket"}, receive=AsyncMock(), send=AsyncMock())
    ws = AsyncMock()
    ws.state = Mock(user_id=None)
    ws.send_json.side_effect = ack
    message = RegisterMessage(project_hash="b")
    if ack_fails:
        with patch.object(asyncio.get_running_loop(), "call_later") as retry:
            with pytest.raises(ConnectionError):
                await hub._handle_register(ws, message)
            assert not await registry.list_sessions()
            retry.assert_called_once()
            retry.call_args.args[1]()
            stop.assert_called_once_with()
        return
    await hub._handle_register(ws, message)
    sid = await registry.get_session_id_by_hash("b")
    await hub.on_disconnect(ws, 1000)
    with patch.object(asyncio.get_running_loop(), "call_later") as later:
        assert registry.request_quit("b", sid, stop)
        later.assert_called_once()
        registry.cancel_quit()
        later.return_value.cancel.assert_called_once()
        later.call_args.args[1]()
    stop.assert_not_called()


async def test_quit_arriving_during_registration_cannot_arm_a_timer(registry: PluginRegistry) -> None:
    stop = Mock()
    await registry.register("a1", "A", "a", "6000")
    await registry.unregister("a1")
    with patch.object(asyncio.get_running_loop(), "call_later") as later:
        with registry.registering():
            assert registry.request_quit("a", "a1", stop)
            later.assert_not_called()
            await registry.register("b1", "B", "b", "6000")
        await registry.register("b2", "B", "b", "6000")
        await registry.unregister("b1")
        await registry.unregister("b2")
        assert not registry.request_quit("b", "b1", stop)
        later.assert_not_called()
        assert registry.request_quit("b", "b2", stop)
        registry.stopping = True  # Manual stop won the race.
        later.call_args.args[1]()
    stop.assert_not_called()


async def test_unmanaged_server_ignores_editor_quit() -> None:
    registry = PluginRegistry()
    await registry.register("a1", "A", "a", "6000")
    await registry.unregister("a1")
    assert not registry.request_quit("a", "a1", Mock())
