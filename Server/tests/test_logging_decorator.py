"""Unit tests for core.logging_decorator lazy INFO status and DEBUG structured summaries."""

from __future__ import annotations

import asyncio
from collections.abc import Iterator, Mapping
from dataclasses import dataclass
from enum import Enum, IntEnum
import inspect
import json
import logging
from pathlib import Path
from typing import Any

from pydantic import BaseModel, ConfigDict
import pytest

from core.logging_decorator import (
    _MAX_CONTAINERS,
    _MAX_DEPTH,
    _MAX_ERROR_LENGTH,
    _MAX_ITEMS,
    _MAX_KEYS,
    _MAX_STR_LENGTH,
    log_execution,
    logger as decorator_logger,
)
from models.models import MCPResponse
from services.resources import _serialize_pydantic

LOGGER_NAME = "mcp-for-unity-server"


class _ProbeObject:
    """Object that counts __repr__ and __str__ calls to verify lazy logging."""

    def __init__(self) -> None:
        self.repr_calls = 0
        self.str_calls = 0

    def __repr__(self) -> str:
        self.repr_calls += 1
        return "SHOULD_NOT_BE_REPRED"

    def __str__(self) -> str:
        self.str_calls += 1
        return "SHOULD_NOT_BE_STRD"


class _ProbeError(RuntimeError):
    """Exception whose __str__ counts evaluations."""

    def __init__(self, message: str) -> None:
        super().__init__(message)
        self.message = message
        self.str_calls = 0

    def __str__(self) -> str:
        self.str_calls += 1
        return self.message


class _UntouchedMapping(Mapping[str, Any]):
    """Mapping that raises if iterated or indexed, proving INFO skips payload traversal."""

    def __getitem__(self, key: str) -> Any:
        raise AssertionError("Mapping should not be indexed")

    def __iter__(self) -> Iterator[str]:
        raise AssertionError("Mapping should not be iterated")

    def __len__(self) -> int:
        return 3


class _NoDumpModel(MCPResponse):
    """Pydantic model that fails if model_dump() is invoked during logging."""

    def model_dump(self, *args: Any, **kwargs: Any) -> dict[str, Any]:
        raise AssertionError("model_dump() must not be called by logging decorator")


class _ExtraAllowedModel(BaseModel):
    model_config = ConfigDict(extra="allow")
    name: str


class _Color(Enum):
    RED = "red"


class _Mode(IntEnum):
    FAST = 1


class _StrChoice(str, Enum):
    ALPHA = "alpha"


class _TextContent(BaseModel):
    """Pydantic model matching mcp.types.TextContent shape."""

    type: str = "text"
    text: str
    annotations: Any = None
    meta: dict[str, Any] | None = None


class _ImageContent(BaseModel):
    """Pydantic model matching mcp.types.ImageContent shape."""

    type: str = "image"
    data: str
    mimeType: str
    annotations: Any = None
    meta: dict[str, Any] | None = None


class _ToolResult(BaseModel):
    """Pydantic model matching fastmcp ToolResult shape."""

    content: list[Any]
    structured_content: dict[str, Any] | None = None
    meta: dict[str, Any] | None = None


class _BrokenGetDict(dict):
    """dict subclass whose get() raises to verify status extraction never breaks return."""

    def get(self, key: Any, default: Any = None) -> Any:
        raise RuntimeError("get() failed")


class _BrokenSuccessModel(BaseModel):
    """Pydantic model whose success property raises during status inspection."""

    name: str = "broken"

    @property
    def success(self) -> bool:
        raise RuntimeError("success property failed")


class _UnprintableError(ValueError):
    """Exception whose __str__ raises to verify original exception is preserved."""

    def __str__(self) -> str:
        raise RuntimeError("__str__ failed")


class _CircularModel(BaseModel):
    name: str
    other: Any = None


@dataclass
class _Node:
    label: str
    child: Any = None


