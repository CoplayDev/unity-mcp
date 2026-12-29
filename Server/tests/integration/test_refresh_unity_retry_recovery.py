import asyncio
from pathlib import Path
from unittest.mock import AsyncMock, Mock

import pytest

from models import MCPResponse
from services.state.external_changes_scanner import external_changes_scanner
from services.state.external_changes_scanner import ExternalChangesState

from .test_helpers import DummyContext


@pytest.mark.asyncio
async def test_bridge_cannot_select_another_editors_history(monkeypatch: pytest.MonkeyPatch) -> None:
    from core.config import config
    from services.resources import editor_state
    from services.tools import preflight

    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(preflight, "_in_pytest", lambda: False)
    ctx = DummyContext()
    await ctx.set_state("unity_instance", "A@abc")
    state = {"success": True, "data": {"unity": {"instance_id": "B@def"}}}
    monkeypatch.setattr(editor_state.unity_transport, "send_with_unity_instance", AsyncMock(return_value=state))
    history = Mock()
    monkeypatch.setattr(external_changes_scanner, "update_and_get", history)
    gate = await preflight.preflight(ctx, refresh_if_dirty=True)
    assert not gate.success and gate.error == "instance_mismatch"
    history.assert_not_called()


@pytest.mark.asyncio
@pytest.mark.parametrize("failure", ["send", "disconnect", "timeout", "reply_before_send_error"])
async def test_http_refresh_distinguishes_send_failure_from_lost_reply(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path, failure: str,
) -> None:
    from core.config import config
    from services.tools.refresh_unity import refresh_unity
    from transport.plugin_hub import PluginDisconnectedError, PluginHub

    ctx = DummyContext()
    await ctx.set_state("unity_instance", "Project@abc")
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(external_changes_scanner, "_http_bindings", {"abc": tmp_path})
    state = ExternalChangesState(project_root=tmp_path, dirty=True)
    monkeypatch.setitem(external_changes_scanner._states, tmp_path, state)
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_pending", {})
    monkeypatch.setattr(PluginHub, "_resolve_session_id", AsyncMock(return_value="session"))
    monkeypatch.setattr(PluginHub, "_ensure_live_connection", AsyncMock(return_value=True))

    async def send(message):
        if failure == "send":
            raise ConnectionAbortedError("send aborted")
        pending = PluginHub._pending[message["id"]]["future"]
        if failure == "reply_before_send_error":
            pending.set_result({"success": True, "data": {"received": True}})
            raise ConnectionAbortedError("socket closed while draining")
        error = PluginDisconnectedError("disconnected") if failure == "disconnect" else asyncio.TimeoutError()
        pending.set_exception(error)

    socket = Mock(send_json=AsyncMock(side_effect=send))
    monkeypatch.setattr(PluginHub, "_get_connection", AsyncMock(return_value=socket))
    result = await refresh_unity(ctx, compile="request")
    socket.send_json.assert_awaited_once()
    assert not PluginHub._pending
    assert result.success is (failure != "send")
    assert state.dirty is (failure != "reply_before_send_error")
    if failure in {"disconnect", "timeout"}:
        assert result.data["reason"] == {"disconnect": "session_disconnected", "timeout": "response_timeout"}[failure]
    if failure == "send":
        assert result.data["reason"] == "send_failed"
    if failure == "reply_before_send_error":
        assert result.data["received"] is True


