"""Tests for script_apply_edits.py local helper functions.

Focuses on script_apply_edits, _find_best_closing_brace_match,
and _is_in_string_context — especially around C# string variants
(verbatim, interpolated, raw) that can fool brace/anchor matching.
"""
import re
from unittest.mock import AsyncMock

import pytest

from models import MCPResponse
from services.tools import script_apply_edits as module
from services.tools.script_apply_edits import (
    _find_best_closing_brace_match,
    _find_best_anchor_match,
    _is_in_string_context,
)


# ── _is_in_string_context ────────────────────────────────────────────

class TestIsInStringContext:
    def test_plain_code_not_in_string(self):
        text = 'int x = 42;'
        assert not _is_in_string_context(text, 4)

    def test_inside_regular_string(self):
        text = 'string s = "hello world";'
        # Position inside "hello world"
        pos = text.index("hello")
        assert _is_in_string_context(text, pos)

    def test_inside_verbatim_string(self):
        text = 'string s = @"C:\\Users\\file";'
        pos = text.index("C:")
        assert _is_in_string_context(text, pos)

    def test_inside_interpolated_string(self):
        text = 'string s = $"Value: {x}";'
        # The "Value" part is inside the string
        pos = text.index("Value")
        assert _is_in_string_context(text, pos)

    def test_interpolation_hole_is_not_string(self):
        text = 'string s = $"Value: {x}";'
        # The x inside {x} is in an interpolation hole — it's code, not string
        brace_pos = text.index("{x}") + 1  # the 'x'
        assert not _is_in_string_context(text, brace_pos)

    def test_inside_single_line_comment(self):
        text = 'int x = 1; // this is a comment'
        pos = text.index("this")
        assert _is_in_string_context(text, pos)

    def test_inside_multi_line_comment(self):
        text = 'int x = 1; /* block { } */ int y = 2;'
        pos = text.index("block")
        assert _is_in_string_context(text, pos)

    def test_after_comment_is_code(self):
        text = '// comment\nint x = 1;'
        pos = text.index("int")
        assert not _is_in_string_context(text, pos)

    def test_verbatim_string_doubled_quotes(self):
        text = 'string s = @"He said ""hello""";'
        # The whole thing is one string ending at the final ";
        pos = text.index("hello")
        assert _is_in_string_context(text, pos)

    def test_interpolated_verbatim_combined(self):
        text = 'string s = $@"Path: {dir}\\file";'
        # "Path" is inside the string
        pos = text.index("Path")
        assert _is_in_string_context(text, pos)

    def test_raw_string_literal(self):
        text = 'string s = """\n{ }\n""";'
        pos = text.index("{ }")
        assert _is_in_string_context(text, pos)

    def test_interpolated_raw_string_content(self):
        text = 'string s = $"""\n    Hello {name}\n    """;'
        # "Hello" is string content (non-code)
        pos = text.index("Hello")
        assert _is_in_string_context(text, pos)

    def test_interpolated_raw_string_hole_is_code(self):
        text = 'string s = $"""\n    Hello {name}\n    """;'
        # "name" inside {name} is in an interpolation hole — code
        pos = text.index("name")
        assert not _is_in_string_context(text, pos)

    def test_multi_dollar_raw_string_content(self):
        text = 'string s = $$"""\n    {literal} {{interp}}\n    """;'
        # {literal} has only 1 brace — it's literal string content
        pos = text.index("literal")
        assert _is_in_string_context(text, pos)

    def test_multi_dollar_raw_string_hole_is_code(self):
        text = 'string s = $$"""\n    {literal} {{interp}}\n    """;'
        # {{interp}} has 2 braces matching $$ — it's an interpolation hole
        pos = text.index("interp")
        assert not _is_in_string_context(text, pos)

    def test_interpolated_raw_string_closing(self):
        text = 'string s = $"""\n    body\n    """; int x = 1;'
        # "x" after the closing """ is code
        pos = text.index("x = 1")
        assert not _is_in_string_context(text, pos)


# ── _find_best_closing_brace_match ───────────────────────────────────