@dataclass
class _WideDataclass:
    f0: int = 0
    f1: int = 1
    f2: int = 2
    f3: int = 3
    f4: int = 4
    f5: int = 5
    f6: int = 6
    f7: int = 7
    f8: int = 8
    f9: int = 9
    f10: int = 10
    f11: int = 11


def _extract_debug_json(records: list[logging.LogRecord], marker: str) -> Any:
    matching = [
        r.getMessage()
        for r in records
        if r.levelno == logging.DEBUG and marker in r.getMessage()
    ]
    assert len(matching) == 1, f"Expected 1 DEBUG record with {marker!r}, got {matching}"
    msg = matching[0]
    assert "\n" not in msg, f"DEBUG summary must stay single-line: {msg!r}"
    payload = msg.split(marker, 1)[1]
    return json.loads(payload)


class TestInfoLevelCallStatusOnly:
    """INFO level logs only call status and never expands args, kwargs, or results."""

    def test_info_skips_payload_expansion_sync(self, caplog):
        probe_arg = _ProbeObject()
        probe_kwarg = _ProbeObject()
        probe_result = _ProbeObject()
        large_script = "using UnityEngine;\n" * 4000
        huge_b64 = "iVBORw0KGgo" + ("A" * 100_000)
        expected_return = {
            "success": True,
            "data": {
                "contents": large_script,
                "imageBase64": huge_b64,
                "probe": probe_result,
            },
        }

        @log_execution("manage_script", "Tool")
        def tool_fn(ctx, *, contents: str, probe: Any) -> dict[str, Any]:
            return expected_return

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            result = tool_fn(probe_arg, contents=large_script, probe=probe_kwarg)

        assert result is expected_return
        assert probe_arg.repr_calls == 0 and probe_arg.str_calls == 0
        assert probe_kwarg.repr_calls == 0 and probe_kwarg.str_calls == 0
        assert probe_result.repr_calls == 0 and probe_result.str_calls == 0

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        assert len(records) == 2
        assert all(r.levelno == logging.INFO for r in records)
        assert records[0].getMessage() == "Tool 'manage_script' called"
        assert records[1].getMessage().startswith(
            "Tool 'manage_script' returned (status=success, duration_ms="
        )
        assert "UnityEngine" not in caplog.text
        assert "iVBORw0KGgo" not in caplog.text
        assert "SHOULD_NOT_BE" not in caplog.text

    def test_info_status_error_for_failed_dict_and_mcp_response(self, caplog):
        @log_execution("failing_dict_tool", "Tool")
        def dict_err() -> dict[str, Any]:
            return {"success": False, "error": "secret payload " + ("X" * 5000)}

        @log_execution("failing_model_tool", "Tool")
        async def model_err() -> MCPResponse:
            return _NoDumpModel(success=False, error="something went wrong")

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            dict_err()
            asyncio.run(model_err())

        messages = [r.getMessage() for r in caplog.records if r.name == LOGGER_NAME]
        assert any(
            m.startswith("Tool 'failing_dict_tool' returned (status=error, duration_ms=")
            for m in messages
        )
        assert any(
            m.startswith("Tool 'failing_model_tool' returned (status=error, duration_ms=")
            for m in messages
        )
        assert "secret payload" not in caplog.text

    def test_info_omits_status_for_tool_result_and_serialized_resource(self, caplog):
        huge_b64 = "iVBORw0KGgo" + ("B" * 80_000)
        tool_result = _ToolResult(
            content=[
                _TextContent(type="text", text='{"success":true}'),
                _ImageContent(type="image", data=huge_b64, mimeType="image/png"),
            ]
        )

        @log_execution("manage_camera", "Tool")
        async def screenshot_tool() -> _ToolResult:
            return tool_result

        @log_execution("editor_state", "Resource")
        @_serialize_pydantic
        async def resource_fn() -> MCPResponse:
            return MCPResponse(
                success=True,
                data={"scene": [{"name": f"Obj{i}"} for i in range(500)]},
            )

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            res_img = asyncio.run(screenshot_tool())
            res_str = asyncio.run(resource_fn())

        assert res_img is tool_result
        assert isinstance(res_str, str)
        messages = [r.getMessage() for r in caplog.records if r.name == LOGGER_NAME]
        assert any(
            m.startswith("Tool 'manage_camera' returned (duration_ms=")
            for m in messages
        )
        assert any(
            m.startswith("Resource 'editor_state' returned (duration_ms=")
            for m in messages
        )
        assert "iVBORw0KGgo" not in caplog.text
        assert "Obj499" not in caplog.text

    def test_info_does_not_iterate_custom_mapping(self, caplog):
        untouched = _UntouchedMapping()

        @log_execution("mapping_tool", "Tool")
        def fn(arg: Any) -> Any:
            return untouched

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            assert fn(untouched) is untouched

    def test_info_status_extraction_failure_preserves_return_value(self, caplog):
        broken_dict = _BrokenGetDict(a=1)
        broken_model = _BrokenSuccessModel()

        @log_execution("broken_dict_tool", "Tool")
        def return_dict() -> dict[str, Any]:
            return broken_dict

        @log_execution("broken_model_tool", "Tool")
        async def return_model() -> BaseModel:
            return broken_model

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            assert return_dict() is broken_dict
            assert asyncio.run(return_model()) is broken_model

        messages = [r.getMessage() for r in caplog.records if r.name == LOGGER_NAME]
        assert any(
            m.startswith("Tool 'broken_dict_tool' returned (duration_ms=")
            for m in messages
        )
        assert any(
            m.startswith("Tool 'broken_model_tool' returned (duration_ms=")
            for m in messages
        )


