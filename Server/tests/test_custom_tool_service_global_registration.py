import asyncio
import typing
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from core.config import config
from models.models import ToolDefinitionModel, ToolParameterModel
from services.custom_tool_service import CustomToolService, resolve_project_id_for_unity_instance
from transport.models import RegisterToolsMessage
from transport.plugin_hub import PluginHub
from transport.plugin_registry import PluginRegistry


class _RecordingMcp:
    def __init__(self):
        self.tools = {}

    def custom_route(self, _path, methods=None):  # noqa: ARG002
        def _decorator(fn):
            return fn

        return _decorator

    def tool(self, name, description=None):  # noqa: ARG002
        def _decorator(fn):
            self.tools[name] = fn
            return fn

        return _decorator


def test_global_tool_keeps_parameter_annotations_through_wrappers():
    """FastMCP builds the tool schema from the registered function's type hints. If the
    logging/telemetry wrappers lose them (Python 3.14), pydantic raises KeyError and
    the tool is dropped."""
    mcp = _RecordingMcp()
    service = CustomToolService(mcp)
    definition = ToolDefinitionModel(
        name="my_tool",
        description="My tool",
        parameters=[
            ToolParameterModel(name="action", type="string"),
            ToolParameterModel(name="count", type="integer", required=False, default_value="3"),
        ],
    )

    service.register_global_tools([definition])

    hints = typing.get_type_hints(mcp.tools["my_tool"])
    assert hints["action"] is str
    assert hints["count"] is int


def _tool(*params: str) -> ToolDefinitionModel:
    return ToolDefinitionModel(name="echo", parameters=[ToolParameterModel(name=p) for p in params])


def test_registration_refreshes_only_changed_schemas_and_isolates_invalid_tools() -> None:
    mcp = _RecordingMcp()
    service = CustomToolService(mcp)
    service.register_global_tools([_tool()])
    original = mcp.tools["echo"]
    service.register_global_tools([_tool()])
    assert mcp.tools["echo"] is original

    accepted = service.register_global_tools([_tool("ctx"), ToolDefinitionModel(name="other")])
    assert accepted == ["other"]
    assert mcp.tools["echo"] is original

    service.register_global_tools([_tool("message")])
    assert typing.get_type_hints(mcp.tools["echo"])["message"] is str


def test_conflicting_project_keeps_its_local_schema_without_claiming_a_global_update() -> None:
    service = CustomToolService(_RecordingMcp(), project_scoped_tools=False)
    service._register_project_tools("A", [_tool()], "aaa")
    service._register_project_tools("B", [_tool()], "bbb")
    # REST registrations are incremental. Adding an unrelated tool must not
    # let A take over B's original signature.
    other = ToolDefinitionModel(name="other")
    assert service._register_project_tools("B", [other], "bbb") == (["other"], [])
    changed = _tool("message")
    assert service._register_project_tools("A", [changed], "AAA") == ([], [])
    assert service._project_tools["A"]["echo"] == changed
    assert service._global_tools["echo"] == _tool()

    # A rejected duplicate must not undo a successful update in the same request.
    assert service._register_project_tools("B", [changed, _tool("ctx")]) == (["echo"], ["echo"])
    assert service._global_tools["echo"] == service._project_tools["B"]["echo"] == changed
    # A now shares the served schema, so B cannot replace it unilaterally.
    assert service._register_project_tools("B", [_tool()], "bbb") == ([], [])
    assert service._global_tools["echo"] == changed
    assert service._project_tools["B"]["echo"] == _tool()


@pytest.mark.asyncio
async def test_hub_keeps_other_users_schema_until_disconnect_and_notifies_after_registration(monkeypatch) -> None:
    monkeypatch.setattr(config, "http_remote_hosted", True)
    monkeypatch.setattr(config, "transport_mode", "http")
    service = CustomToolService(_RecordingMcp())
    hub = PluginHub.__new__(PluginHub)
    registry = PluginRegistry()
    sockets = {"one": object(), "two": object()}
    for sid, user in zip(sockets, ("User", "user")):
        await registry.register(sid, "Game@home", "abc", "6000", user_id=user)
    monkeypatch.setattr(PluginHub, "_registry", registry)
    monkeypatch.setattr(PluginHub, "_connections", sockets)
    monkeypatch.setattr(PluginHub, "_lock", asyncio.Lock())
    monkeypatch.setattr(PluginHub, "_mcp", None)
    notified = []

    async def notify() -> None:
        notified.append(service._global_tools.get("echo"))

    monkeypatch.setattr("transport.plugin_hub._active_mcp_sessions", [
        SimpleNamespace(send_tool_list_changed=AsyncMock(side_effect=asyncio.TimeoutError)),
        SimpleNamespace(send_tool_list_changed=notify),
    ])
    changed = _tool("message")
    await hub._handle_register_tools(sockets["one"], RegisterToolsMessage(tools=[_tool()]))
    assert await service.get_tool_definition("abc", "echo", user_id="user") is None
    await hub._handle_register_tools(sockets["two"], RegisterToolsMessage(tools=[changed]))
    assert await service.get_tool_definition("abc", "echo", user_id="user") == changed
    project = resolve_project_id_for_unity_instance("Game@home@abc")
    assert await service.get_tool_definition(project, "echo", user_id="User") == _tool()
    invalid = _tool("ctx")
    invalid.requires_polling = True
    await hub._handle_register_tools(sockets["one"], RegisterToolsMessage(tools=[invalid]))
    assert await service.get_tool_definition(project, "echo", user_id="User") == _tool()
    sockets.pop("one")
    await registry.unregister("one")
    await hub._handle_register_tools(sockets["two"], RegisterToolsMessage(tools=[changed]))
    assert notified == [_tool(), _tool(), _tool(), changed]
