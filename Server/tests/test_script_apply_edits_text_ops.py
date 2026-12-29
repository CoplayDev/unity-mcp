"""Tests for batches of text ops in script_apply_edits."""

from types import SimpleNamespace
from unittest.mock import AsyncMock

import pytest

from services.tools import script_apply_edits as module

SOURCE = "using UnityEngine;\npublic class A\n{\n    int speed = 5;\n}\n"
PATTERN = r"speed = (\d+)"


@pytest.fixture
def unity(monkeypatch):
    """Serve `contents` as the script and record what would be written to it."""
    state = SimpleNamespace(contents=SOURCE, writes=[])

    async def send(command, params, **kwargs):
        return {"success": True, "data": {"contents": state.contents}}

    async def mutate(ctx, instance, command, params, **kwargs):
        state.writes.append(params["edits"])
        return {"success": True}

    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value=None))
    monkeypatch.setattr(module, "async_send_command_with_retry", send)
    monkeypatch.setattr(module, "send_mutation", mutate)
    return state


async def apply(edits, options=None):
    return await module.script_apply_edits(AsyncMock(), "A", "Assets", edits, options)


def written(unity):
    """The script after the recorded write."""
    assert len(unity.writes) == 1
    return module._apply_spans(unity.contents, unity.writes[0])


@pytest.mark.asyncio
@pytest.mark.parametrize("field", ["replacement", "text", "insert", "content"])
async def test_regex_replace_uses_every_text_field(unity, field):
    response = await apply([{"op": "regex_replace", "pattern": PATTERN, field: "speed = 1$1"}])

    assert response["success"]
    assert written(unity) == SOURCE.replace("speed = 5", "speed = 15")


@pytest.mark.asyncio
async def test_replace_range_uses_replacement(unity):
    edit = {"op": "replace_range", "startLine": 4, "startCol": 5, "endLine": 4, "endCol": 8}
    await apply([{**edit, "replacement": "float"}])

    assert written(unity) == SOURCE.replace("int", "float")


@pytest.mark.asyncio
async def test_regex_delete_still_deletes(unity):
    await apply([{"op": "regex_delete", "pattern": r"    int speed.*\n"}])

    assert written(unity) == SOURCE.replace("    int speed = 5;\n", "")


@pytest.mark.asyncio
@pytest.mark.parametrize("contents", [SOURCE, SOURCE.rstrip("\n")])
async def test_prepend_and_append_without_other_ops(unity, contents):
    unity.contents = contents
    response = await apply([{"op": "prepend", "text": "// top\n"}, {"op": "append", "text": "// end\n"}])

    assert response["success"]
    assert written(unity) == f"// top\n{SOURCE}// end\n"


@pytest.mark.asyncio
@pytest.mark.parametrize("preview", [True, "true"])
async def test_preview_returns_a_diff_and_writes_nothing(unity, preview):
    response = await apply(
        [{"op": "regex_replace", "pattern": PATTERN, "replacement": "speed = 9"}, {"op": "append", "text": "// end\n"}],
        {"preview": preview},
    )

    assert response["success"]
    assert unity.writes == []
    diff = response["data"]["diff"].split("\n")
    assert [line for line in diff if line[:1] in "+-" and line[:3] not in ("+++", "---")] == [
        "-    int speed = 5;", "+    int speed = 9;", "+// end"]


@pytest.mark.asyncio
async def test_preview_false_writes(unity):
    await apply([{"op": "append", "text": "// end\n"}], {"preview": "false"})

    assert len(unity.writes) == 1


@pytest.mark.asyncio
@pytest.mark.parametrize("text_ops", [[], [{"op": "append", "text": "// end\n"}]])
async def test_preview_of_structured_ops_is_refused(unity, text_ops):
    delete = {"op": "delete_method", "methodName": "Update"}
    response = await apply([*text_ops, delete], {"preview": True})

    assert response["code"] == "preview_unsupported"
    assert unity.writes == []


@pytest.mark.asyncio
async def test_preview_reports_edits_unity_would_refuse(unity):
    edit = {"op": "replace_range", "startCol": 1, "endCol": 1, "text": ""}
    outside = await apply([{**edit, "startLine": 99, "endLine": 99}], {"preview": True})
    overlap = await apply([{**edit, "startLine": 1, "endLine": 3}, {**edit, "startLine": 2, "endLine": 4}], {"preview": True})

    assert not outside["success"] and "out of range" in outside["message"]
    assert not overlap["success"] and "overlap" in overlap["message"]