class TestDisabledLoggerZeroEvaluation:
    """When logger is disabled or above INFO, nothing is evaluated or formatted."""

    def test_warning_level_never_evaluates_args_result_or_exception(self, caplog):
        probe_arg = _ProbeObject()
        probe_result = _ProbeObject()
        probe_exc = _ProbeError("expensive error message")

        @log_execution("quiet_tool", "Tool")
        def ok_fn(x: Any) -> Any:
            return probe_result

        @log_execution("quiet_err_tool", "Tool")
        async def err_fn(x: Any) -> Any:
            raise probe_exc

        with caplog.at_level(logging.WARNING, logger=LOGGER_NAME):
            assert ok_fn(probe_arg) is probe_result
            with pytest.raises(_ProbeError) as exc_info:
                asyncio.run(err_fn(probe_arg))

        assert exc_info.value is probe_exc
        assert probe_arg.repr_calls == 0 and probe_arg.str_calls == 0
        assert probe_result.repr_calls == 0 and probe_result.str_calls == 0
        assert probe_exc.str_calls == 0
        assert [r for r in caplog.records if r.name == LOGGER_NAME] == []

    def test_logger_disabled_flag_skips_all_work(self, caplog, monkeypatch):
        probe = _ProbeObject()
        probe_exc = _ProbeError("disabled err")

        @log_execution("disabled_tool", "Tool")
        def fn(x: Any) -> Any:
            raise probe_exc

        monkeypatch.setattr(decorator_logger, "disabled", True)
        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            with pytest.raises(_ProbeError):
                fn(probe)

        assert probe.repr_calls == 0 and probe.str_calls == 0
        assert probe_exc.str_calls == 0
        assert [r for r in caplog.records if r.name == LOGGER_NAME] == []

    def test_global_logging_disable_skips_all_work(self, caplog):
        probe = _ProbeObject()

        @log_execution("global_disabled_tool", "Tool")
        def fn(x: Any) -> Any:
            return probe

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            logging.disable(logging.CRITICAL)
            try:
                assert fn(probe) is probe
            finally:
                logging.disable(logging.NOTSET)

        assert probe.repr_calls == 0 and probe.str_calls == 0
        assert [r for r in caplog.records if r.name == LOGGER_NAME] == []


