"""
Tool registry for auto-discovery of MCP tools.

Tools can be assigned to *groups* via the ``group`` parameter.  Groups map to
FastMCP tags (``"group:<name>"``) which drive the per-session visibility
system exposed through the ``manage_tools`` meta-tool.

The special group value ``None`` means the tool is *always visible* and
cannot be disabled by the group system (used for server meta-tools like
``set_active_instance`` and ``manage_tools``).
"""
import functools
import operator
import types
import typing
from typing import Callable, Any

# Global registry to collect decorated tools
_tool_registry: list[dict[str, Any]] = []

# Valid group names. ``None`` is also accepted (always-visible meta-tools).
TOOL_GROUPS: dict[str, str] = {
    "core": "Essential scene, script, asset & editor tools (always on by default)",
    "docs": "Unity API reflection and documentation lookup",
    "vfx": "Visual effects – VFX Graph, shaders, procedural textures",
    "animation": "Animator control, AnimationClip creation & 2D sprite-sheet animation",
    "ui": "UI Toolkit (UXML, USS, PanelRenderer, UIDocument)",
    "scripting_ext": "ScriptableObject management",
    "testing": "Test runner & async test jobs",
    "probuilder": "ProBuilder 3D modeling – requires com.unity.probuilder package",
    "profiling": "Unity Profiler session control, counters, memory snapshots & Frame Debugger",
    "asset_gen": "AI asset generation – 3D model gen/import, 2D image gen & audio gen (bring-your-own-key)",
}

DEFAULT_ENABLED_GROUPS: set[str] = {"core"}


def mcp_for_unity_tool(
    name: str | None = None,
    description: str | None = None,
    unity_target: str | None = "self",
    group: str | None = "core",
    **kwargs
) -> Callable:
    """
    Decorator for registering MCP tools in the server's tools directory.

    Tools are registered in the global tool registry.

    Args:
        name: Tool name (defaults to function name)
        description: Tool description
        unity_target: Visibility target used by middleware filtering.
            - "self" (default): tool follows its own enabled state.
            - None: server-only tool, always visible in tool listing.
            - "<tool_name>": alias tool that follows another Unity tool state.
        group: Tool group for dynamic visibility.
            - A group name string (e.g. "core", "vfx") assigns the tool to
              that group and adds a ``tags={"group:<name>"}`` entry.
            - None: the tool is *always visible* (server meta-tools).
        **kwargs: Additional arguments passed to @mcp.tool()

    Example:
        @mcp_for_unity_tool(description="Does something cool")
        async def my_custom_tool(ctx: Context, ...):
            pass
    """
    def decorator(func: Callable) -> Callable:
        tool_name = name if name is not None else func.__name__
        # Safety guard: unity_target is internal metadata and must never leak into mcp.tool kwargs.
        tool_kwargs = dict(kwargs)  # Create a copy to avoid side effects
        if "unity_target" in tool_kwargs:
            del tool_kwargs["unity_target"]
        if "group" in tool_kwargs:
            del tool_kwargs["group"]

        # Validate and normalize group
        resolved_group: str | None = None
        if group is not None:
            if group not in TOOL_GROUPS:
                raise ValueError(
                    f"Unknown group '{group}' for tool '{tool_name}'. "
                    f"Valid groups: {', '.join(sorted(TOOL_GROUPS))}."
                )
            resolved_group = group
            # Merge the group tag into any existing tags the caller provided
            existing_tags: set[str] = set(tool_kwargs.get("tags") or set())
            existing_tags.add(f"group:{group}")
            tool_kwargs["tags"] = existing_tags

        if unity_target is None:
            normalized_unity_target: str | None = None
        elif isinstance(unity_target, str) and unity_target.strip():
            normalized_unity_target = (
                tool_name if unity_target == "self" else unity_target.strip()
            )
        else:
            raise ValueError(
                f"Invalid unity_target for tool '{tool_name}': {unity_target!r}. "
                "Expected None or a non-empty string."
            )

        _keep_optional_param_docs(func)
        _tool_registry.append({
            'func': func,
            'name': tool_name,
            'description': description,
            'unity_target': normalized_unity_target,
            'group': resolved_group,
            'kwargs': tool_kwargs,
        })

        return func

    return decorator


def _keep_optional_param_docs(func: Callable) -> None:
    """Rewrite parameter annotations whose description the tool schema would drop.

    FastMCP's JSON schema takes a parameter's description from ``Annotated[T, "doc"]``, but not
    from inside a union (``Annotated[T, "doc"] | None``) nor when there are several strings
    (``Annotated[T, "doc", "more"]``): 234 of the 514 parameters of the 50 tools reached agents with no
    description that way. They become ``Annotated[T | None, "doc"]`` and ``Annotated[T, "doc more"]``,
    so a tool needn't be written one exact way to be documented.
    """
    try:
        hints = typing.get_type_hints(func, include_extras=True)
    except Exception:  # an annotation that can't be resolved: leave the function as written
        return
    changed: dict[str, Any] = {}
    for param, hint in hints.items():
        if param == "return":
            continue
        rest: tuple = ()
        if typing.get_origin(hint) in (typing.Union, types.UnionType):
            members = typing.get_args(hint)
            annotated = [m for m in members if typing.get_origin(m) is typing.Annotated]
            if len(annotated) != 1:
                continue
            rest = tuple(m for m in members if m is not annotated[0])
            hint = annotated[0]
        elif typing.get_origin(hint) is not typing.Annotated:
            continue
        inner, *metadata = typing.get_args(hint)
        texts = [m for m in metadata if isinstance(m, str)]
        if not rest and len(texts) < 2:
            continue
        if len(texts) > 1:
            joined = " ".join(t.strip().rstrip(".") + "." for t in texts)
            metadata = [m for m in metadata if not isinstance(m, str)] + [joined]
        if rest:
            # Built with | as the annotation was written: typing.Union[...] caches unions by
            # equality, so on Python 3.10 it can return an earlier union with its members in
            # another order (str | int coming back as int | str).
            try:
                inner = functools.reduce(operator.or_, rest, inner)
            except TypeError:  # a member | can't combine, e.g. a string forward reference
                inner = typing.Union[(inner, *rest)]
        changed[param] = typing.Annotated[(inner, *metadata)]
    if not changed:
        return
    func.__annotations__.update(changed)
    if hasattr(func, "__annotate__"):
        # Python 3.14+: functools.wraps copies __annotate__, not the annotations dict, so the
        # registration wrappers (logging, telemetry) would rebuild the original annotations from it.
        annotations = dict(func.__annotations__)

        def __annotate__(format, _annotations=annotations):
            if format > 2:  # VALUE and VALUE_WITH_FAKE_GLOBALS; others fall back (annotationlib)
                raise NotImplementedError
            # No global names here: for the STRING and FORWARDREF fallbacks annotationlib runs this
            # under fake globals, where `dict` would be a stand-in rather than the builtin.
            return _annotations.copy()

        func.__annotate__ = __annotate__


def get_registered_tools() -> list[dict[str, Any]]:
    """Get all registered tools"""
    return _tool_registry.copy()


def get_group_tool_names() -> dict[str, list[str]]:
    """Return a mapping of group name -> list of tool names in that group."""
    result: dict[str, list[str]] = {g: [] for g in TOOL_GROUPS}
    for tool in _tool_registry:
        g = tool.get("group")
        if g and g in result:
            result[g].append(tool["name"])
    return result


def clear_tool_registry():
    """Clear the tool registry (useful for testing)"""
    _tool_registry.clear()
