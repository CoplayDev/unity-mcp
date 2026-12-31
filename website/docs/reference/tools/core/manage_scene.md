---
title: manage_scene
sidebar_label: manage_scene
description: "Performs CRUD operations on Unity scenes."
---

# `manage_scene`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `core` &nbsp;·&nbsp; **Module:** `services.tools.manage_scene`

## Description

Performs CRUD operations on Unity scenes. Read-only actions: get_hierarchy, get_active, get_build_settings, get_loaded_scenes, scene_view_frame. Modifying actions: create (with optional template), load (with optional additive flag), save, close_scene, set_active_scene, move_to_scene, validate (with optional auto_repair). Create and non-additive load refuse to replace scenes with unsaved changes. Check get_loaded_scenes and review dirty scenes with the user before retrying. For build settings management (add/remove/enable scenes), use manage_build(action='scenes'). For screenshots, use manage_camera (screenshot, screenshot_multiview actions).

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['create', 'load', 'save', 'get_hierarchy', 'get_active', 'get_build_settings', 'scene_view_frame', 'close_scene', 'set_active_scene', 'get_loaded_scenes', 'move_to_scene', 'validate']` | yes | Perform CRUD operations on Unity scenes and control the Scene View camera. |
| `name` | `str \| None` | — | Scene name. |
| `path` | `str \| None` | — | Scene path, under Assets/ or Packages/. A bare path is treated as relative to Assets/. |
| `build_index` | `int \| str \| None` | — | Unity build index (quote as string, e.g., '0'). |
| `scene_view_target` | `str \| int \| None` | — | GameObject reference for scene_view_frame (name, path, or instance ID). |
| `parent` | `str \| int \| None` | — | Optional parent GameObject reference (name/path/instanceID) to list direct children. |
| `page_size` | `int \| str \| None` | — | Page size for get_hierarchy paging. |
| `cursor` | `int \| str \| None` | — | Opaque cursor for paging (offset). |
| `max_nodes` | `int \| str \| None` | — | Hard cap on returned nodes per request (safety). |
| `max_depth` | `int \| str \| None` | — | Accepted for forward-compatibility; current paging returns a single level. |
| `max_children_per_node` | `int \| str \| None` | — | Child paging hint (safety). |
| `include_transform` | `bool \| str \| None` | — | If true, include local transform in node summaries. |
| `scene_name` | `str \| None` | — | Scene name for multi-scene operations. |
| `scene_path` | `str \| None` | — | Full scene path (e.g. 'Assets/Scenes/Level2.unity'). |
| `target` | `str \| int \| None` | — | GameObject reference (name, path, or instanceID) for move_to_scene. |
| `remove_scene` | `bool \| str \| None` | — | For close_scene: true to fully remove, false to just unload. |
| `additive` | `bool \| str \| None` | — | For load: true to open scene additively (keeps current scene). |
| `template` | `str \| None` | — | For create: scene template ('empty', 'default', '3d_basic', '2d_basic'). Omit for empty scene. |
| `auto_repair` | `bool \| str \| None` | — | For validate: true to auto-fix missing scripts (undoable). |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
### Check for unsaved changes before replacing scenes

```json
{ "action": "get_loaded_scenes" }
```

Check `isDirty` on every entry in `data.scenes`, including inactive and untitled
scenes. Creating a scene or loading one in single mode closes all open scenes.
If any loaded scene is dirty, the operation stops with
`data.reason = "unsaved_scenes"` and lists the affected scenes in
`data.dirtyScenes`. Ask the user how to handle those changes before retrying.
Use additive loading to keep the current scenes open.

### Load a scene from `Assets/Scenes/`

> Open `Assets/Scenes/MainMenu.unity`.

```json
{
  "action": "load",
  "path": "Scenes/MainMenu.unity"
}
```

A bare path is relative to `Assets/`. Forward slashes only.

### Load a scene shipped inside a package

> Open the demo scene from `com.example.pkg`.

```json
{
  "action": "load",
  "path": "Packages/com.example.pkg/Samples/Demo.unity"
}
```

A path that already starts with `Assets/` or `Packages/` is used as-is. Package scenes
resolve through the AssetDatabase, so this works for embedded packages and for packages
Unity keeps in `Library/PackageCache`.

### Get the scene hierarchy (paged)

> List every GameObject in the active scene.

```json
{
  "action": "get_hierarchy",
  "page_size": 100
}
```

Returns up to `page_size` entries plus a `next_cursor` for the remainder. Always page large hierarchies.

### Save the active scene

> Save the active scene under its existing path.

```json
{ "action": "save" }
```

### Create a scene from a template

> Make a new 3D scene called `Lab`.

```json
{
  "action": "create",
  "name": "Lab",
  "path": "Assets/Scenes",
  "template": "3d_basic"
}
```

Other templates: `2d_basic`, `default`, `empty`.

### Additive multi-scene editing

> Load `Scenes/Boss.unity` additively while keeping the current scene open.

```json
{
  "action": "load",
  "path": "Scenes/Boss.unity",
  "additive": true
}
```

Use `set_active_scene`, `close_scene`, and `move_to_scene` to compose multi-scene setups.
<!-- examples:end -->