class TestFindBestClosingBraceMatch:
    def test_skips_braces_in_interpolated_strings(self):
        """Braces inside $"...{x}..." should not be scored as class-end."""
        code = (
            'public class Foo {\n'
            '    void M() {\n'
            '        string s = $"Score: {score}";\n'
            '    }\n'
            '}\n'
        )
        pattern = r'^\s*}\s*$'
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        # There should be matches for the method close and class close
        assert len(matches) >= 1
        best = _find_best_closing_brace_match(matches, code)
        # The best match should be the class-closing brace, not one inside a string
        assert best is not None
        line_num = code[:best.start()].count('\n')
        # Class close is the last "}" line
        assert line_num == 4  # 0-indexed, line 5 is "}"

    def test_skips_braces_in_verbatim_strings(self):
        """@"{ }" should not confuse the scorer."""
        code = (
            'public class Foo {\n'
            '    string s = @"{ }";\n'
            '}\n'
        )
        pattern = r'^\s*}\s*$'
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None

    def test_prefers_class_brace_over_method_brace(self):
        """Should pick class-closing } (depth 1) over method-closing } (depth 2)."""
        code = (
            'public class Foo : MonoBehaviour\n'
            '{\n'
            '    private int score = 42;\n'
            '\n'
            '    void Start()\n'
            '    {\n'
            '        Debug.Log($"Score: {score}");\n'
            '    }\n'
            '\n'
            '    void OnGUI()\n'
            '    {\n'
            '        GUI.Label(new Rect(10, 10, 200, 20), $"Score: {score}");\n'
            '    }\n'
            '}\n'
        )
        pattern = r'^\s*}\s*$'
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        # Should have 3 matches: Start close, OnGUI close, class close
        assert len(matches) == 3
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None
        best_line = code[:best.start()].count('\n')
        # Class close is the last "}" — line 13 (0-indexed)
        assert best_line == 13

    def test_skips_braces_in_interpolated_raw_strings(self):
        """$\"\"\"{x}\"\"\" braces should not confuse the scorer."""
        code = (
            'public class Foo {\n'
            '    string s = $"""\n'
            '        { literal }\n'
            '        {interp}\n'
            '        """;\n'
            '}\n'
        )
        pattern = r'^\s*}\s*$'
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None
        best_line = code[:best.start()].count('\n')
        assert best_line == 5  # class-closing brace

    def test_closing_brace_scorer_with_interpolated_code(self):
        """Realistic C# with multiple $"" strings should still find class-end."""
        code = (
            'using UnityEngine;\n'
            'public class HUD : MonoBehaviour {\n'
            '    void OnGUI() {\n'
            '        Debug.Log($"Score: {score}");\n'
            '        Debug.Log($@"Path: {path}\\save");\n'
            '    }\n'
            '}\n'
        )
        pattern = r'^\s*}\s*$'
        matches = list(re.finditer(pattern, code, re.MULTILINE))
        best = _find_best_closing_brace_match(matches, code)
        assert best is not None
        # Should pick the class-closing brace (last one)
        best_line = code[:best.start()].count('\n')
        assert best_line == 6  # 0-indexed


# ── _find_best_anchor_match with string-aware filtering ──────────────

class TestAnchorMatchFiltering:
    def test_anchor_skips_braces_in_interpolated_strings(self):
        """$"...{x}..." brace should not be picked as anchor match."""
        code = (
            'class Foo {\n'
            '    string s = $"val: {x}";\n'
            '    void M() { }\n'
            '}\n'
        )
        # Pattern looking for closing brace at end of line
        pattern = r'^\s*}\s*$'
        flags = re.MULTILINE
        match = _find_best_anchor_match(pattern, code, flags, prefer_last=True)
        assert match is not None
        # Should match the class-closing brace, not anything inside the string
        best_line = code[:match.start()].count('\n')
        assert best_line == 3  # 0-indexed, class close

    def test_anchor_skips_braces_in_verbatim_strings(self):
        """@"{ }" should not confuse anchor matching."""
        code = (
            'class Foo {\n'
            '    string s = @"{ }";\n'
            '}\n'
        )
        pattern = r'^\s*}\s*$'
        flags = re.MULTILINE
        match = _find_best_anchor_match(pattern, code, flags, prefer_last=True)
        assert match is not None


# Exercise the public handler. Assert the requests, not a second implementation
# of Unity's span application algorithm.
SOURCE = 'class A { string s = $"😀"; int x; }\r\n'
REGEX = {"op": "regex_replace", "pattern": r"int (x)"}
APPEND = {"op": "append", "text": "// end"}
METHOD = {"op": "delete_method", "methodName": "Run"}


