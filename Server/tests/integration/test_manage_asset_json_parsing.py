"""Check how manage_asset handles properties at the Unity transport boundary."""
import json
from copy import deepcopy
from unittest.mock import AsyncMock

import pytest

from .test_helpers import DummyContext
from services.tools.manage_asset import manage_asset


MATERIAL = {
    "shader": "Universal Render Pipeline/Lit",
    "color": [0, 0, 1, 1],
    "texture": {"name": "_MainTex", "path": "Assets/Textures/Test.png"},
}


@pytest.mark.asyncio
@pytest.mark.parametrize(
    "properties, expected",
    [(json.dumps(MATERIAL), MATERIAL), (deepcopy(MATERIAL), MATERIAL), ("{}", {}), (None, None)],
    ids=["json", "dict", "empty-object", "omitted"],
)
async def test_create_forwards_normalized_properties(monkeypatch, properties, expected) -> None:
    send = AsyncMock(return_value={"success": True, "message": "Asset created"})
    monkeypatch.setattr("services.tools.manage_asset.async_send_command_with_retry", send)

    result = await manage_asset(
        ctx=DummyContext(), action="create", path="Assets/Test.mat",
        asset_type="Material", properties=properties,
    )

    assert result == send.return_value
    params = send.await_args.args[1]
    if expected is None:
        assert "properties" not in params
    else:
        assert params["properties"] == expected


@pytest.mark.asyncio
@pytest.mark.parametrize("properties", ['{"invalid": json}', "not json", "[]"])
async def test_invalid_properties_never_reach_unity(monkeypatch, properties) -> None:
    send = AsyncMock()
    monkeypatch.setattr("services.tools.manage_asset.async_send_command_with_retry", send)

    result = await manage_asset(
        ctx=DummyContext(), action="create", path="Assets/Test.mat",
        asset_type="Material", properties=properties,
    )

    assert result["success"] is False
    assert "properties must be" in result["message"]
    send.assert_not_awaited()
