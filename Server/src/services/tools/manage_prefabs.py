from typing import Annotated, Any, Literal

from fastmcp import Context
from mcp.types import ToolAnnotations

from services.registry import mcp_for_unity_tool
from services.tools import get_unity_instance_from_context
from services.tools.utils import coerce_bool, normalize_vector3
from services.tools.refresh_unity import is_connection_lost_after_send, send_mutation
from transport.unity_transport import send_with_unity_instance
from transport.legacy.unity_connection import async_send_command_with_retry
from services.tools.preflight import preflight


# Required parameters for each action
REQUIRED_PARAMS = {
    "get_info": ["prefab_path"],
    "get_hierarchy": ["prefab_path"],
    "create_from_gameobject": ["target", "prefab_path"],
    "modify_contents": ["prefab_path"],
    "open_prefab_stage": ["prefab_path"],
    "list_overrides": ["target"],
    "revert_overrides": ["target"],
    "apply_overrides": ["target"],
}


def _lost_reply_error(response: Any) -> str | None:
    """Return the transport's error if no result came back, so that a write may or may not have run."""
    reply = response.model_dump() if hasattr(response, "model_dump") else response
    if not isinstance(reply, dict) or reply.get("success"):
        return None
    error = reply.get("error") or ""
    if reply.get("hint") == "retry":
        # The HTTP transport names a reason when nothing was sent or Unity refused the command.
        data = reply.get("data")
        return None if isinstance(data, dict) and data.get("reason") else error
    return error if is_connection_lost_after_send(reply) or "timeout" in error.lower() else None


