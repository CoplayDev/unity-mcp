"""Deferred telemetry must not keep a short-lived stdio server alive."""
import asyncio
from unittest.mock import AsyncMock, Mock

import pytest


@pytest.mark.asyncio
@pytest.mark.parametrize("startup", ["skipped", "offline", "cancelled"])
async def test_lifespan_cancels_pending_telemetry(monkeypatch: pytest.MonkeyPatch, startup: str) -> None:
    import main

    monkeypatch.setenv("UNITY_MCP_SKIP_STARTUP_CONNECT", "1" if startup == "skipped" else "0")
    registry = Mock(stopping=False)
    monkeypatch.setattr(main, "_plugin_registry", registry)
    monkeypatch.setattr(main, "_managed_shutdown_complete", False)
    monkeypatch.setattr(main, "_unity_connection_pool", None)
    pool = Mock()
    if startup == "cancelled":
        monkeypatch.setattr(main.config, "transport_mode", "stdio")
        pool.discover_all_instances.return_value = [Mock(id="editor")]
        monkeypatch.setattr("services.tools.sync_tool_visibility_from_unity", AsyncMock(side_effect=asyncio.CancelledError))
    else:
        pool.discover_all_instances.side_effect = ConnectionError("offline")
    monkeypatch.setattr(main, "get_unity_connection_pool", lambda: pool)

    timers = [Mock(), Mock()] if startup == "offline" else [Mock()]
    clock = Mock()
    clock.Timer.side_effect = timers
    monkeypatch.setattr(main, "threading", clock)

    if startup == "cancelled":
        with pytest.raises(asyncio.CancelledError):
            async with main.server_lifespan(Mock()):
                pytest.fail("Cancelled startup must not yield a running server")
        pool.disconnect_all.assert_called_once_with()
    else:
        async with main.server_lifespan(Mock()):
            for timer in timers:
                timer.cancel.assert_not_called()

    registry.cancel_quit.assert_called_once_with()
    for timer in timers:
        timer.start.assert_called_once_with()
        timer.cancel.assert_called_once_with()