@pytest.fixture
def unity(monkeypatch: pytest.MonkeyPatch) -> tuple[AsyncMock, AsyncMock]:
    read = AsyncMock(return_value={"success": True, "data": {"contents": SOURCE}})
    write = AsyncMock(return_value={"success": True})
    monkeypatch.setattr(module, "get_unity_instance_from_context", AsyncMock(return_value="Game@abc"))
    monkeypatch.setattr(module, "send_with_unity_instance", read)
    monkeypatch.setattr(module, "send_mutation", write)
    return read, write


async def apply(edits: list[dict], **options: object) -> dict:
    return await module.script_apply_edits(AsyncMock(), "A", "Assets", edits, options)


@pytest.mark.asyncio
@pytest.mark.parametrize("name,path,expected_dir", [
    ("", "Assets/Menu.cs/Menu.cs", "Assets/Menu.cs/"),
    ("Menu", "Assets/Menu.CS/Menu.cs", "Assets/Menu.CS/"),
    ("Menu.CS", "Assets/UI", "Assets/UI"),
    ("Menu", "Assets/Common.cs", "Assets/Common.cs/"),
    ("Menu", "Assets/UI/Menu.cs", "Assets/UI"),
])
async def test_script_edit_keeps_the_requested_parent(
    unity: tuple[AsyncMock, AsyncMock], name: str, path: str, expected_dir: str
) -> None:
    read, write = unity
    await module.script_apply_edits(AsyncMock(), name, path, [APPEND])
    for request in (read, write):
        params = request.await_args.args[3]
        assert (params["name"], params["path"]) == ("Menu", expected_dir)


@pytest.mark.asyncio
@pytest.mark.parametrize("alias", ["replacement", "text", "insert", "content"])
async def test_regex_alias_and_utf16_position(unity: tuple[AsyncMock, AsyncMock], alias: str) -> None:
    _, write = unity
    await apply([{**REGEX, alias: "float $1"}], preview="false")
    assert write.await_args.args[3]["edits"] == [
        {"startLine": 1, "startCol": 29, "endLine": 1, "endCol": 34, "newText": "float x"}]


@pytest.mark.asyncio
async def test_range_and_ordered_insertions(unity: tuple[AsyncMock, AsyncMock]) -> None:
    _, write = unity
    await apply([{"op": "prepend", "text": "// top\n"},
                 {"op": "replace_range", "startLine": 1, "startCol": 29,
                  "endLine": 1, "endCol": 32, "replacement": "float"},
                 {"op": "append", "text": ""}, APPEND, APPEND])
    params = write.await_args.args[3]
    assert params["options"]["applyMode"] == "atomic"
    assert params["edits"] == [
        {"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": "// top\n"},
        {"startLine": 1, "startCol": 29, "endLine": 1, "endCol": 32, "newText": "float"},
        {"startLine": 2, "startCol": 1, "endLine": 2, "endCol": 1, "newText": "// end\n// end"}]


@pytest.mark.asyncio
@pytest.mark.parametrize(("pattern", "replacement", "expected"), [
    (r"\n", "", "\r"), (r"\r", "x\n", "x\n\n"), (r"(?<=\r)(?=\n)", "\r", "\r\r\n"),
])
async def test_regex_preserves_unmatched_crlf_parts(
    unity: tuple[AsyncMock, AsyncMock], pattern: str, replacement: str, expected: str,
) -> None:
    _, write = unity
    await apply([{"op": "regex_replace", "pattern": pattern, "replacement": replacement}, METHOD])
    text, structured = [call.args[3] for call in write.await_args_list]
    assert text["edits"] == [
        {"startLine": 1, "startCol": 37, "endLine": 2, "endCol": 1, "newText": expected}]
    assert structured["action"] == "edit"


@pytest.mark.asyncio
async def test_prepend_stays_first_in_empty_file(unity: tuple[AsyncMock, AsyncMock]) -> None:
    read, write = unity
    read.return_value = {"success": True, "data": {"contents": ""}}
    header = {"op": "prepend", "text": "using System;\n"}
    body = {"op": "append", "text": "class A {}\n"}
    for edits in ([body, header], [header, body], [{**body, "op": "prepend"}, header]):
        write.reset_mock()
        await apply(edits)
        assert write.await_args.args[3]["edits"] == [
            {"startLine": 1, "startCol": 1, "endLine": 1, "endCol": 1, "newText": "using System;\nclass A {}\n"}]


