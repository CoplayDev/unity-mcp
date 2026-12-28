import asyncio
from unittest.mock import AsyncMock

import pytest
import pytest_asyncio

from services.state.external_changes_scanner import ExternalChangesState
from services.tools import refresh_unity as mod

from .test_helpers import DummyContext


# Unity replies at compile start so the message can arrive before the domain reload.
COMPILE_START = {
    "success": True,
    "message": "Refresh requested.",
    "data": {
        "refresh_triggered": True,
        "compile_requested": True,
        "compile_started": True,
        "resulting_state": "compiling",
        "hint": "Poll editor state until ready.",
    },
}
DISCONNECT = {"success": False, "error": "Connection closed during domain reload", "hint": "retry"}
READY = {"data": {"advice": {"ready_for_tools": True}}}
COMPILING = {"data": {"advice": {"ready_for_tools": False, "blocking_reasons": ["compiling"]}}}


@pytest_asyncio.fixture
async def target():
    ctx = DummyContext()
    await ctx.set_state("unity_instance", "Game@aaaa")
    return ctx


@pytest.fixture
def transport(monkeypatch):
    monkeypatch.setattr(mod, "_in_pytest", lambda: False)
    send = AsyncMock(return_value=COMPILE_START)
    get_state = AsyncMock(return_value=READY)
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", send)
    monkeypatch.setattr(mod.editor_state, "get_editor_state", get_state)
    return send, get_state


@pytest.mark.asyncio
@pytest.mark.parametrize("reply", [COMPILE_START, DISCONNECT])
async def test_refresh_reports_ready_only_after_waiting(transport, reply, target):
    send, get_state = transport
    send.return_value = reply
    get_state.side_effect = [COMPILING, COMPILING, READY]

    result = await mod.refresh_unity(target, compile="request")

    send.assert_awaited_once()
    assert get_state.await_count == 3
    assert result.success
    assert "editor is ready" in result.message
    data = result.data
    assert data["ready_confirmed"] is True
    assert data["waited_seconds"] > 0
    assert data["resulting_state"] == "idle"
    assert "No need to poll" in data["hint"]
    if reply is DISCONNECT:
        assert data["recovered_from_disconnect"] is True
        assert "unity_state_at_reply" not in data
    else:
        assert data["unity_state_at_reply"] == "compiling"
        assert data["compile_started"] is True and data["refresh_triggered"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("reply", [COMPILE_START, DISCONNECT])
async def test_no_wait_does_not_claim_ready(transport, reply):
    send, get_state = transport
    send.return_value = reply

    result = await mod.refresh_unity(DummyContext(), compile="request", wait_for_ready=False)

    get_state.assert_not_awaited()
    assert result.success
    assert "ready" not in result.message.lower()
    assert "poll" in result.data["hint"].lower()
    if reply is DISCONNECT:
        assert result.data["recovered_from_disconnect"] is True
        assert result.data["ready_confirmed"] is False
    else:
        assert result.data == COMPILE_START["data"]
        assert result.data["resulting_state"] == "compiling"


@pytest.mark.asyncio
async def test_refresh_does_not_claim_deferred_compilation_finished(transport, target):
    send, _ = transport
    send.return_value = {"success": True, "data": {
        "compile_requested": True, "compile_started": False, "resulting_state": "idle",
    }}

    result = await mod.refresh_unity(target, compile="request")

    assert result.data["ready_confirmed"] is True
    assert result.data["compile_started"] is False
    assert "did not start" in result.data["hint"]


@pytest.mark.asyncio
async def test_stale_snapshot_does_not_confirm_readiness_or_force_a_timeout(transport, target):
    _, get_state = transport
    get_state.return_value = {"data": {"advice": {
        "ready_for_tools": False, "blocking_reasons": ["stale_status"],
    }}}

    result = await mod.refresh_unity(target, compile="request")

    get_state.assert_awaited_once()
    assert result.success
    assert result.data["ready_confirmed"] is False
    assert result.data["resulting_state"] == "unknown"
    assert "editor is ready" not in result.message


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", [
    *[{"error": "Unity unavailable", "hint": "retry", "data": {"reason": reason, "retry_after_ms": 250}}
      for reason in ("no_unity_session", "stale_connection", "reloading")],
    {"error": "Could not connect to Unity"},
    {"error": "WebSocket send failed", "hint": "retry"},
    {"error": "TimeoutError", "hint": "retry"},
])
async def test_failed_dispatch_preserves_error_and_dirty_state(transport, monkeypatch, target, failure):
    send, get_state = transport
    send.return_value = {"success": False, **failure}
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)

    result = await mod.refresh_unity(target, compile="request")

    send.assert_awaited_once()
    get_state.assert_not_awaited()
    assert not result.success and result.error == failure["error"]
    assert result.hint == failure.get("hint")
    assert result.data == failure.get("data")
    assert state.dirty


@pytest.mark.asyncio
async def test_refresh_without_a_bound_target_cannot_confirm_a_new_default(transport, monkeypatch):
    # A accepted the request, but the only connected editor is now B.
    _, get_state = transport
    monkeypatch.setattr(mod.editor_state, "infer_single_instance_id", AsyncMock(return_value="Other@bbbb"))
    other = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Other@bbbb", other)

    result = await mod.refresh_unity(DummyContext(), compile="request")

    assert result.success and not result.data["ready_confirmed"]
    get_state.assert_not_awaited()
    assert other.dirty


@pytest.mark.asyncio
@pytest.mark.parametrize("reason", ["response_timeout", "session_disconnected"])
async def test_lost_http_reply_checks_readiness_without_claiming_execution(target, monkeypatch, reason):
    from transport.plugin_hub import PluginDisconnectedError, PluginHub

    # Keep the transport wrapper and the real pending-command future in the test.
    monkeypatch.setattr(mod, "_in_pytest", lambda: False)
    monkeypatch.setattr(mod.unity_transport, "_is_http_transport", lambda: True)
    monkeypatch.setattr(mod.unity_transport, "_resolve_user_id_from_request", AsyncMock(return_value="test"))
    monkeypatch.setattr(PluginHub, "_resolve_session_id", AsyncMock(return_value="session"))
    monkeypatch.setattr(PluginHub, "_ensure_live_connection", AsyncMock(return_value=True))
    socket = AsyncMock()
    if reason == "session_disconnected":
        def drop_session(message):
            future = PluginHub._pending[message["id"]]["future"]
            future.set_exception(PluginDisconnectedError("Unity plugin session A superseded by B"))
        socket.send_json.side_effect = drop_session
    monkeypatch.setattr(PluginHub, "_get_connection", AsyncMock(return_value=socket))
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_pending", {})
    monkeypatch.setattr(PluginHub, "COMMAND_TIMEOUT", 0.01)
    get_state = AsyncMock(return_value=READY)
    monkeypatch.setattr(mod.editor_state, "get_editor_state", get_state)
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)

    result = await mod.refresh_unity(target)

    socket.send_json.assert_awaited_once()
    get_state.assert_awaited_once()
    assert result.success and result.data["ready_confirmed"]
    assert state.dirty and result.data["reason"] == reason
    assert "did not confirm" in result.message
    assert not PluginHub._pending


@pytest.mark.asyncio
async def test_superseded_no_wait_compile_keeps_pending_changes(transport, target, monkeypatch):
    send, get_state = transport
    send.return_value = {"success": False, "error": "Unity plugin session A superseded by B", "hint": "retry"}
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)

    result = await mod.refresh_unity(target, compile="request", wait_for_ready=False)

    get_state.assert_not_awaited()
    assert not result.success and result.hint == "retry"
    assert state.dirty