@pytest.mark.asyncio
@pytest.mark.parametrize("scope", ["scripts", "assets", "all"])
async def test_only_asset_import_can_acknowledge_project_changes(
    monkeypatch: pytest.MonkeyPatch, scope: str,
) -> None:
    from core.config import config
    from types import SimpleNamespace
    import services.tools.refresh_unity as mod

    inst = "First@123"
    monkeypatch.setattr(config, "transport_mode", "stdio")
    pool = mod._legacy_conn.UnityConnectionPool()
    pool._default_instance_id = inst
    editors = [SimpleNamespace(id=inst), SimpleNamespace(id="Second@456")]
    monkeypatch.setattr(pool, "discover_all_instances", lambda: editors)
    monkeypatch.setattr(mod._legacy_conn, "get_unity_connection_pool", lambda: pool)
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(external_changes_scanner._states, inst, state)
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(mod._legacy_conn, "async_send_command_with_retry", send)
    result = await mod.refresh_unity(DummyContext(), scope=scope)
    assert result.success
    assert send.await_args.kwargs["instance_id"] == inst
    assert state.dirty is (scope == "scripts")
    assert (state.last_cleared_unix_ms is None) is (scope == "scripts")


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
async def test_tcp_refresh_aborted_during_payload_keeps_pending_changes(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path, wait: bool,
) -> None:
    from core.config import config
    from services.tools.refresh_unity import refresh_unity
    from transport.legacy import unity_connection as tcp

    inst = "Example@123"
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(external_changes_scanner._states, inst, state)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(tcp.Path, "home", lambda: tmp_path)
    socket = Mock()
    socket.sendall.side_effect = [None, ConnectionAbortedError("connection aborted")]
    conn = tcp.UnityConnection(port=6400, instance_id=inst, sock=socket, use_framing=True)
    pool = tcp.UnityConnectionPool()
    pool._default_instance_id = inst
    monkeypatch.setattr(pool, "discover_all_instances", lambda: [Mock(id=inst), Mock(id="Other@456")])
    monkeypatch.setattr(pool, "get_connection", lambda target: conn)
    monkeypatch.setattr(tcp, "get_unity_connection_pool", lambda: pool)
    monkeypatch.setattr(tcp.stdio_port_registry, "get_instances", lambda **kwargs: [])
    result = await refresh_unity(DummyContext(), compile="request", wait_for_ready=wait)
    assert socket.sendall.call_count == 2
    assert not result.success and result.error == "connection aborted"
    assert state.dirty and state.pending_refreshes == 0 and state.last_cleared_unix_ms is None


@pytest.mark.asyncio
async def test_preflight_guards_reconciliation_and_refresh_failure(monkeypatch: pytest.MonkeyPatch) -> None:
    from core.config import config
    from services.resources import editor_state
    from services.tools import preflight, refresh_unity

    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(preflight, "_in_pytest", lambda: False)
    ctx = DummyContext()
    inst = "Example@123"
    data = {"unity": {"instance_id": inst}, "assets": {"external_changes_dirty": None}}
    read = AsyncMock(return_value={"success": True, "data": data})
    monkeypatch.setattr(editor_state, "get_editor_state", read)
    refresh = AsyncMock(return_value=MCPResponse(success=False, hint="retry", error="send_failed"))
    monkeypatch.setattr(refresh_unity, "_refresh_unity", refresh)
    monkeypatch.setitem(external_changes_scanner._states, inst, ExternalChangesState())
    external_changes_scanner.retire(inst)
    gate = await preflight.preflight(ctx, refresh_if_dirty=True)
    assert gate.hint == "retry" and gate.data["reason"] == "checking_external_changes"
    assert await preflight.preflight(ctx, refresh_if_dirty=False) is None
    refresh.assert_not_awaited()
    # The file check finishes after the editor snapshot was taken.
    external_changes_scanner._get_state(inst).mark_dirty()
    gate = await preflight.preflight(ctx, refresh_if_dirty=True)
    assert gate.error == "send_failed"
    refresh.assert_awaited_once()
    refresh.return_value = MCPResponse(success=True)
    release = external_changes_scanner.begin_refresh(inst, automatic=True)
    gate = await preflight.preflight(ctx, refresh_if_dirty=True)
    assert gate.error == "refresh_unconfirmed"
    release()
    assert await preflight.preflight(ctx, refresh_if_dirty=True) is None


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
async def test_default_tcp_editor_keeps_pending_edits_on_preflight_rejection(
    monkeypatch: pytest.MonkeyPatch, wait: bool,
) -> None:
    from types import SimpleNamespace
    from core.config import config
    import services.tools.refresh_unity as mod

    first = "First@123"
    pool = mod._legacy_conn.UnityConnectionPool()
    pool._default_instance_id = first
    editors = [SimpleNamespace(id=first), SimpleNamespace(id="Second@456")]
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(pool, "discover_all_instances", lambda: editors)
    monkeypatch.setattr(mod._legacy_conn, "get_unity_connection_pool", lambda: pool)
    state = ExternalChangesState()
    state.mark_dirty()
    monkeypatch.setitem(external_changes_scanner._states, first, state)

    async def rejected(command, params, *, instance_id, **kwargs):
        assert instance_id == first
        return MCPResponse(success=False, error="Unity is reloading; please retry", hint="retry")

    monkeypatch.setattr(mod._legacy_conn, "async_send_command_with_retry", rejected)
    result = await mod.refresh_unity(DummyContext(), compile="request", wait_for_ready=wait)
    assert not result.success and result.hint == "retry"
    assert state.dirty and state.last_cleared_unix_ms is None


