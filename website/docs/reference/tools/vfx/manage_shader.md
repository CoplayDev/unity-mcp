---
title: manage_shader
sidebar_label: manage_shader
description: "Manages Unity shaders."
---

# `manage_shader`

> **Auto-generated** from the Python tool registry. Do not hand-edit outside `<!-- examples:start --><!-- examples:end -->` blocks — the generator (`tools/generate_docs_reference.py`) will overwrite them.

**Group:** `vfx` &nbsp;·&nbsp; **Module:** `services.tools.manage_shader`

## Description

Manages Unity shaders. Read-only actions: read, diagnostics. Diagnostics returns recorded compiler messages without compiling new variants. Modifying actions: create, update, delete.

## Parameters

| Name | Type | Required | Description |
|------|------|----------|-------------|
| `action` | `Literal['create', 'read', 'update', 'delete', 'diagnostics']` | yes | Manage shader source or read recorded compiler messages. |
| `path` | `str` | yes | Shader directory for source operations; full project-relative shader asset path for diagnostics. |
| `name` | `str \| None` | — | Shader filename without the .shader extension. Required except for diagnostics. |
| `contents` | `str \| None` | — | Shader code for 'create'/'update' |

## Returns

A `dict` containing the Unity response. The exact shape depends on the action.

## Examples

<!-- examples:start -->
*No examples yet. Add usage examples here — they will be preserved across regenerations.*
<!-- examples:end -->