@pytest.mark.asyncio
async def test_preview_uses_only_read_actions_and_shows_final_newline(unity: tuple[AsyncMock, AsyncMock]) -> None:
    read, write = unity
    source = "class A {\fint x;}"  # A form feed is not a physical line break in Unity.
    read.side_effect = [{"success": True, "data": {"contents": source}},
                        {"success": True, "data": {"contents": source + "\n"}}]
    result = await apply([{"op": "append", "text": ""}], preview="true")
    assert [call.args[3]["action"] for call in read.await_args_list] == ["read", "preview_text_edits"]
    assert result["data"]["diff"].endswith(f"-{source}\n\\ No newline at end of file\n+{source}\n")
    write.assert_not_awaited()


@pytest.mark.asyncio
async def test_old_editor_never_falls_back_to_apply(unity: tuple[AsyncMock, AsyncMock]) -> None:
    read, write = unity
    read.side_effect = [read.return_value, {"success": False, "error": "Unknown action: 'preview_text_edits'"}]
    result = await apply([APPEND], preview=True)
    assert result["code"] == "preview_unsupported"
    write.assert_not_awaited()


@pytest.mark.asyncio
@pytest.mark.parametrize(("edits", "preview"), [
    ([], True), ([METHOD], True), ([APPEND, METHOD], True), ([APPEND], "ture"),
    ([REGEX], False), ([{"op": "replace_range", "startLine": 1, "text": "x"}], False),
    ([{"op": "anchor_insert", "anchor": "int x;"}], False),
    ([APPEND, {"op": "anchor_insert", "anchor": "int x;", "text": ""}], False),
    ([APPEND, {**REGEX, "pattern": "missing", "text": ""}], False),
    ([{**REGEX, "pattern": "missing", "text": ""}, METHOD], False),
])
async def test_invalid_batch_never_writes(
    unity: tuple[AsyncMock, AsyncMock], edits: list[dict], preview: bool | str,
) -> None:
    _, write = unity
    assert not (await apply(edits, preview=preview))["success"]
    write.assert_not_awaited()


@pytest.mark.asyncio
async def test_empty_text_does_not_mask_anchor_replacement(unity: tuple[AsyncMock, AsyncMock]) -> None:
    _, write = unity
    anchors = [{"op": "anchor_insert", "anchor": "int x", "replacement": "// field"},
               {"op": "anchor_replace", "anchor": "int x", "replacement": "float x"}]
    await apply([APPEND] + [dict(edit, text="") for edit in anchors])
    assert write.await_args.args[3]["edits"] == anchors


@pytest.mark.asyncio
async def test_lost_reply_cannot_verify_by_unrelated_save(unity: tuple[AsyncMock, AsyncMock]) -> None:
    _, write = unity
    write.return_value = MCPResponse(success=False, error="disconnected")
    result = await apply([APPEND, METHOD])
    assert not result["success"] and result["error"] == "disconnected"
    write.assert_awaited_once()
    assert not write.await_args.kwargs.get("verify_after_disconnect")


@pytest.mark.asyncio
async def test_append_after_eof_insertion_keeps_declaration(unity: tuple[AsyncMock, AsyncMock]) -> None:
    _, write = unity
    await apply([{"op": "regex_replace", "pattern": r"\Z", "text": "", "replacement": "class D {}"}, APPEND])
    assert write.await_args.args[3]["edits"] == [
        {"startLine": 2, "startCol": 1, "endLine": 2, "endCol": 1, "newText": "class D {}\n// end"}]


@pytest.mark.asyncio
async def test_lsp_new_text_survives_empty_text_alias(unity: tuple[AsyncMock, AsyncMock]) -> None:
    _, write = unity
    await apply([{"range": {"start": {"line": 0, "character": 28}, "end": {"line": 0, "character": 31}},
                  "text": "", "newText": "float"}])
    assert write.await_args.args[3]["edits"] == [
        {"startLine": 1, "startCol": 29, "endLine": 1, "endCol": 32, "newText": "float"}]
