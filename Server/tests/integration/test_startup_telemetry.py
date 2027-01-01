"""Deferred telemetry must not keep a short-lived stdio server alive."""
import asyncio
from unittest.mock import AsyncMock, Mock

import pytest


@pytest.fixture
def pool(monkeypatch: pytest.MonkeyPatch) -> Mock:
    import main

    monkeypatch.setattr(main, "_managed_shutdown_complete", False)
    monkeypatch.setattr(main, "_unity_connection_pool", None)
    monkeypatch.setattr(main, "_server_version", None)
    mock_pool = Mock()
    monkeypatch.setattr(main, "get_unity_connection_pool", lambda: mock_pool)
    return mock_pool


@pytest.mark.asyncio
@pytest.mark.parametrize("startup", ["skipped", "offline", "cancelled"])
async def test_lifespan_cancels_pending_telemetry(
    monkeypatch: pytest.MonkeyPatch, pool: Mock, startup: str
) -> None:
    import main

    monkeypatch.setenv("UNITY_MCP_SKIP_STARTUP_CONNECT", "1" if startup == "skipped" else "0")
    registry = Mock(stopping=False)
    monkeypatch.setattr(main, "_plugin_registry", registry)
    if startup == "cancelled":
        monkeypatch.setattr(main.config, "transport_mode", "stdio")
        pool.discover_all_instances.return_value = [Mock(id="editor")]
        monkeypatch.setattr("services.tools.sync_tool_visibility_from_unity", AsyncMock(side_effect=asyncio.CancelledError))
    else:
        pool.discover_all_instances.side_effect = ConnectionError("offline")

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
    for scheduled in clock.Timer.call_args_list:
        delay, callback = scheduled.args
        assert delay == 1.0
        assert callable(callback)
    for timer in timers:
        timer.start.assert_called_once_with()
        timer.cancel.assert_called_once_with()


@pytest.mark.asyncio
@pytest.mark.parametrize("error", [None, ConnectionError("offline"), RuntimeError("unexpected")])
async def test_connection_time_excludes_telemetry_delay(
    monkeypatch: pytest.MonkeyPatch, pool: Mock, error: Exception | None
) -> None:
    import main

    monkeypatch.setenv("UNITY_MCP_SKIP_STARTUP_CONNECT", "0")
    monkeypatch.setattr(main, "_plugin_registry", Mock(stopping=False))
    clock = Mock()
    clock.perf_counter.return_value = 10.0
    monkeypatch.setattr(main, "time", clock)
    timers = Mock()
    monkeypatch.setattr(main, "threading", timers)
    monkeypatch.setattr(main.config, "transport_mode", "stdio")
    record = Mock()
    monkeypatch.setattr(main, "record_telemetry", record)

    def discover() -> list[Mock]:
        clock.perf_counter.return_value = 10.125
        if error is not None:
            raise error
        return [Mock(id="editor")]

    async def sync_tools(*, notify: bool) -> dict[str, bool]:
        clock.perf_counter.return_value += 0.25
        return {"synced": True}

    pool.discover_all_instances.side_effect = discover
    monkeypatch.setattr("services.tools.sync_tool_visibility_from_unity", sync_tools)
    async with main.server_lifespan(Mock()):
        record.assert_not_called()
        delay, callback = timers.Timer.call_args_list[1].args
        assert delay == 1.0
        clock.perf_counter.return_value += delay
        callback()
        if error is None:
            outcome = {"status": "connected", "instance_count": 1}
        else:
            outcome = {"status": "failed", "error": str(error)}
        record.assert_called_once_with(
            main.RecordType.UNITY_CONNECTION, {**outcome, "connection_time_ms": 125}
        )
