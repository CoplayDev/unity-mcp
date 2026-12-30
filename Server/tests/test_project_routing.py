"""End-to-end routing boundaries with real FastMCP requests and an in-memory registry."""

import asyncio
import time
from unittest.mock import AsyncMock, Mock

import httpx
import pytest
from fastmcp import Client, Context, FastMCP

from core.config import config
from transport.plugin_hub import InstanceSelectionRequiredError, PluginHub
from transport.plugin_registry import PluginRegistry
from transport.models import RegisterMessage
from transport.unity_instance_middleware import UnityInstanceMiddleware


@pytest.fixture
def local_hub(monkeypatch: pytest.MonkeyPatch) -> PluginRegistry:
    registry = PluginRegistry()
    monkeypatch.setattr(config, "transport_mode", "http")
    monkeypatch.setattr(config, "http_remote_hosted", False)
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_connections", {})
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_ping_tasks", {})
    monkeypatch.setattr(PluginHub, "_last_pong", {})
    monkeypatch.setenv("UNITY_MCP_DISCONNECT_GRACE_S", "600")
    return registry


@pytest.mark.asyncio
async def test_list_tools_exposes_optional_per_call_target(local_hub: PluginRegistry) -> None:
    from services.tools.debug_request_context import debug_request_context
    from services.tools.execute_custom_tool import execute_custom_tool
    from services.tools.manage_script import manage_script_capabilities
    from services.tools.manage_tools import manage_tools
    from services.tools.set_active_instance import set_active_instance

    await local_hub.register("sa", "Game", "aaaa", "6000")
    await local_hub.register("sb", "Game", "bbbb", "6000")
    server = FastMCP("routing-schema")
    server.add_middleware(UnityInstanceMiddleware())

    @server.tool
    async def target(ctx: Context, action: str) -> str:
        return f"{action}:{await ctx.get_state('unity_instance')}"

    non_routed_tools = (debug_request_context, manage_script_capabilities, manage_tools, set_active_instance)
    for tool in (*non_routed_tools, execute_custom_tool):
        server.tool(tool)

    @server.tool
    async def custom(unity_instance: str = "custom") -> None:
        pass

    async with Client(server) as client:
        schemas = {tool.name: tool.inputSchema for tool in await client.list_tools()}
        schema = schemas["target"]
        assert schema["properties"]["unity_instance"]["default"] is None
        assert schema["required"] == ["action"]
        for tool in non_routed_tools:
            assert "unity_instance" not in schemas[tool.__name__]["properties"], tool.__name__
        assert "unity_instance" in schemas["execute_custom_tool"]["properties"]
        assert schemas["custom"]["properties"]["unity_instance"]["default"] == "custom"
        assert "unity_instance" not in (await server.get_tool("target")).parameters["properties"]
        # Session metadata is available even with two editors and no selection.
        groups = await client.call_tool("manage_tools", {"action": "list_groups"})
        assert any(group["name"] == "core" and group["enabled"] for group in groups.data["groups"])

        await client.call_tool("set_active_instance", {"instance": "Game@aaaa"})
        result = await client.call_tool("target", {"action": "read", "unity_instance": "bbbb"})
        assert result.data == "read:Game@bbbb"
        diagnostic = await client.call_tool("debug_request_context", {})
        assert diagnostic.data["data"]["session_state"]["active_instance"] == "Game@aaaa"


@pytest.mark.asyncio
async def test_concurrent_per_call_targets_do_not_touch_session_pin(local_hub: PluginRegistry) -> None:
    await local_hub.register("sa", "Game", "aaaa", "6000")
    await local_hub.register("sb", "Game", "bbbb", "6000")
    server = FastMCP("routing-test")
    middleware = UnityInstanceMiddleware()
    server.add_middleware(middleware)
    arrived = asyncio.Event()
    requests = []

    @server.tool
    async def target(ctx: Context, wait: bool = False) -> str:
        if wait:
            requests.append(ctx.session_id)
            if len(requests) == 2:
                arrived.set()
            await asyncio.wait_for(arrived.wait(), 5)
        return f"{await ctx.get_state('unity_instance')}:{await ctx.get_state('unity_session_id')}"

    @server.tool
    async def pin(ctx: Context) -> None:
        await middleware.set_active_instance(ctx, "Game@aaaa")

    async with Client(server) as client:
        answers = await asyncio.gather(*(
            client.call_tool("target", {"unity_instance": f"Game@{h}", "wait": True})
            for h in ("aaaa", "bbbb")
        ))
        assert len(set(requests)) == 1
        assert [a.data for a in answers] == ["Game@aaaa:sa", "Game@bbbb:sb"]
        assert (await client.call_tool("target", {})).data == "None:None"
        await client.call_tool("pin", {})
        assert (await client.call_tool("target", {"unity_instance": "bbbb"})).data == "Game@bbbb:sb"
        assert (await client.call_tool("target", {})).data == "Game@aaaa:sa"


