"""Tests for manage_prefabs tool."""

import asyncio
import inspect
from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from models import MCPResponse
from services.tools.manage_prefabs import manage_prefabs
from services.registry import get_registered_tools


# ── Fixture ──────────────────────────────────────────────────────────


@pytest.fixture
def mock_unity(monkeypatch):
    captured: dict[str, object] = {}

    async def fake_send(send_fn, unity_instance, tool_name, params, retry_on_reload=True):
        captured["unity_instance"] = unity_instance
        captured["tool_name"] = tool_name
        captured["params"] = params
        captured["retry_on_reload"] = retry_on_reload
        return {"success": True, "message": "ok"}

    monkeypatch.setattr(
        "services.tools.manage_prefabs.get_unity_instance_from_context",
        AsyncMock(return_value="unity-instance-1"),
    )
    monkeypatch.setattr(
        "services.tools.manage_prefabs.send_with_unity_instance",
        fake_send,
    )
    # Override writes go through send_mutation, which looks the function up in its module.
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", fake_send)
    monkeypatch.setattr(
        "services.tools.manage_prefabs.preflight",
        AsyncMock(return_value=None),
    )
    return captured


# ── component_properties ─────────────────────────────────────────────


class TestManagePrefabInstanceOverrides:
    @pytest.mark.parametrize("action", ["list_overrides", "revert_overrides", "apply_overrides"])
    def test_scene_target_is_required(self, mock_unity, action):
        result = asyncio.run(manage_prefabs(SimpleNamespace(), action=action))
        assert result["success"] is False
        assert "target" in result["message"]
        assert mock_unity == {}

    def test_list_filters_and_zero_index_reach_unity(self, mock_unity):
        result = asyncio.run(manage_prefabs(
            SimpleNamespace(), action="list_overrides", target="HUD",
            child_path="Health", component_type="RectTransform",
            property_prefix="m_Anchor", override_type="property", override_index=0,
            include_default_overrides=True,
        ))
        assert result["success"] is True
        assert mock_unity["params"] == {
            "action": "list_overrides", "target": "HUD", "childPath": "Health",
            "componentType": "RectTransform", "propertyPrefix": "m_Anchor",
            "overrideType": "property", "overrideIndex": 0, "includeDefaultOverrides": True,
        }

    @pytest.mark.parametrize("action", ["revert_overrides", "apply_overrides"])
    def test_precise_property_writes_reach_unity(self, mock_unity, action):
        result = asyncio.run(manage_prefabs(
            SimpleNamespace(), action=action, target="1234", component_type="Rigidbody",
            property_path="m_Mass", prefab_path="Assets/Player.prefab",
        ))
        assert result["success"] is True
        assert mock_unity["params"] == {
            "action": action, "target": "1234", "componentType": "Rigidbody",
            "propertyPath": "m_Mass", "prefabPath": "Assets/Player.prefab",
        }

    @pytest.mark.parametrize("kind", ["added_component", "removed_component", "added_gameobject", "removed_gameobject"])
    def test_structural_selection_reaches_unity(self, mock_unity, kind):
        asyncio.run(manage_prefabs(
            SimpleNamespace(), action="revert_overrides", target="Player",
            override_type=kind, override_index=0,
        ))
        assert mock_unity["params"]["overrideType"] == kind
        assert mock_unity["params"]["overrideIndex"] == 0

    @pytest.mark.parametrize("action", ["revert_overrides", "apply_overrides"])
    def test_prefix_cannot_accidentally_broaden_writes(self, mock_unity, action):
        result = asyncio.run(manage_prefabs(
            SimpleNamespace(), action=action, target="HUD", property_prefix="m_Anchor",
        ))
        assert result["success"] is False
        assert "property_path" in result["message"]
        assert mock_unity == {}

    @pytest.mark.parametrize("action,may_be_sent_again", [
        ("list_overrides", True), ("revert_overrides", False), ("apply_overrides", False),
    ])
    def test_writes_are_not_sent_again_after_a_lost_reply(self, mock_unity, action, may_be_sent_again):
        asyncio.run(manage_prefabs(
            SimpleNamespace(), action=action, target="Player", override_type="added_component", override_index=0,
        ))
        assert mock_unity["params"]["action"] == action
        assert mock_unity["retry_on_reload"] is may_be_sent_again

    @pytest.mark.parametrize("prefab_path", ["", "  "])
    def test_empty_apply_destination_is_rejected_before_send(self, mock_unity, prefab_path):
        result = asyncio.run(manage_prefabs(
            SimpleNamespace(), action="apply_overrides", target="Player", prefab_path=prefab_path,
        ))
        assert result["success"] is False
        assert "prefab_path" in result["message"]
        assert mock_unity == {}

    def test_negative_override_index_is_rejected_before_send(self, mock_unity):
        result = asyncio.run(manage_prefabs(
            SimpleNamespace(), action="apply_overrides", target="HUD", override_index=-1,
        ))
        assert result["success"] is False
        assert mock_unity == {}


