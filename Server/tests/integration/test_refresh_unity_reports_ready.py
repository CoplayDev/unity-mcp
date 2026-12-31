import asyncio
from unittest.mock import AsyncMock, Mock

import pytest
import pytest_asyncio

from services.state.external_changes_scanner import ExternalChangesState
from services.tools import refresh_unity as mod
from services.tools.preflight import preflight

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
    {"error": "Connection aborted"},
    {"error": "refresh_timeout_waiting_for_ready"},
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


@pytest.fixture
def dirty_edit(transport, monkeypatch):
    monkeypatch.setattr("services.tools.preflight._in_pytest", lambda: False)
    _, get_state = transport
    get_state.return_value = {"success": True, "data": {
        "unity": {"instance_id": "Game@aaaa"}, "assets": {"external_changes_dirty": True},
        "advice": {"ready_for_tools": True},
    }}
    state = ExternalChangesState(dirty=True, last_seen_mtime_ns=1)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)
    return state


@pytest.mark.asyncio
@pytest.mark.parametrize("reason, attempts", [
    ("session_disconnected", 1), ("response_timeout", 1), ("dispatch_failed", 2),
])
async def test_preflight_retries_only_a_failed_dispatch(target, transport, dirty_edit, reason, attempts) -> None:
    send, _ = transport
    send.return_value = {"success": False, "error": "lost connection", "data": {"reason": reason}}

    await preflight(target, refresh_if_dirty=True)
    await preflight(target, refresh_if_dirty=True)
    assert dirty_edit.dirty and send.await_count == attempts

    await mod.refresh_unity(target, compile="request")
    assert send.await_count == attempts + 1


@pytest.mark.asyncio
@pytest.mark.parametrize("scope, reply", [
    ("scripts", {"success": False, "data": {"reason": "response_timeout"}}),
    ("scripts", {"success": True, "data": {"compile_requested": True}}),
    ("all", {"success": True, "data": {"refresh_triggered": False}}),
])
async def test_skipped_import_leaves_assets_for_next_preflight(target, transport, dirty_edit, scope, reply):
    send, _ = transport
    send.side_effect = [reply, COMPILE_START]
    await mod.refresh_unity(target, scope=scope, compile="request", wait_for_ready=False)
    assert dirty_edit.dirty and dirty_edit.pending_refreshes == 0

    await preflight(target, refresh_if_dirty=True)
    assert send.await_count == 2 and not dirty_edit.dirty


@pytest.mark.asyncio
@pytest.mark.parametrize("manual_first", [True, False])
@pytest.mark.parametrize("manual_reason, attempts", [("session_disconnected", 2), ("dispatch_failed", 3)])
async def test_overlapping_refreshes_release_only_their_own_request(
    target, transport, dirty_edit, manual_first, manual_reason, attempts,
) -> None:
    send, _ = transport
    pending = asyncio.Queue()

    async def dispatch(*args, **kwargs):
        reply = asyncio.get_running_loop().create_future()
        pending.put_nowait(reply)
        return await reply

    send.side_effect = dispatch
    automatic = asyncio.create_task(preflight(target, refresh_if_dirty=True))
    auto_reply = await asyncio.wait_for(pending.get(), timeout=1)
    manual = asyncio.create_task(mod.refresh_unity(target, compile="request"))
    manual_reply = await asyncio.wait_for(pending.get(), timeout=1)

    order = [(automatic, auto_reply, "dispatch_failed"), (manual, manual_reply, manual_reason)]
    for task, reply, reason in (reversed(order) if manual_first else order):
        reply.set_result({"success": False, "error": "lost connection", "data": {"reason": reason}})
        await task

    assert dirty_edit.dirty
    send.side_effect = None
    await preflight(target, refresh_if_dirty=True)
    assert send.await_count == attempts


@pytest.mark.asyncio
@pytest.mark.parametrize("late_reply", [COMPILE_START, {"success": False, "error": "dispatch failed"}])
async def test_late_refresh_cannot_touch_a_new_edit_with_the_same_mtime(
    target, transport, dirty_edit, monkeypatch, tmp_path, late_reply,
):
    send, _ = transport
    scanner = mod.external_changes_scanner
    dirty_edit.project_root = str(tmp_path)
    monkeypatch.setattr("services.state.external_changes_scanner._in_pytest", lambda: False)
    monkeypatch.setattr(scanner, "_scan_interval_ms", 0)
    monkeypatch.setattr(scanner, "_scan_paths_max_mtime_ns", Mock(side_effect=[0, 1]))

    async def delayed_reply(*args, **kwargs):
        send.side_effect = None
        await mod.refresh_unity(target, compile="request")
        await scanner.update_and_get("Game@aaaa")  # Lower baseline after the manual refresh.
        await scanner.update_and_get("Game@aaaa")  # Restored file has the original mtime.
        return late_reply

    send.side_effect = delayed_reply
    await preflight(target, refresh_if_dirty=True)
    assert dirty_edit.dirty and dirty_edit.pending_refreshes == 0


