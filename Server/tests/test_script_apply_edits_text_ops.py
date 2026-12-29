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


# Unity counts columns in UTF-16 code units and treats \r\n as one line ending.
@pytest.mark.parametrize("text", ["", "ab", "a\nb\n", "a\r\nb\r\n", "a\rb", '"😀" x\n😀', "é\r\n\r\n😀z"])
def test_line_and_column_round_trip(text):
    for index in range(len(text) + 1):
        expected = index - 1 if text[:index].endswith("\r") and text[index:].startswith("\n") else index
        line, col = module._line_col_from_index(text, index)
        assert module._index_from_line_col(text, line, col) == expected


def test_columns_count_utf16_units():
    assert module._line_col_from_index('\n"😀" x', 5) == (2, 6)
    with pytest.raises(ValueError):
        module._index_from_line_col("😀", 1, 2)  # inside the surrogate pair


@pytest.mark.asyncio
async def test_edits_after_an_emoji_use_utf16_columns(unity):
    unity.contents = 'class A { string s = "😀"; int x; }'
    await apply([{"op": "regex_replace", "pattern": "int x", "text": "int y"}, {"op": "append", "text": "class B {}"}])

    assert [(e["startCol"], e["endCol"]) for e in unity.writes[0]] == [(28, 33), (36, 36)]
    assert written(unity) == 'class A { string s = "😀"; int y; }\nclass B {}'


@pytest.mark.asyncio
async def test_regex_that_ends_between_cr_and_lf(unity):
    unity.contents = SOURCE.replace("\n", "\r\n")
    await apply([{"op": "regex_replace", "pattern": r"int speed.*$", "text": "int speed = 9;"}])

    assert written(unity) == unity.contents.replace("speed = 5", "speed = 9")


@pytest.mark.asyncio
async def test_preview_shows_an_added_final_newline(unity):
    unity.contents = "class A {}"
    edit = {"op": "replace_range", "startLine": 1, "startCol": 11, "endLine": 1, "endCol": 11, "text": "\n"}

    assert (await apply([edit], {"preview": True}))["data"]["diff"]


@pytest.mark.asyncio
async def test_regex_that_starts_between_cr_and_lf_keeps_the_line_break(unity):
    unity.contents = "// keep\r\n    int speed = 5;\r\n"
    await apply([{"op": "regex_replace", "pattern": r"\n(?=    int speed)", "text": ""}])

    # Only the \n was matched. Without the \r, the declaration would become part of the comment.
    assert written(unity) == "// keep\r    int speed = 5;\r\n"


@pytest.mark.asyncio
@pytest.mark.parametrize("contents", ["x\n", "x"])
@pytest.mark.parametrize("structured", [[], [{"op": "delete_method", "methodName": "Update"}]])
async def test_appends_keep_their_order(unity, contents, structured):
    unity.contents = contents
    await apply([{"op": "append", "text": "A"}, {"op": "append", "text": "B\n"}, {"op": "append", "text": "C\n"}, *structured])

    assert module._apply_spans(contents, unity.writes[0]) == "x\nA\nB\nC\n"


@pytest.mark.asyncio
@pytest.mark.parametrize("structured", [[], [{"op": "delete_method", "methodName": "Update"}]])
async def test_regex_that_captures_the_cr_does_not_double_it(unity, structured):
    unity.contents = "    int speed = 5;\r\n"
    await apply([{"op": "regex_replace", "pattern": r"(int speed.*)$", "text": "$1"}, *structured])

    assert module._apply_spans(unity.contents, unity.writes[0]) == "    int speed = 5;\r\n"


@pytest.mark.asyncio
@pytest.mark.parametrize("contents", ["x\n", "x"])
@pytest.mark.parametrize("structured", [[], [{"op": "delete_method", "methodName": "Update"}]])
async def test_append_after_an_empty_edit_at_the_end(unity, contents, structured):
    unity.contents = contents
    line, col = module._line_col_from_index(contents, len(contents))
    empty = {"op": "replace_range", "startLine": line, "startCol": col, "endLine": line, "endCol": col, "text": ""}
    await apply([empty, {"op": "append", "text": "A"}, *structured])

    assert module._apply_spans(contents, unity.writes[0]) == "x\nA"
