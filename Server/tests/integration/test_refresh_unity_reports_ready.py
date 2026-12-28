from unittest.mock import AsyncMock

import pytest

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
async def test_refresh_reports_ready_only_after_waiting(transport, reply):
    send, get_state = transport
    send.return_value = reply
    get_state.side_effect = [COMPILING, COMPILING, READY]

    result = await mod.refresh_unity(DummyContext(), compile="request")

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
async def test_refresh_does_not_claim_deferred_compilation_finished(transport):
    send, _ = transport
    send.return_value = {"success": True, "data": {
        "compile_requested": True, "compile_started": False, "resulting_state": "idle",
    }}

    result = await mod.refresh_unity(DummyContext(), compile="request")

    assert result.data["ready_confirmed"] is True
    assert result.data["compile_started"] is False
    assert "did not start" in result.data["hint"]


@pytest.mark.asyncio
async def test_stale_snapshot_does_not_confirm_readiness_or_force_a_timeout(transport):
    _, get_state = transport
    get_state.return_value = {"data": {"advice": {
        "ready_for_tools": False, "blocking_reasons": ["stale_status"],
    }}}

    result = await mod.refresh_unity(DummyContext(), compile="request")

    get_state.assert_awaited_once()
    assert result.success
    assert result.data["ready_confirmed"] is False
    assert result.data["resulting_state"] == "unknown"
    assert "editor is ready" not in result.message


@pytest.mark.asyncio
@pytest.mark.parametrize("reason", ["no_unity_session", "stale_connection", "reloading"])
async def test_preflight_rejection_keeps_retry_hint_and_dirty_state(transport, monkeypatch, reason):
    from services.state.external_changes_scanner import ExternalChangesState

    send, get_state = transport
    send.return_value = {
        "success": False, "error": "Unity unavailable", "hint": "retry",
        "data": {"reason": reason, "retry_after_ms": 250},
    }
    ctx = DummyContext()
    await ctx.set_state("unity_instance", "Game@aaaa")
    state = ExternalChangesState(dirty=True)
    monkeypatch.setitem(mod.external_changes_scanner._states, "Game@aaaa", state)

    result = await mod.refresh_unity(ctx, compile="request")

    send.assert_awaited_once()
    get_state.assert_not_awaited()
    assert not result.success and result.hint == "retry"
    assert result.data == send.return_value["data"]
    assert state.dirty