@pytest.mark.asyncio
@pytest.mark.parametrize("change_at", ["dispatch", "readiness", "never"])
async def test_unpinned_tcp_refresh_stays_with_original_editor(
    monkeypatch: pytest.MonkeyPatch, change_at: str,
) -> None:
    from types import SimpleNamespace
    import services.tools.refresh_unity as refresh_mod
    from core.config import config

    ctx = DummyContext()
    first, second = "First@123", "Second@456"
    state = ExternalChangesState()
    state.mark_dirty()
    monkeypatch.setitem(external_changes_scanner._states, first, state)
    monkeypatch.setattr(config, "transport_mode", "stdio")
    monkeypatch.setattr(refresh_mod, "_in_pytest", lambda: False)
    pool = refresh_mod._legacy_conn.UnityConnectionPool()
    pool._default_instance_id = None
    instances = [SimpleNamespace(id=first, name="First", hash="123", port=6400, path="/first")]
    monkeypatch.setattr(pool, "discover_all_instances", lambda **kwargs: instances)
    monkeypatch.setattr(refresh_mod._legacy_conn, "get_unity_connection_pool", lambda: pool)
    dispatched = []
    polled = []

    async def send(command, params, *, instance_id=None, **kwargs):
        if change_at == "dispatch":
            instances[:] = [SimpleNamespace(id=second, name="Second", hash="456", port=6401, path="/second")]
        try:
            target = pool._resolve_instance_id(instance_id, instances)
        except ConnectionError as exc:
            return MCPResponse(success=False, error=str(exc))
        dispatched.append(target.id)
        return {"success": True}

    async def ready(context):
        polled.append(await context.get_state("unity_instance"))
        observed = second if change_at == "readiness" else first
        return {"data": {"unity": {"instance_id": observed}, "advice": {"ready_for_tools": True}}}

    monkeypatch.setattr(refresh_mod._legacy_conn, "async_send_command_with_retry", send)
    monkeypatch.setattr(refresh_mod.editor_state, "get_editor_state", ready)
    result = await refresh_mod.refresh_unity(ctx)
    assert result.success is (change_at == "never")
    if change_at == "readiness":
        assert result.data["reason"] == "instance_mismatch"
    assert dispatched == ([] if change_at == "dispatch" else [first])
    assert polled == dispatched
    assert state.dirty is (change_at != "never")
    assert await ctx.get_state("unity_instance") is None


@pytest.mark.asyncio
async def test_refresh_preserves_edits_during_dispatch(monkeypatch: pytest.MonkeyPatch) -> None:
    import services.tools.refresh_unity as refresh_mod

    ctx = DummyContext()
    inst = "Example@1234"
    await ctx.set_state("unity_instance", inst)
    state = ExternalChangesState()
    state.mark_dirty()
    monkeypatch.setitem(external_changes_scanner._states, inst, state)

    async def send(*args, **kwargs) -> dict[str, bool]:
        state.mark_dirty()
        return {"success": True}

    monkeypatch.setattr(refresh_mod.unity_transport, "send_with_unity_instance", send)
    await refresh_mod.refresh_unity(ctx, wait_for_ready=False)
    assert state.dirty
    assert state.last_cleared_unix_ms is None


