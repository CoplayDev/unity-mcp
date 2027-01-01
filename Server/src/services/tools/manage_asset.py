"""
Defines the manage_asset tool for interacting with Unity assets.
"""
import asyncio
import json
from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.utils import parse_json_payload, coerce_int, normalize_properties
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from services.tools.preflight import preflight


@mcp_for_unity_tool(
    description=(
        "Performs asset operations (import, create, modify, delete, etc.) in Unity. "
        "Read built AssetBundles with list_asset_bundles (directory navigation) or "
        "get_asset_bundle_info (asset/scene names without loading assets). Both use "
        "project-local paths and bounded page_size/page_number output.\n\n"
        "For search, set `path` to an existing folder (e.g. 'Assets') and put asset names or "
        "AssetDatabase queries in `search_pattern` (e.g. 'Player t:Prefab').\n"
        "Tip (payload safety): for `action=\"search\"`, prefer paging (`page_size`, `page_number`) and keep "
        "`generate_preview=false` (previews can add large base64 blobs). Only the requested page's assets are loaded."
    ),
    annotations=ToolAnnotations(
        title="Manage Asset",
        destructiveHint=True,
    ),
)
async def manage_asset(
    ctx: Context,
    action: Annotated[Literal["import", "create", "modify", "delete", "duplicate", "move", "rename", "search", "get_info", "create_folder", "get_components", "list_asset_bundles", "get_asset_bundle_info"], "Perform asset operations or read built AssetBundles."],
    path: Annotated[str, "Asset path (e.g., 'Materials/MyMaterial.mat'). For search, use an existing folder such as 'Assets'. "
                         "For bundles: a project-relative directory/file, e.g., 'Builds/AssetBundles' or 'Builds/AssetBundles/characters'. Symbolic links are not traversed."],
    asset_type: Annotated[str,
                          "Asset type (e.g., 'Material', 'Folder') - required for 'create'. Note: For ScriptableObjects, use manage_scriptable_object."] | None = None,
    properties: Annotated[dict[str, Any] | str,
                          "Dictionary of properties for 'create'/'modify'. Keys are property names, values are property values."] | None = None,
    destination: Annotated[str,
                           "Target path for 'duplicate'/'move'."] | None = None,
    generate_preview: Annotated[bool,
                                "Generate a preview/thumbnail for the asset when supported. "
                                "Warning: previews may include large base64 payloads; keep false unless needed."] = False,
    search_pattern: Annotated[str,
                              "Asset name or AssetDatabase query (e.g., 'Player t:Prefab' or 't:MonoScript'). "
                              "Recommended: put queries like 't:MonoScript' here and set path='Assets'."] | None = None,
    filter_type: Annotated[str, "Filter type for search"] | None = None,
    filter_date_after: Annotated[str,
                                 "Date after which to filter"] | None = None,
    page_size: Annotated[int | float | str,
                         "Positive page size for pagination. Recommended: 25 (smaller for LLM-friendly responses). "
                         "Bundle actions default to 25 and allow 1-200."] | None = None,
    page_number: Annotated[int | float | str,
                           "Positive page number for pagination (1-based)."] | None = None,
) -> dict[str, Any]:
    unity_instance = await get_unity_instance_from_context(ctx)
    action_l = (action or "").lower()

    # Best-effort guard: if Unity is compiling/reloading or known external changes are pending,
    # wait/refresh to avoid stale reads and flaky timeouts.
    gate = await preflight(ctx, wait_for_no_compile=True,
                           refresh_if_dirty=action_l not in {"list_asset_bundles", "get_asset_bundle_info"})
    if gate is not None:
        return gate.model_dump()

    # --- Normalize properties using robust module-level helper ---
    properties, parse_error = normalize_properties(properties)
    if parse_error:
        await ctx.error(f"manage_asset: {parse_error}")
        return {"success": False, "message": parse_error}

    page_size = coerce_int(page_size)
    page_number = coerce_int(page_number)

    # --- Payload-safe normalization for common LLM mistakes (search) ---
    # Unity's C# handler requires `path` to be a valid folder scope. Normalize queries like
    # "t:MonoScript" misplaced in `path` into search_pattern + Assets scope before validation.
    if action_l == "search":
        try:
            raw_path = (path or "").strip()
        except (AttributeError, TypeError):
            # Handle case where path is not a string despite type annotation
            raw_path = ""

        # If the caller put an AssetDatabase query into `path`, treat it as `search_pattern`.
        if (not search_pattern) and raw_path.startswith("t:"):
            search_pattern = raw_path
            path = "Assets"
            await ctx.info("manage_asset(search): normalized query from `path` into `search_pattern` and set path='Assets'")

        # If the caller used `asset_type` to mean a search filter, map it to filter_type.
        # (In Unity, filterType becomes `t:<filterType>`.)
        if (not filter_type) and asset_type and isinstance(asset_type, str):
            filter_type = asset_type
            await ctx.info("manage_asset(search): mapped `asset_type` into `filter_type` for safer server-side filtering")

    # Prepare parameters for the C# handler
    params_dict = {
        "action": action.lower(),
        "path": path,
        "assetType": asset_type,
        "properties": properties,
        "destination": destination,
        "generatePreview": generate_preview,
        "searchPattern": search_pattern,
        "filterType": filter_type,
        "filterDateAfter": filter_date_after,
        "pageSize": page_size,
        "pageNumber": page_number
    }

    # Remove None values to avoid sending unnecessary nulls
    params_dict = {k: v for k, v in params_dict.items() if v is not None}

    # Get the current asyncio event loop
    loop = asyncio.get_running_loop()

    # Use centralized async retry helper with instance routing
    result = await send_with_unity_instance(async_send_command_with_retry, unity_instance, "manage_asset", params_dict, loop=loop)
    # Return the result obtained from Unity
    return result if isinstance(result, dict) else {"success": False, "message": str(result)}
