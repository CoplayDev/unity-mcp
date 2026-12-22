"""Deferred telemetry must not keep a short-lived stdio server alive."""
from unittest.mock import Mock

import pytest


@pytest.mark.asyncio
@pytest.mark.parametrize("skip_connect", [True, False])
async def test_lifespan_cancels_pending_telemetry(monkeypatch, skip_connect):
    import main

    monkeypatch.setenv("UNITY_MCP_SKIP_STARTUP_CONNECT", "1" if skip_connect else "0")
    registry = Mock(stopping=False)
    monkeypatch.setattr(main, "_plugin_registry", registry)
    monkeypatch.setattr(main, "_managed_shutdown_complete", False)
    monkeypatch.setattr(main, "_unity_connection_pool", None)
    pool = Mock()
    pool.discover_all_instances.side_effect = ConnectionError("offline")
    monkeypatch.setattr(main, "get_unity_connection_pool", lambda: pool)

    timers = [Mock()] if skip_connect else [Mock(), Mock()]
    clock = Mock()
    clock.Timer.side_effect = timers
    monkeypatch.setattr(main, "threading", clock)

    async with main.server_lifespan(Mock()):
        for timer in timers:
            timer.start.assert_called_once_with()
            timer.cancel.assert_not_called()

    registry.cancel_quit.assert_called_once_with()
    for timer in timers:
        timer.cancel.assert_called_once_with()