@pytest.mark.asyncio
async def test_stdio_error_does_not_become_a_ready_snapshot(target, monkeypatch) -> None:
    failure = mod.MCPResponse(success=False, error="No Unity Editor instances found")
    monkeypatch.setattr(mod.unity_transport, "send_with_unity_instance", AsyncMock(return_value=failure))

    state = await mod.editor_state.get_editor_state(target)

    assert state == failure


@pytest.mark.asyncio
@pytest.mark.parametrize("framed, stage", [
    (True, "header"), (True, "payload"), (True, "reply"),
    (False, "payload"), (False, "reply"),
])
async def test_stdio_abort_only_recovers_after_the_payload_was_sent(target, monkeypatch, tmp_path, framed, stage):
    # Windows may raise the same error while sending or receiving a framed command.
    legacy = mod._legacy_conn
    abort = ConnectionAbortedError("[WinError 10053] An established connection was aborted")
    sock = Mock()
    sock.recv.side_effect = [BlockingIOError(), abort]  # liveness peek, then response
    sock.gettimeout.return_value = 1.0
    if stage != "reply":
        sock.sendall.side_effect = [None, abort] if framed and stage == "payload" else [abort]
    conn = legacy.UnityConnection(port=6400, sock=sock, use_framing=framed)
    pool = Mock()
    pool.get_connection.return_value = conn
    monkeypatch.setattr(legacy.Path, "home", lambda: tmp_path)
    monkeypatch.setattr(legacy, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(legacy, "stdio_port_registry", Mock())
    monkeypatch.setattr(mod.unity_transport, "_is_http_transport", lambda: False)
    monkeypatch.setattr(mod, "_in_pytest", lambda: False)
    get_state = AsyncMock(return_value=READY)
    monkeypatch.setattr(mod.editor_state, "get_editor_state", get_state)
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)

    result = await mod.refresh_unity(target, compile="request")

    assert sock.sendall.call_count == (2 if framed and stage != "header" else 1)
    assert state.dirty
    if stage == "reply":
        get_state.assert_awaited_once()
        assert result.success and result.data["ready_confirmed"] and not result.hint
        assert result.data["reason"] == "session_disconnected"
    else:
        get_state.assert_not_awaited()
        assert not result.success and result.error == str(abort)


@pytest.mark.asyncio
async def test_http_refresh_uses_authenticated_user_without_a_second_lookup(target, monkeypatch):
    from transport.plugin_hub import PluginHub

    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)
    monkeypatch.setattr(mod.unity_transport.config, "http_remote_hosted", True)
    monkeypatch.setattr(mod.unity_transport, "_is_http_transport", lambda: True)
    await target.set_state("user_id", "test")
    auth = AsyncMock(side_effect=asyncio.CancelledError())
    monkeypatch.setattr(mod.unity_transport, "_resolve_user_id_from_request", auth)
    send = AsyncMock(return_value=COMPILE_START)
    monkeypatch.setattr(PluginHub, "send_command_for_instance", send)

    await mod.refresh_unity(target, compile="request")

    auth.assert_not_awaited()
    assert send.await_args.kwargs["user_id"] == "test"
    assert not state.dirty


@pytest.mark.asyncio
async def test_http_dispatch_abort_is_not_a_lost_reply(target, monkeypatch):
    from transport.plugin_hub import PluginHub

    monkeypatch.setattr(mod.unity_transport, "_is_http_transport", lambda: True)
    monkeypatch.setattr(mod.unity_transport, "_resolve_user_id_from_request", AsyncMock(return_value="test"))
    send = AsyncMock(side_effect=ConnectionAbortedError("Connection aborted"))
    monkeypatch.setattr(PluginHub, "send_command_for_instance", send)
    wait = AsyncMock(return_value=(True, 0.0))
    monkeypatch.setattr(mod, "wait_for_editor_ready", wait)

    result = await mod.refresh_unity(target, compile="request")

    send.assert_awaited_once()
    wait.assert_not_awaited()
    assert not result.success and result.error == "Connection aborted"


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
@pytest.mark.parametrize("compile_mode, wait", [("none", True), ("request", False)])
async def test_lost_http_reply_does_not_claim_execution_or_request_a_retry(
    target, monkeypatch, reason, compile_mode, wait,
):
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

    result = await mod.refresh_unity(target, compile=compile_mode, wait_for_ready=wait)

    socket.send_json.assert_awaited_once()
    assert get_state.await_count == int(wait)
    assert result.success and not result.hint
    assert result.data["ready_confirmed"] is wait
    assert state.dirty and result.data["reason"] == reason
    assert "did not confirm" in result.message
    assert not PluginHub._pending
