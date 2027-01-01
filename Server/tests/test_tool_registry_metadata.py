import sys

import pytest

from services.registry import get_registered_tools, mcp_for_unity_tool
import services.registry.tool_registry as tool_registry_module


@pytest.fixture(autouse=True)
def restore_tool_registry_state():
    original_registry = list(tool_registry_module._tool_registry)
    try:
        yield
    finally:
        tool_registry_module._tool_registry[:] = original_registry


def test_tool_registry_defaults_unity_target_to_tool_name():
    @mcp_for_unity_tool()
    def _default_target_tool():
        return None

    registered_tools = get_registered_tools()
    tool_info = next(item for item in registered_tools if item["name"] == "_default_target_tool")
    assert tool_info["unity_target"] == "_default_target_tool"


def test_tool_registry_supports_server_only_and_alias_targets():
    @mcp_for_unity_tool(unity_target=None)
    def _server_only_tool():
        return None

    @mcp_for_unity_tool(unity_target="manage_script")
    def _manage_script_alias_tool():
        return None

    registered_tools = get_registered_tools()
    server_only = next(item for item in registered_tools if item["name"] == "_server_only_tool")
    alias_tool = next(item for item in registered_tools if item["name"] == "_manage_script_alias_tool")

    assert server_only["unity_target"] is None
    assert alias_tool["unity_target"] == "manage_script"


def test_tool_registry_does_not_leak_unity_target_into_tool_kwargs():
    @mcp_for_unity_tool(unity_target="manage_script", annotations={"title": "x"})
    def _non_leaking_target_tool():
        return None

    registered_tools = get_registered_tools()
    tool_info = next(item for item in registered_tools if item["name"] == "_non_leaking_target_tool")
    assert tool_info["unity_target"] == "manage_script"
    assert "unity_target" not in tool_info["kwargs"]
    assert tool_info["kwargs"]["annotations"] == {"title": "x"}


def test_tool_registry_rejects_invalid_unity_target_values():
    with pytest.raises(ValueError, match="Invalid unity_target"):
        @mcp_for_unity_tool(unity_target="")
        def _invalid_empty_target_tool():
            return None

    with pytest.raises(ValueError, match="Invalid unity_target"):
        @mcp_for_unity_tool(unity_target=123)  # type: ignore[arg-type]
        def _invalid_non_string_target_tool():
            return None


def _in_clean_python(script):
    """Run a check in a fresh interpreter: tests/integration/conftest.py stubs fastmcp and mcp for the whole run."""
    import json
    import subprocess
    from pathlib import Path
    src = Path(__file__).resolve().parents[1] / "src"
    done = subprocess.run([sys.executable, "-c", script], cwd=src, capture_output=True, text=True, timeout=120,
                          env={**__import__("os").environ, "PYTHONPATH": str(src), "DISABLE_TELEMETRY": "true"})
    assert done.returncode == 0, done.stderr[-3000:]
    return json.loads(done.stdout.strip().splitlines()[-1])


def test_optional_parameters_keep_their_descriptions_in_the_schema():
    props = _in_clean_python("""
import json
from typing import Annotated, Any
from fastmcp.tools import Tool
from services.registry import mcp_for_unity_tool

@mcp_for_unity_tool()
async def _optional_docs_tool(
    name: Annotated[str, "The object's name."] | None = None,
    values: Annotated[dict[str, Any] | str, "Values, as an object or JSON."] | None = None,
    count: Annotated[int | None, "How many."] = None,
    label: Annotated[str, "A label", "shown in the list"] = "",
    flag: bool = False,
):
    return None

# Checked through a functools.wraps wrapper, as registration wraps every tool (logging, telemetry):
# on Python 3.14 a wrapper rebuilds its annotations from __annotate__.
import functools
@functools.wraps(_optional_docs_tool)
async def wrapped(*args, **kwargs):
    return await _optional_docs_tool(*args, **kwargs)
print(json.dumps(Tool.from_function(wrapped).parameters["properties"]))
""")
    assert props["name"]["description"] == "The object's name."
    assert props["values"]["description"] == "Values, as an object or JSON."
    assert props["count"]["description"] == "How many."
    assert props["label"]["description"] == "A label. shown in the list."
    assert "description" not in props["flag"]
    assert props["name"]["default"] is None


def test_every_tool_documents_its_annotated_parameters():
    result = _in_clean_python("""
import importlib, json, pkgutil, typing
from fastmcp.tools import Tool
import services.tools as tools_pkg
from services.registry import get_registered_tools
from core.logging_decorator import log_execution
from core.telemetry_decorator import telemetry_tool

for module in pkgutil.iter_modules(tools_pkg.__path__):
    importlib.import_module(f"services.tools.{module.name}")
tools = get_registered_tools()
missing = []
for tool in tools:
    hints = typing.get_type_hints(tool["func"], include_extras=True)
    registered = telemetry_tool(tool["name"])(log_execution(tool["name"], "Tool")(tool["func"]))  # as register_all_tools wraps it
    for param, schema in Tool.from_function(registered).parameters.get("properties", {}).items():
        if getattr(hints.get(param), "__metadata__", None) and "description" not in schema:
            missing.append(f"{tool['name']}.{param}")
print(json.dumps({"tools": len(tools), "missing": missing}))
""")
    assert result["tools"] > 20
    assert result["missing"] == []


@pytest.mark.skipif(sys.version_info < (3, 14), reason="annotationlib and __annotate__ are Python 3.14+")
def test_rewritten_annotations_can_be_read_as_strings():
    # annotationlib's STRING and FORWARDREF formats run __annotate__ under fake globals, where a
    # global name such as `dict` is a stand-in: the rewrite's provider must not depend on one.
    result = _in_clean_python("""
import annotationlib, json
from typing import Annotated
from services.registry import mcp_for_unity_tool

@mcp_for_unity_tool()
async def _string_format_tool(name: Annotated[str, "The object's name."] | None = None):
    return None

out = {}
for fmt in (annotationlib.Format.STRING, annotationlib.Format.FORWARDREF):
    out[fmt.name] = str(annotationlib.get_annotations(_string_format_tool, format=fmt)["name"])
print(json.dumps(out))
""")
    assert "The object's name." in result["STRING"]
    assert "The object's name." in result["FORWARDREF"]