class TestDebugStructuredSummary:
    """DEBUG emits bounded, single-line valid JSON summaries for payloads."""

    def test_large_script_and_context_summarized(self, caplog):
        ctx = _ProbeObject()
        large_script = "using UnityEngine;\npublic class Big : MonoBehaviour {}\n" * 500

        @log_execution("manage_script", "Tool")
        async def manage_script(ctx: Any, *, action: str, contents: str) -> dict[str, Any]:
            return {"success": True, "data": {"contents": contents}}

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            asyncio.run(manage_script(ctx, action="create", contents=large_script))

        assert ctx.repr_calls == 0 and ctx.str_calls == 0

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        call_summary = _extract_debug_json(records, "call summary: ")
        return_summary = _extract_debug_json(records, "return summary: ")

        assert call_summary["args"] == ["<_ProbeObject>"]
        assert call_summary["kwargs"]["action"] == "create"
        contents_summary = call_summary["kwargs"]["contents"]
        assert contents_summary["type"] == "str"
        assert contents_summary["len"] == len(large_script)
        assert contents_summary["preview"] == f"{large_script[:_MAX_STR_LENGTH]}..."

        assert return_summary["success"] is True
        assert return_summary["data"]["contents"]["len"] == len(large_script)

    def test_large_scene_hierarchy_and_resource_json_bounded(self, caplog):
        scene_nodes = [
            {"name": f"Obj{i}", "instanceID": i, "children": [{"name": f"Child{i}"}]}
            for i in range(250)
        ]

        @log_execution("manage_scene", "Tool")
        def get_hierarchy() -> dict[str, Any]:
            return {"success": True, "data": {"items": scene_nodes}}

        @log_execution("gameobject_components", "Resource")
        @_serialize_pydantic
        async def get_components() -> MCPResponse:
            return MCPResponse(success=True, data={"components": scene_nodes})

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            get_hierarchy()
            asyncio.run(get_components())

        scene_records = [
            r for r in caplog.records if r.name == LOGGER_NAME and "manage_scene" in r.getMessage()
        ]
        scene_summary = _extract_debug_json(scene_records, "return summary: ")
        items_summary = scene_summary["data"]["items"]
        assert items_summary["type"] == "list"
        assert items_summary["len"] == 250
        assert len(items_summary["items"]) == _MAX_ITEMS
        assert items_summary["truncated"] == 250 - _MAX_ITEMS

        res_records = [
            r
            for r in caplog.records
            if r.name == LOGGER_NAME and "gameobject_components" in r.getMessage()
        ]
        res_summary = _extract_debug_json(res_records, "return summary: ")
        assert res_summary["type"] == "str"
        assert res_summary["len"] > 10_000
        assert res_summary["preview"].startswith('{"success":true')

    def test_screenshot_tool_result_base64_bounded_without_type_collision(self, caplog):
        huge_b64 = "iVBORw0KGgoAAAANSUhEUg" + ("Z" * 200_000)
        tool_result = _ToolResult(
            content=[
                _TextContent(type="text", text='{"success":true,"message":"Captured"}'),
                _ImageContent(type="image", data=huge_b64, mimeType="image/png"),
            ]
        )

        @log_execution("manage_camera", "Tool")
        async def capture() -> _ToolResult:
            return tool_result

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            assert asyncio.run(capture()) is tool_result

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        summary = _extract_debug_json(records, "return summary: ")
        assert summary["type"] == "_ToolResult"
        content = summary["fields"]["content"]
        assert len(content) == 2

        text_block, img_block = content
        assert text_block["type"] == "_TextContent"
        assert text_block["fields"]["type"] == "text"
        assert img_block["type"] == "_ImageContent"
        assert img_block["fields"]["type"] == "image"
        assert img_block["fields"]["mimeType"] == "image/png"
        assert img_block["fields"]["data"]["type"] == "str"
        assert img_block["fields"]["data"]["len"] == len(huge_b64)
        assert len(img_block["fields"]["data"]["preview"]) == _MAX_STR_LENGTH + 3
        assert huge_b64 not in caplog.text

    def test_pydantic_models_avoid_model_dump_and_omit_unset_none_fields(self, caplog):
        explicit_none = _NoDumpModel(success=True, data=None)
        extra_payload = {f"k{i}": i for i in range(_MAX_KEYS + 5)}
        extra_model = _ExtraAllowedModel(name="demo", **extra_payload)

        @log_execution("model_fn", "Tool")
        def fn() -> tuple[Any, Any]:
            return explicit_none, extra_model

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            fn()

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        summary = _extract_debug_json(records, "return summary: ")
        first, second = summary
        assert first == {
            "type": "_NoDumpModel",
            "fields": {"success": True, "data": None},
        }
        assert second["type"] == "_ExtraAllowedModel"
        assert len(second["fields"]) == _MAX_KEYS
        assert second["truncated"] == 6  # (1 + MAX_KEYS + 5) - MAX_KEYS

    def test_special_types_bytes_floats_enums_paths_sets_dataclasses(self, caplog):
        @log_execution("types_fn", "Tool")
        def fn() -> dict[str, Any]:
            return {
                "raw": b"\x89PNG\r\n" * 100,
                "buf": bytearray(64),
                "view": memoryview(b"abcdef"),
                "nan": float("nan"),
                "inf": float("inf"),
                "neg_inf": float("-inf"),
                "enum": _Color.RED,
                "int_enum": _Mode.FAST,
                "str_enum": _StrChoice.ALPHA,
                "path": Path("Assets/Scripts/Player.cs"),
            }

        @log_execution("extras_fn", "Tool")
        def extras_fn() -> dict[str, Any]:
            return {
                "tags": set(range(_MAX_ITEMS + 3)),
                "empty_tags": set(),
                "node": _Node(label="root"),
                "wide_dc": _WideDataclass(),
                _ProbeObject(): "non_str_key",
                _Color.RED: "enum_key",
                _Mode.FAST: "int_enum_key",
                _StrChoice.ALPHA: "str_enum_key",
                123: "int_key",
            }

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            fn()
            extras_fn()

        types_records = [
            r for r in caplog.records if r.name == LOGGER_NAME and "types_fn" in r.getMessage()
        ]
        summary = _extract_debug_json(types_records, "return summary: ")
        assert summary["raw"] == {"type": "bytes", "len": 600}
        assert summary["buf"] == {"type": "bytearray", "len": 64}
        assert summary["view"] == {"type": "memoryview", "len": 6}
        assert summary["nan"] == "nan"
        assert summary["inf"] == "inf"
        assert summary["neg_inf"] == "-inf"
        assert summary["enum"] == "_Color.RED"
        assert summary["int_enum"] == 1
        assert summary["str_enum"] == "alpha"
        assert summary["path"] == "Assets/Scripts/Player.cs"

        extras_records = [
            r for r in caplog.records if r.name == LOGGER_NAME and "extras_fn" in r.getMessage()
        ]
        extras = _extract_debug_json(extras_records, "return summary: ")
        assert extras["tags"]["type"] == "set"
        assert extras["tags"]["len"] == _MAX_ITEMS + 3
        assert extras["tags"]["truncated"] == 3
        assert extras["empty_tags"] == {"type": "set", "len": 0}
        assert extras["node"] == {
            "type": "_Node",
            "fields": {"label": "root", "child": None},
        }
        assert extras["wide_dc"]["type"] == "_WideDataclass"
        assert len(extras["wide_dc"]["fields"]) == _MAX_KEYS
        assert extras["wide_dc"]["truncated"] == 2
        assert extras["<_ProbeObject>"] == "non_str_key"
        assert extras["_Color.RED"] == "enum_key"
        assert extras["1"] == "int_enum_key"
        assert extras["alpha"] == "str_enum_key"
        assert extras["123"] == "int_key"

    def test_circular_and_shared_references_and_depth_budget(self, caplog):
        shared = {"x": 1}
        circ_dict: dict[str, Any] = {"name": "loop"}
        circ_dict["self"] = circ_dict

        circ_list: list[Any] = [1]
        circ_list.append(circ_list)

        circ_node = _Node(label="self_node")
        circ_node.child = circ_node

        circ_model = _CircularModel(name="self_model")
        circ_model.other = circ_model

        deep: Any = {"leaf": "value"}
        for i in range(_MAX_DEPTH + 3):
            deep = {f"level_{i}": deep}

        deep_model: Any = _CircularModel(name="leaf_model")
        deep_dc: Any = _Node(label="leaf_dc")
        for i in range(_MAX_DEPTH - 1):
            deep_model = {f"m{i}": deep_model}
            deep_dc = {f"d{i}": deep_dc}

        @log_execution("graph_fn", "Tool")
        def graph_fn() -> dict[str, Any]:
            return {
                "shared_a": shared,
                "shared_b": shared,
                "circ_dict": circ_dict,
                "circ_list": circ_list,
                "circ_node": circ_node,
                "circ_model": circ_model,
                "deep": deep,
            }

        @log_execution("deep_types_fn", "Tool")
        def deep_types_fn() -> dict[str, Any]:
            return {
                "deep_model": deep_model,
                "deep_dc": deep_dc,
            }

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            graph_fn()
            deep_types_fn()

        records = [
            r for r in caplog.records if r.name == LOGGER_NAME and "graph_fn" in r.getMessage()
        ]
        summary = _extract_debug_json(records, "return summary: ")
        # Shared non-circular references are both expanded
        assert summary["shared_a"] == {"x": 1}
        assert summary["shared_b"] == {"x": 1}
        # Circular references terminate cleanly
        assert summary["circ_dict"]["self"] == "<circular dict>"
        assert summary["circ_list"][1] == "<circular list>"
        assert summary["circ_node"]["fields"]["child"] == "<circular _Node>"
        assert summary["circ_model"]["fields"]["other"] == "<circular _CircularModel>"
        # Deep nesting collapses at depth cap
        cursor = summary["deep"]
        for _ in range(_MAX_DEPTH - 1):
            cursor = next(iter(cursor.values()))
        assert cursor == {"type": "dict", "len": 1}

        deep_records = [
            r
            for r in caplog.records
            if r.name == LOGGER_NAME and "deep_types_fn" in r.getMessage()
        ]
        deep_summary = _extract_debug_json(deep_records, "return summary: ")
        m_cursor = deep_summary["deep_model"]
        d_cursor = deep_summary["deep_dc"]
        for _ in range(_MAX_DEPTH - 1):
            m_cursor = next(iter(m_cursor.values()))
            d_cursor = next(iter(d_cursor.values()))
        assert m_cursor == {"type": "_CircularModel"}
        assert d_cursor == {"type": "_Node"}

    def test_huge_positional_arg_does_not_starve_kwargs_summary(self, caplog):
        # Build a nested tree exceeding _MAX_CONTAINERS
        big_tree = [{"nested": {"k": i}} for i in range(_MAX_CONTAINERS + 10)]

        @log_execution("budget_fn", "Tool")
        def fn(big: Any, *, action: str, target: str) -> str:
            return "ok"

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            fn(big_tree, action="delete", target="Cube")

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        call_summary = _extract_debug_json(records, "call summary: ")
        assert call_summary["kwargs"] == {"action": "delete", "target": "Cube"}

    def test_wide_dict_and_many_positional_args_truncated(self, caplog):
        wide_dict = {f"key_{i}": i for i in range(_MAX_KEYS + 4)}
        many_args = tuple(range(_MAX_ITEMS + 3))

        @log_execution("wide_fn", "Tool")
        def fn(*args: Any) -> dict[str, Any]:
            return wide_dict

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            assert fn(*many_args) is wide_dict

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        call_summary = _extract_debug_json(records, "call summary: ")
        return_summary = _extract_debug_json(records, "return summary: ")

        assert call_summary["args"]["type"] == "tuple"
        assert call_summary["args"]["len"] == _MAX_ITEMS + 3
        assert call_summary["args"]["truncated"] == 3

        assert return_summary["type"] == "dict"
        assert return_summary["len"] == _MAX_KEYS + 4
        assert return_summary["truncated"] == 4

    def test_broken_container_in_debug_never_breaks_function(self, caplog):
        broken = _UntouchedMapping()

        @log_execution("resilient_fn", "Tool")
        def fn(arg: Any) -> Any:
            return broken

        with caplog.at_level(logging.DEBUG, logger=LOGGER_NAME):
            assert fn(broken) is broken

        records = [r for r in caplog.records if r.name == LOGGER_NAME]
        assert any("call summary:" in r.getMessage() for r in records)
        assert any("return summary:" in r.getMessage() for r in records)