@pytest.mark.asyncio
async def test_new_session_during_restart_never_pins_the_surviving_editor(local_hub: PluginRegistry) -> None:
    await local_hub.register("sa", "A", "aaaa", "6000")
    await local_hub.register("sb", "B", "bbbb", "6000")
    ws = object()
    PluginHub._connections["sa"] = ws
    hub = PluginHub({"type": "websocket"}, receive=AsyncMock(), send=AsyncMock())
    await hub.on_disconnect(ws, 1006)
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    assert PluginHub.recently_disconnected_instances() == ["A@aaaa"]

    server = FastMCP("restart-test")
    server.add_middleware(UnityInstanceMiddleware())

    @server.tool
    async def route(ctx: Context) -> str:
        try:
            return await PluginHub._resolve_session_id(
                await ctx.get_state("unity_instance"), retry_on_reload=False
            )
        except InstanceSelectionRequiredError:
            return "choose"

    async with Client(server) as client:
        assert (await client.call_tool("route", {})).data == "choose"
        assert (await client.call_tool("route", {"unity_instance": "B@bbbb"})).data == "sb"
        new_ws = AsyncMock()
        new_ws.state = Mock(user_id=None)
        await hub._handle_register(new_ws, RegisterMessage(project_name="A", project_hash="aaaa"))
        sid = await local_hub.get_session_id_by_hash("aaaa")
        try:
            assert PluginHub._load_recent_disconnects() == {}
            assert (await client.call_tool("route", {})).data == "choose"
            assert (await client.call_tool("route", {"unity_instance": "A@aaaa"})).data == sid
        finally:
            await hub.on_disconnect(new_ws, 1000)


@pytest.fixture
def cli_transport(monkeypatch: pytest.MonkeyPatch) -> httpx.ASGITransport:
    import main

    monkeypatch.setattr(main, "register_all_tools", lambda *a, **kw: None)
    monkeypatch.setattr(main, "register_all_resources", lambda *a, **kw: None)
    monkeypatch.setattr(main, "custom_tool_service", None)
    monkeypatch.setattr(main, "CustomToolService", lambda *a, **kw: None)
    server = main.create_mcp_server(project_scoped_tools=False)
    return httpx.ASGITransport(app=server.http_app())


@pytest.mark.asyncio
async def test_cli_only_marks_test_status_timeouts_as_unavailable(
    local_hub: PluginRegistry, cli_transport: httpx.ASGITransport, monkeypatch: pytest.MonkeyPatch,
) -> None:
    await local_hub.register("sa", "Game", "aaaa", "6000")
    send = AsyncMock(side_effect=[asyncio.TimeoutError(), asyncio.TimeoutError(), ValueError("bad job")])
    monkeypatch.setattr(PluginHub, "send_command", send)
    async with httpx.AsyncClient(transport=cli_transport, base_url="http://test") as client:
        for command, status in [("get_test_job", 503), ("run_tests", 500), ("get_test_job", 500)]:
            response = await client.post("/api/command", json={"type": command, "unity_instance": "aaaa"})
            assert response.status_code == status
    assert send.await_count == 3


@pytest.mark.asyncio
async def test_cli_rejects_ambiguous_targets_and_guards_disconnects(
    local_hub: PluginRegistry, cli_transport: httpx.ASGITransport, monkeypatch: pytest.MonkeyPatch,
) -> None:
    send = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(PluginHub, "send_command", send)
    await local_hub.register("sa", "Game", "aaaa", "6000")
    await local_hub.register("sb", "Game", "bbbb", "6000")
    async with httpx.AsyncClient(transport=cli_transport, base_url="http://test") as client:
        async def call(**kwargs: str | None) -> httpx.Response:
            return await client.post("/api/command", json={"type": "manage_scene", **kwargs})

        for target in (None, "Game"):
            response = await call(unity_instance=target)
            assert response.status_code == 409
            assert response.json()["available_instances"] == ["Game@aaaa", "Game@bbbb"]
        assert (await client.get("/api/custom-tools")).status_code == 409
        assert (await call(unity_instance="Game@missing")).status_code == 404
        assert (await call(unity_instance=" ")).status_code == 400
        send.assert_not_awaited()
        assert (await call(unity_instance="Game@bbbb")).status_code == 200
        send.assert_awaited_once_with("sb", "manage_scene", {})
        send.reset_mock()

        await PluginHub._evict_connection("sa", "stale_websocket_state")
        assert (await call()).status_code == 409
        assert (await call(unity_instance="Game")).status_code == 409
        assert (await client.get("/api/custom-tools")).status_code == 409
        assert (await call(unity_instance="Game@aaaa")).status_code == 404
        send.assert_not_awaited()
        assert (await call(unity_instance="bbbb")).status_code == 200
        send.assert_awaited_once_with("sb", "manage_scene", {})
        monkeypatch.setenv("UNITY_MCP_DISCONNECT_GRACE_S", "0")
        assert (await call()).status_code == 200
        assert (await call(unity_instance="Game")).status_code == 200
        await local_hub.unregister("sb")
        assert (await call()).status_code == 503