class TestManagePrefabsComponentProperties:
    """Tests for the component_properties parameter on manage_prefabs."""

    def test_component_properties_parameter_exists(self):
        """The manage_prefabs tool should have a component_properties parameter."""
        sig = inspect.signature(manage_prefabs)
        assert "component_properties" in sig.parameters

    def test_component_properties_parameter_is_optional(self):
        """component_properties should default to None."""
        sig = inspect.signature(manage_prefabs)
        param = sig.parameters["component_properties"]
        assert param.default is None

    def test_tool_description_mentions_component_properties(self):
        """The tool description should mention component_properties."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get("description", "")
        assert "component_properties" in desc

    def test_required_params_include_modify_contents(self):
        """modify_contents should be a valid action requiring prefab_path."""
        from services.tools.manage_prefabs import REQUIRED_PARAMS
        assert "modify_contents" in REQUIRED_PARAMS
        assert "prefab_path" in REQUIRED_PARAMS["modify_contents"]


# ── delete_child ─────────────────────────────────────────────────────


class TestManagePrefabsDeleteChild:
    """Tests for the delete_child parameter on manage_prefabs."""

    def test_delete_child_parameter_exists(self):
        """The manage_prefabs tool should have a delete_child parameter."""
        sig = inspect.signature(manage_prefabs)
        assert "delete_child" in sig.parameters

    def test_delete_child_parameter_is_optional(self):
        """delete_child should default to None."""
        sig = inspect.signature(manage_prefabs)
        param = sig.parameters["delete_child"]
        assert param.default is None

    def test_tool_description_mentions_delete_child(self):
        """The tool description should mention delete_child."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get("description", "")
        assert "delete_child" in desc

    def test_delete_child_string_forwards_to_unity(self, mock_unity):
        """A single string delete_child should be forwarded as-is."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="modify_contents",
                prefab_path="Assets/Prefabs/Test.prefab",
                delete_child="Child1",
            )
        )
        assert result["success"] is True
        assert mock_unity["tool_name"] == "manage_prefabs"
        assert mock_unity["params"]["deleteChild"] == "Child1"

    def test_delete_child_list_forwards_to_unity(self, mock_unity):
        """A list of delete_child paths should be forwarded as-is."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="modify_contents",
                prefab_path="Assets/Prefabs/Test.prefab",
                delete_child=["Child1", "Child2/Grandchild"],
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["deleteChild"] == ["Child1", "Child2/Grandchild"]

    def test_delete_child_none_omitted_from_params(self, mock_unity):
        """When delete_child is None, deleteChild should not appear in params."""
        asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="modify_contents",
                prefab_path="Assets/Prefabs/Test.prefab",
            )
        )
        assert "deleteChild" not in mock_unity["params"]


# ── Prefab Stage Actions ────────────────────────────────────────────


class TestManagePrefabsStageActions:
    """Tests for open/save/close prefab stage actions on manage_prefabs."""

    def test_description_mentions_open_prefab_stage(self):
        """The tool description should mention open_prefab_stage."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get("description", "")
        assert "open_prefab_stage" in desc

    def test_description_mentions_save_prefab_stage(self):
        """The tool description should mention save_prefab_stage."""
        prefab_tool = next(
            (t for t in get_registered_tools() if t["name"] == "manage_prefabs"), None
        )
        assert prefab_tool is not None
        desc = prefab_tool.get("description") or prefab_tool.get("kwargs", {}).get("description", "")
        assert "save_prefab_stage" in desc

    def test_open_prefab_stage_forwards_prefab_path(self, mock_unity):
        """open_prefab_stage should forward prefab_path as prefabPath."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="open_prefab_stage",
                prefab_path="Assets/Prefabs/Test.prefab",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["action"] == "open_prefab_stage"
        assert mock_unity["params"]["prefabPath"] == "Assets/Prefabs/Test.prefab"
        assert mock_unity["tool_name"] == "manage_prefabs"

    def test_open_prefab_stage_requires_prefab_path(self, mock_unity):
        """open_prefab_stage should fail without prefab_path."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="open_prefab_stage",
            )
        )
        assert result["success"] is False
        assert "prefab_path" in result["message"]

    def test_save_prefab_stage_forwards_to_unity(self, mock_unity):
        """save_prefab_stage should forward to Unity."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="save_prefab_stage",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["action"] == "save_prefab_stage"
        assert mock_unity["tool_name"] == "manage_prefabs"

    def test_close_prefab_stage_forwards_to_unity(self, mock_unity):
        """close_prefab_stage should forward to Unity."""
        result = asyncio.run(
            manage_prefabs(
                SimpleNamespace(),
                action="close_prefab_stage",
            )
        )
        assert result["success"] is True
        assert mock_unity["params"]["action"] == "close_prefab_stage"
        assert mock_unity["tool_name"] == "manage_prefabs"