class TestFailureAndMetadata:
    """Exception truncation and wrapper metadata preservation."""

    def test_long_and_empty_exception_messages(self, caplog):
        long_msg = "E" * (_MAX_ERROR_LENGTH + 150)

        @log_execution("long_err", "Tool")
        def raise_long() -> None:
            raise ValueError(long_msg)

        @log_execution("empty_err", "Tool")
        async def raise_empty() -> None:
            raise RuntimeError()

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            with pytest.raises(ValueError):
                raise_long()
            with pytest.raises(RuntimeError):
                asyncio.run(raise_empty())

        messages = [r.getMessage() for r in caplog.records if r.name == LOGGER_NAME]
        long_fail = [m for m in messages if "long_err" in m and "failed" in m][0]
        assert f"... (len={len(long_msg)})" in long_fail
        assert long_msg not in long_fail

        empty_fail = [m for m in messages if "empty_err" in m and "failed" in m][0]
        assert empty_fail.startswith("Tool 'empty_err' failed (RuntimeError, duration_ms=")
        assert empty_fail.endswith(")")

    def test_failing_exception_str_preserves_original_exception(self, caplog):
        sync_exc = _UnprintableError("sync failure")
        async_exc = _UnprintableError("async failure")

        @log_execution("unprintable_sync", "Tool")
        def fail_sync() -> None:
            raise sync_exc

        @log_execution("unprintable_async", "Tool")
        async def fail_async() -> None:
            raise async_exc

        with caplog.at_level(logging.INFO, logger=LOGGER_NAME):
            with pytest.raises(_UnprintableError) as sync_info:
                fail_sync()
            with pytest.raises(_UnprintableError) as async_info:
                asyncio.run(fail_async())

        assert sync_info.value is sync_exc
        assert async_info.value is async_exc

        messages = [r.getMessage() for r in caplog.records if r.name == LOGGER_NAME]
        sync_fail = [m for m in messages if "unprintable_sync" in m and "failed" in m][0]
        async_fail = [m for m in messages if "unprintable_async" in m and "failed" in m][0]
        assert sync_fail.startswith("Tool 'unprintable_sync' failed (_UnprintableError, duration_ms=")
        assert sync_fail.endswith(")")
        assert async_fail.startswith("Tool 'unprintable_async' failed (_UnprintableError, duration_ms=")
        assert async_fail.endswith(")")

    def test_preserves_signature_and_coroutine_type(self):
        @log_execution("sync_sig", "Tool")
        def sync_fn(a: int, b: str = "x") -> bool:
            """Sync docstring."""
            return True

        @log_execution("async_sig", "Tool")
        async def async_fn(a: int, b: str = "x") -> bool:
            """Async docstring."""
            return True

        assert not inspect.iscoroutinefunction(sync_fn)
        assert inspect.iscoroutinefunction(async_fn)
        sync_sig = inspect.signature(sync_fn)
        async_sig = inspect.signature(async_fn)
        assert list(sync_sig.parameters.keys()) == ["a", "b"]
        assert sync_sig.parameters["b"].default == "x"
        assert async_sig == sync_sig
        assert sync_fn.__doc__ == "Sync docstring."
        assert async_fn.__doc__ == "Async docstring."