@pytest.mark.asyncio
@pytest.mark.parametrize("wait", [False, True])
async def test_no_import_ack_for_lost_default_editor_reply(
    monkeypatch: pytest.MonkeyPatch, wait: bool,
) -> None:
    from types import SimpleNamespace
    from core.config import config
    import services.tools.refresh_unity as mod

    inst = "First@123"
    monkeypatch.setattr(config, "transport_mode", "stdio")
    pool = mod._legacy_conn.UnityConnectionPool()
    pool._default_instance_id = inst
    editors = [SimpleNamespace(id=inst), SimpleNamespace(id="Second@456")]
    monkeypatch.setattr(pool, "discover_all_instances", lambda: editors)
    monkeypatch.setattr(mod._legacy_conn, "get_unity_connection_pool", lambda: pool)
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(external_changes_scanner._states, inst, state)
    send = AsyncMock(return_value=MCPResponse(
        success=False, error="timeout receiving Unity reply", data={"reason": "response_timeout"}))
    ready = AsyncMock(return_value=(True, 0.1))
    monkeypatch.setattr(mod._legacy_conn, "async_send_command_with_retry", send)
    monkeypatch.setattr(mod, "wait_for_editor_ready", ready)
    result = await mod.refresh_unity(DummyContext(), compile="request", wait_for_ready=wait)
    assert send.await_args.kwargs["instance_id"] == inst
    assert ready.await_count == int(wait)
    assert state.dirty and state.last_cleared_unix_ms is None
    assert result.data["reason"] == "response_timeout"


@pytest.mark.asyncio
async def test_refresh_unity_recovers_from_retry_disconnect(monkeypatch):
    """Recover readiness after a disconnect without claiming asset import."""
    from services.tools.refresh_unity import refresh_unity

    ctx = DummyContext()
    await ctx.set_state("unity_instance", "UnityMCPTests@cc8756d4cce0805a")

    # Seed dirty state
    inst = "UnityMCPTests@cc8756d4cce0805a"
    monkeypatch.setitem(external_changes_scanner._states, inst, ExternalChangesState(dirty=True, dirty_since_unix_ms=1))

    async def fake_send_with_unity_instance(send_fn, unity_instance, command_type, params, **kwargs):
        if command_type == "refresh_unity":
            return {"success": False, "error": "disconnected", "hint": "retry"}
        elif command_type == "get_editor_state":
            return {"success": True, "data": {"advice": {"ready_for_tools": True}}}
        raise ValueError(f"Unexpected command: {command_type}")

    import services.tools.refresh_unity as refresh_mod
    monkeypatch.setattr(refresh_mod.unity_transport, "send_with_unity_instance", fake_send_with_unity_instance)

    resp = await refresh_unity(ctx, wait_for_ready=True)
    payload = resp.model_dump() if hasattr(resp, "model_dump") else resp
    assert payload["success"] is True
    assert payload.get("data", {}).get("recovered_from_disconnect") is True

    assert external_changes_scanner._states[inst].dirty is True




def test_refresh_claims_are_per_editor_and_end_with_the_edit(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
) -> None:
    from core.config import config

    scanner = type(external_changes_scanner)()
    monkeypatch.setattr(config, "transport_mode", "http")
    scanner._http_bindings = {"a": tmp_path, "b": tmp_path}
    state = scanner._states[tmp_path] = ExternalChangesState(project_root=tmp_path)
    for project_hash in "ab":
        state.editor_record(project_hash)
    state.mark_dirty()

    release = scanner.begin_refresh("P@a", automatic=True)
    assert release and scanner.begin_refresh("P@a", automatic=True) is None
    assert scanner.refresh_pending("P@a") and not scanner.refresh_pending("P@b")
    assert scanner.begin_refresh("P@b", automatic=True)

    state.mark_dirty()
    assert not scanner.refresh_pending("P@a")
    assert scanner.begin_refresh("P@a", automatic=True)
    release()  # A late reply for the first edit leaves the new claim alone.
    assert scanner.refresh_pending("P@a")

    scanner.retire(tmp_path)
    assert not scanner.refresh_pending("P@a")