@pytest.mark.asyncio
async def test_remote_hub_never_persists_or_loads_local_project_names(
    local_hub: PluginRegistry, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setattr(config, "http_remote_hosted", True)
    await local_hub.register("sa", "Private", "aaaa", "6000", user_id="tenant")
    await PluginHub._record_disconnect("sa")
    assert not PluginHub._recent_disconnects_file().exists()
    assert PluginHub.recently_disconnected_instances() == []
    assert PluginHub._load_recent_disconnects() == {}


@pytest.mark.asyncio
async def test_single_editor_handoff_does_not_require_a_pin(local_hub: PluginRegistry) -> None:
    await local_hub.register("sa", "Old", "aaaa", "6000")
    await PluginHub._evict_connection("sa", "closed")
    await local_hub.register("sb", "New", "bbbb", "6000")
    assert await PluginHub._resolve_session_id(None) == "sb"
    assert not PluginHub._recent_disconnects_file().exists()


def test_restart_state_is_validated_and_isolated_by_listener(
    local_hub: PluginRegistry, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("UNITY_MCP_HTTP_HOST", "127.0.0.1")
    monkeypatch.setenv("UNITY_MCP_HTTP_PORT", "8080")
    path = PluginHub._recent_disconnects_file()
    path.parent.mkdir(parents=True, exist_ok=True)
    for corrupt in (b"bad", b"\xff", b"[]", b'{"A@a":"not a timestamp"}',
                    b'{"monotonic":[]}', b'{"monotonic":{"A@a":true}}'):
        path.write_bytes(corrupt)
        assert PluginHub._load_recent_disconnects() == {}
    PluginHub._recent_disconnects = {"A@a": time.monotonic(), "B@b": time.monotonic() - 601}
    PluginHub._save_recent_disconnects()
    assert list(PluginHub._load_recent_disconnects()) == ["A@a"]
    monkeypatch.setenv("UNITY_MCP_HTTP_HOST", "::1")
    assert PluginHub._load_recent_disconnects() == {}
    PluginHub._recent_disconnects = {"B@b": time.monotonic()}
    PluginHub._save_recent_disconnects()
    monkeypatch.setenv("UNITY_MCP_HTTP_HOST", "127.0.0.1")
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    assert list(PluginHub._recent_disconnects) == ["A@a"]
    monkeypatch.setenv("UNITY_MCP_HTTP_PORT", "8081")
    assert PluginHub._load_recent_disconnects() == {}
    monkeypatch.setenv("UNITY_MCP_STATE_DIR", str(path / "not-a-directory"))
    PluginHub._save_recent_disconnects()
    assert PluginHub.recently_disconnected_instances() == ["A@a"]


@pytest.mark.asyncio
async def test_clock_adjustment_cannot_select_the_surviving_editor(
    local_hub: PluginRegistry, monkeypatch: pytest.MonkeyPatch,
) -> None:
    clock = Mock(wraps=time)
    clock.time.return_value = 1000
    clock.monotonic.return_value = 100
    monkeypatch.setattr("transport.plugin_hub.time", clock)
    await local_hub.register("sa", "A", "aaaa", "6000")
    await local_hub.register("sb", "B", "bbbb", "6000")
    await PluginHub._evict_connection("sa", "closed")

    clock.time.return_value = 999
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    with pytest.raises(InstanceSelectionRequiredError):
        await PluginHub._resolve_session_id(None, retry_on_reload=False)
    # The wall clock jumps before the server reads the persisted disconnect.
    clock.time.return_value = 2000
    clock.monotonic.return_value += 1
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    with pytest.raises(InstanceSelectionRequiredError):
        await PluginHub._resolve_session_id(None, retry_on_reload=False)

    clock.monotonic.return_value += 599
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    assert await PluginHub._resolve_session_id(None) == "sb"


def test_legacy_disconnects_and_monotonic_clock_reset(
    local_hub: PluginRegistry, monkeypatch: pytest.MonkeyPatch,
) -> None:
    clock = Mock(wraps=time)
    clock.time.return_value = 1000
    clock.monotonic.return_value = 100
    monkeypatch.setattr("transport.plugin_hub.time", clock)
    path = PluginHub._recent_disconnects_file()
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text('{"A@a":999,"B@b":400}', encoding="utf-8")
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    assert PluginHub.recently_disconnected_instances() == ["A@a"]
    PluginHub._save_recent_disconnects()

    clock.monotonic.return_value = 10
    PluginHub._recent_disconnects = PluginHub._load_recent_disconnects()
    assert PluginHub.recently_disconnected_instances() == ["A@a"]
    clock.monotonic.return_value = 600
    assert PluginHub.recently_disconnected_instances() == []
