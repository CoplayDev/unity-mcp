import pytest

from models import MCPResponse
from services.state.external_changes_scanner import external_changes_scanner
from services.state.external_changes_scanner import ExternalChangesState

from .test_helpers import DummyContext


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
async def test_refresh_unity_recovers_from_retry_disconnect(monkeypatch):
    """
    Option A: if Unity disconnects and the transport returns hint=retry, refresh_unity(wait_for_ready=true)
    should poll readiness and then return success + clear external dirty.
    """
    from services.tools.refresh_unity import refresh_unity

    ctx = DummyContext()
    await ctx.set_state("unity_instance", "UnityMCPTests@cc8756d4cce0805a")

    # Seed dirty state
    inst = "UnityMCPTests@cc8756d4cce0805a"
    external_changes_scanner._states[inst] = ExternalChangesState(dirty=True, dirty_since_unix_ms=1)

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

    # Dirty should be cleared
    assert external_changes_scanner._states[inst].dirty is False