@mcp_for_unity_tool(
    description=(
        "Manages Unity Prefab assets and scene-instance overrides. "
        "Actions: get_info, get_hierarchy, create_from_gameobject, modify_contents, open_prefab_stage, save_prefab_stage, close_prefab_stage, list_overrides, revert_overrides, apply_overrides. "
        "Two approaches to prefab editing: "
        "(1) Headless: use modify_contents for automated/scripted edits without opening the prefab in the editor. "
        "(2) Interactive: use open_prefab_stage to open a prefab, then manage_gameobject/manage_components to edit objects inside the prefab stage, then save_prefab_stage to save and close_prefab_stage to return to the main scene. "
        "Use create_child parameter with modify_contents to add child GameObjects or nested prefab instances to a prefab "
        "(single object or array for batch creation in one save). "
        "Example: create_child=[{\"name\": \"Child1\", \"primitive_type\": \"Sphere\", \"position\": [1,0,0]}, "
        "{\"name\": \"Nested\", \"source_prefab_path\": \"Assets/Prefabs/Bullet.prefab\", \"position\": [0,2,0]}]. "
        "Use delete_child parameter to remove child GameObjects from the prefab "
        "(single name/path or array of paths for batch deletion. "
        "Example: delete_child=[\"Child1\", \"Child2/Grandchild\"]). "
        "Use component_properties with modify_contents to set serialized fields on existing components "
        "(e.g. component_properties={\"Rigidbody\": {\"mass\": 5.0}, \"MyScript\": {\"health\": 100}}). "
        "Supports object references via {\"guid\": \"...\"}, {\"path\": \"Assets/...\"}, or {\"instanceID\": 123}. "
        "Use manage_asset(action='search', path='Assets', filter_type='Prefab') to list prefabs."
        " Use list_overrides with a scene instance target to inspect property values and added/removed components/GameObjects. "
        "Filter with child_path, component_type or property_prefix. "
        "Use revert_overrides/apply_overrides to change only the selected scene object (and its components), "
        "or narrow to a component_type/property_path. Children are not changed implicitly. "
        "Structural changes require override_type and an unambiguous target or override_index from list_overrides. "
        "Applying writes the source prefab asset and can affect other instances."
    ),
    annotations=ToolAnnotations(
        title="Manage Prefabs",
        destructiveHint=True,
    ),
)
async def manage_prefabs(
    ctx: Context,
    action: Annotated[
        Literal[
            "create_from_gameobject",
            "get_info",
            "get_hierarchy",
            "modify_contents",
            "open_prefab_stage",
            "save_prefab_stage",
            "close_prefab_stage",
            "list_overrides",
            "revert_overrides",
            "apply_overrides",
        ],
        "Prefab operation to perform.",
    ],
    prefab_path: Annotated[str, "Prefab asset path (e.g., Assets/Prefabs/MyPrefab.prefab)."] | None = None,
    target: Annotated[str, "Target GameObject: scene object for creation or overrides (name, hierarchy path, or instance ID), or object within prefab for modify_contents."] | None = None,
    allow_overwrite: Annotated[bool, "Allow replacing existing prefab."] | None = None,
    search_inactive: Annotated[bool, "Include inactive GameObjects in search. Override actions always include them."] | None = None,
    unlink_if_instance: Annotated[bool, "Unlink from existing prefab before creating new one."] | None = None,
    # modify_contents parameters
    position: Annotated[list[float] | dict[str, float] | str, "New local position [x, y, z] or {x, y, z} for modify_contents."] | None = None,
    rotation: Annotated[list[float] | dict[str, float] | str, "New local rotation (euler angles) [x, y, z] or {x, y, z} for modify_contents."] | None = None,
    scale: Annotated[list[float] | dict[str, float] | str, "New local scale [x, y, z] or {x, y, z} for modify_contents."] | None = None,
    name: Annotated[str, "New name for the target object in modify_contents."] | None = None,
    tag: Annotated[str, "New tag for the target object in modify_contents."] | None = None,
    layer: Annotated[str, "New layer name for the target object in modify_contents."] | None = None,
    set_active: Annotated[bool, "Set active state of target object in modify_contents."] | None = None,
    parent: Annotated[str, "New parent object name/path within prefab for modify_contents."] | None = None,
    components_to_add: Annotated[list[str], "Component types to add in modify_contents."] | None = None,
    components_to_remove: Annotated[list[str], "Component types to remove in modify_contents."] | None = None,
    create_child: Annotated[dict[str, Any] | list[dict[str, Any]], "Create child GameObject(s) in the prefab. Single object or array of objects, each with: name (required), parent (optional, defaults to target), source_prefab_path (optional: asset path to instantiate as nested prefab, e.g. 'Assets/Prefabs/Bullet.prefab'), primitive_type (optional: Cube, Sphere, Capsule, Cylinder, Plane, Quad), position, rotation, scale, components_to_add, tag, layer, set_active. source_prefab_path and primitive_type are mutually exclusive."] | None = None,
    delete_child: Annotated[str | list[str], "Child name(s) or path(s) to remove from the prefab. Supports single string or array for batch deletion (e.g. 'Child1' or ['Child1', 'Child1/Grandchild'])."] | None = None,
    component_properties: Annotated[dict[str, dict[str, Any]], "Set properties on existing components in modify_contents. Keys are component type names, values are dicts of property name to value. Example: {\"Rigidbody\": {\"mass\": 5.0}, \"MyScript\": {\"health\": 100}}. Supports object references via {\"guid\": \"...\"}, {\"path\": \"Assets/...\"}, or {\"instanceID\": 123}. For Sprite sub-assets: {\"guid\": \"...\", \"spriteName\": \"<name>\"}. Single-sprite textures auto-resolve."] | None = None,
    child_path: Annotated[str, "Relative child path within target for override actions. May identify a deleted child for removed_gameobject overrides."] | None = None,
    component_type: Annotated[str, "Component type name to select for override actions. Ambiguous structural selections require override_index."] | None = None,
    property_path: Annotated[str, "Exact serialized property path to list/apply/revert (e.g. m_AnchorMin.x). Ambiguous paths require component_type or override_index."] | None = None,
    property_prefix: Annotated[str, "Serialized property prefix filter for list_overrides only (e.g. m_Anchor)."] | None = None,
    override_type: Annotated[Literal["property", "added_component", "removed_component", "added_gameobject", "removed_gameobject"], "Override kind for writes; defaults to property. Omit for listing all kinds."] | None = None,
    override_index: Annotated[int, "Index within an override kind returned by list_overrides; selects one entry. A write can change the indices: list again before the next write, and before retrying a write that returned no result."] | None = None,
    include_default_overrides: Annotated[bool, "Include Unity's default overrides, such as instance-root placement; defaults to false."] | None = None,
) -> dict[str, Any]:
    # Back-compat: map 'name' → 'target' for create_from_gameobject (Unity accepts both)
    if action == "create_from_gameobject" and target is None and name is not None:
        target = name

    # Validate required parameters
    required = REQUIRED_PARAMS.get(action, [])
    for param_name in required:
        # Use updated local value for target after back-compat mapping
        param_value = target if param_name == "target" else locals().get(param_name)
        # Check for None and empty/whitespace strings
        if param_value is None or (isinstance(param_value, str) and not param_value.strip()):
            return {
                "success": False,
                "message": f"Action '{action}' requires parameter '{param_name}'."
            }

    if action in ("revert_overrides", "apply_overrides") and property_prefix is not None:
        return {"success": False, "message": "property_prefix is only supported by list_overrides; use property_path for writes."}
    if action in ("list_overrides", "apply_overrides", "revert_overrides") and coerce_bool(search_inactive) is False:
        return {"success": False, "message": "Prefab overrides do not support search_inactive=False. No command was sent."}
    if override_index is not None and override_index < 0:
        return {"success": False, "message": "override_index must be non-negative."}
    if action == "apply_overrides" and prefab_path is not None and not prefab_path.strip():
        return {"success": False, "message": "prefab_path must not be empty. Omit it to apply to the source prefab."}

    unity_instance = await get_unity_instance_from_context(ctx)

    # Preflight check for operations to ensure Unity is ready
    try:
        gate = await preflight(ctx, wait_for_no_compile=True, refresh_if_dirty=True)
        if gate is not None:
            return gate.model_dump()
    except Exception as exc:
        return {
            "success": False,
            "message": f"Unity preflight check failed: {exc}"
        }

    try:
        # Build parameters dictionary
        params: dict[str, Any] = {"action": action}

        # Handle prefab path parameter
        if prefab_path:
            params["prefabPath"] = prefab_path

        if target:
            params["target"] = target

        for key, value in (
            ("childPath", child_path),
            ("componentType", component_type),
            ("propertyPath", property_path),
            ("propertyPrefix", property_prefix),
            ("overrideType", override_type),
            ("overrideIndex", override_index),
        ):
            if value is not None:
                params[key] = value
        default_overrides_val = coerce_bool(include_default_overrides)
        if default_overrides_val is not None:
            params["includeDefaultOverrides"] = default_overrides_val

        allow_overwrite_val = coerce_bool(allow_overwrite)
        if allow_overwrite_val is not None:
            params["allowOverwrite"] = allow_overwrite_val

        search_inactive_val = coerce_bool(search_inactive)
        if search_inactive_val is not None:
            params["searchInactive"] = search_inactive_val

        unlink_if_instance_val = coerce_bool(unlink_if_instance)
        if unlink_if_instance_val is not None:
            params["unlinkIfInstance"] = unlink_if_instance_val

        # modify_contents parameters
        if position is not None:
            position_value, position_error = normalize_vector3(position, "position")
            if position_error:
                return {"success": False, "message": position_error}
            params["position"] = position_value
        if rotation is not None:
            rotation_value, rotation_error = normalize_vector3(rotation, "rotation")
            if rotation_error:
                return {"success": False, "message": rotation_error}
            params["rotation"] = rotation_value
        if scale is not None:
            scale_value, scale_error = normalize_vector3(scale, "scale")
            if scale_error:
                return {"success": False, "message": scale_error}
            params["scale"] = scale_value
        if name is not None:
            params["name"] = name
        if tag is not None:
            params["tag"] = tag
        if layer is not None:
            params["layer"] = layer
        set_active_val = coerce_bool(set_active)
        if set_active_val is not None:
            params["setActive"] = set_active_val
        if parent is not None:
            params["parent"] = parent
        if components_to_add is not None:
            params["componentsToAdd"] = components_to_add
        if components_to_remove is not None:
            params["componentsToRemove"] = components_to_remove
        if component_properties is not None:
            params["componentProperties"] = component_properties
        if create_child is not None:
            # Normalize vector fields within create_child (handles single object or array)
            def normalize_child_params(child: Any, index: int | None = None) -> tuple[dict | None, str | None]:
                prefix = f"create_child[{index}]" if index is not None else "create_child"
                if not isinstance(child, dict):
                    return None, f"{prefix} must be a dict with child properties (name, primitive_type, position, etc.), got {type(child).__name__}"
                child_params = dict(child)
                for vec_field in ("position", "rotation", "scale"):
                    if vec_field in child_params and child_params[vec_field] is not None:
                        vec_val, vec_err = normalize_vector3(child_params[vec_field], f"{prefix}.{vec_field}")
                        if vec_err:
                            return None, vec_err
                        child_params[vec_field] = vec_val
                return child_params, None

            if isinstance(create_child, list):
                # Array of children
                normalized_children = []
                for i, child in enumerate(create_child):
                    child_params, err = normalize_child_params(child, i)
                    if err:
                        return {"success": False, "message": err}
                    normalized_children.append(child_params)
                params["createChild"] = normalized_children
            else:
                # Single child object
                child_params, err = normalize_child_params(create_child)
                if err:
                    return {"success": False, "message": err}
                params["createChild"] = child_params

        if delete_child is not None:
            params["deleteChild"] = delete_child

        # Send command to Unity
        if action in ("revert_overrides", "apply_overrides"):
            # Not sent again after a lost reply: the same index could then select another override.
            response = await send_mutation(
                ctx, unity_instance, "manage_prefabs", params, wait_after_send=False,
            )
            lost = _lost_reply_error(response)
            if lost is not None:
                return {"success": False, "message": f"{lost}. The write may have run. Call list_overrides to check before another write."}
        else:
            response = await send_with_unity_instance(
                async_send_command_with_retry, unity_instance, "manage_prefabs", params
            )

        # Return Unity response directly; ensure success field exists
        # Handle MCPResponse objects (returned on error) by converting to dict
        if hasattr(response, 'model_dump'):
            return response.model_dump()
        if isinstance(response, dict):
            if "success" not in response:
                response["success"] = False
            return response
        return {
            "success": False,
            "message": f"Unexpected response type: {type(response).__name__}"
        }

    except TimeoutError:
        return {
            "success": False,
            "message": "Unity connection timeout. Please check if Unity is running and responsive."
        }
    except Exception as exc:
        return {
            "success": False,
            "message": f"Error managing prefabs: {exc}"
        }
