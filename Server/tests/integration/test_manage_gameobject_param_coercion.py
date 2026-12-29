from unittest.mock import AsyncMock

import pytest

from .test_helpers import DummyContext
import services.tools.manage_gameobject as manage_go_mod


@pytest.fixture
def unity_send(monkeypatch):
    send = AsyncMock(return_value={"success": True, "data": {}})
    monkeypatch.setattr(manage_go_mod, "async_send_command_with_retry", send)
    return send


@pytest.mark.asyncio
async def test_create_forwards_parsed_component_properties(unity_send):
    result = await manage_go_mod.manage_gameobject(
        ctx=DummyContext(),
        action="create",
        name="TestObject",
        component_properties='{"MeshRenderer": {"material": "Assets/Materials/BlueMaterial.mat"}}',
    )

    assert result["success"] is True
    assert unity_send.await_args.args[1]["componentProperties"] == {
        "MeshRenderer": {"material": "Assets/Materials/BlueMaterial.mat"}
    }


@pytest.mark.asyncio
async def test_manage_gameobject_boolean_coercion(unity_send):
    resp = await manage_go_mod.manage_gameobject(
        ctx=DummyContext(),
        action="modify",
        target="Player",
        set_active="true",
    )

    assert resp.get("success") is True
    params = unity_send.await_args.args[1]
    assert params["action"] == "modify"
    assert params["target"] == "Player"
    assert params["setActive"] is True


@pytest.mark.asyncio
async def test_manage_gameobject_create_with_tag(unity_send):
    resp = await manage_go_mod.manage_gameobject(
        ctx=DummyContext(),
        action="create",
        name="TestObject",
        tag="Player",
        position=[1.0, 2.0, 3.0],
    )

    assert resp.get("success") is True
    params = unity_send.await_args.args[1]
    assert params["action"] == "create"
    assert params["name"] == "TestObject"
    assert params["tag"] == "Player"
    assert params["position"] == [1.0, 2.0, 3.0]