@pytest.fixture
def call_through_http_hub(monkeypatch):
    """Call the tool through the real PluginHub, connected to an editor that behaves as told."""
    from starlette.websockets import WebSocketState
    from transport import unity_transport
    from transport.plugin_hub import PluginHub
    from transport.plugin_registry import PluginRegistry

    monkeypatch.setattr(unity_transport, "_is_http_transport", lambda: True)
    monkeypatch.setattr(unity_transport, "_resolve_user_id_from_request", AsyncMock(return_value=None))
    monkeypatch.setattr("services.tools.manage_prefabs.get_unity_instance_from_context", AsyncMock(return_value="Demo@abc123"))
    monkeypatch.setattr("services.tools.manage_prefabs.preflight", AsyncMock(return_value=None))
    monkeypatch.setattr(PluginHub, "COMMAND_TIMEOUT", 0.05)
    for name in ("_registry", "_lock", "_loop", "_mcp"):
        monkeypatch.setattr(PluginHub, name, None)
    monkeypatch.setattr(PluginHub, "_connections", {})
    monkeypatch.setattr(PluginHub, "_pending", {})

    async def call(editor, **arguments):
        registry = PluginRegistry()
        PluginHub.configure(registry, asyncio.get_running_loop())
        await registry.register("session", "Demo", "abc123", "6000.3.20f1")
        tasks = []

        async def receive(message):
            if editor == "disconnects":
                tasks.append(asyncio.create_task(PluginHub._evict_connection("session", "test")))
            elif editor == "is reloading":
                PluginHub._pending[message["id"]]["future"].set_result(
                    {"success": False, "error": "reloading", "hint": "retry", "data": {"reason": "reloading"}})

        PluginHub._connections["session"] = SimpleNamespace(
            client_state=WebSocketState.CONNECTED, application_state=WebSocketState.CONNECTED,
            send_json=receive, close=AsyncMock(),
        )
        return await manage_prefabs(SimpleNamespace(), target="Player", **arguments)

    return lambda editor, **arguments: asyncio.run(call(editor, **arguments))


@pytest.mark.parametrize("editor", ["disconnects", "never answers"])
@pytest.mark.parametrize("action", ["apply_overrides", "revert_overrides"])
def test_lost_reply_to_a_write_does_not_suggest_a_retry(call_through_http_hub, editor, action):
    result = call_through_http_hub(editor, action=action)
    assert result["success"] is False
    assert result.get("hint") is None
    assert "may have run" in result["message"] and "list_overrides" in result["message"]


@pytest.mark.parametrize("editor, action", [
    ("disconnects", "list_overrides"), ("never answers", "list_overrides"), ("is reloading", "apply_overrides"),
])
def test_a_command_that_changed_nothing_keeps_the_retry_hint(call_through_http_hub, editor, action):
    result = call_through_http_hub(editor, action=action)
    assert result["success"] is False
    assert result["hint"] == "retry"


@pytest.mark.parametrize("error, unknown", [
    ("Connection closed before reading expected bytes", True), ("Timeout receiving Unity response", True),
    ("Could not connect to Unity", False),
])
def test_lost_reply_over_stdio(monkeypatch, error, unknown):
    send = AsyncMock(return_value=MCPResponse(success=False, error=error))
    monkeypatch.setattr("transport.unity_transport.send_with_unity_instance", send)
    monkeypatch.setattr("services.tools.manage_prefabs.get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr("services.tools.manage_prefabs.preflight", AsyncMock(return_value=None))
    result = asyncio.run(manage_prefabs(SimpleNamespace(), action="revert_overrides", target="Player"))
    assert result["success"] is False
    assert error in (result.get("message") or result.get("error"))
    assert ("may have run" in (result.get("message") or "")) is unknown


@pytest.mark.parametrize("action", ["apply_overrides", "revert_overrides"])
def test_known_override_result_does_not_wait_for_editor(mock_unity, monkeypatch, action):
    wait = AsyncMock()
    monkeypatch.setattr("services.tools.refresh_unity.wait_for_editor_ready", wait)
    result = asyncio.run(manage_prefabs(SimpleNamespace(), action=action, target="Player"))
    assert result["success"]
    wait.assert_not_awaited()


@pytest.mark.parametrize("action", ["list_overrides", "apply_overrides", "revert_overrides"])
def test_unsupported_active_only_lookup_is_not_silently_ignored(mock_unity, action):
    result = asyncio.run(manage_prefabs(
        SimpleNamespace(), action=action, target="Player", search_inactive=False,
    ))
    assert result["success"] is False
    assert "search_inactive" in result["message"]
    assert mock_unity == {}
