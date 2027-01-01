---
id: clients
slug: /getting-started/clients
title: Choosing an MCP Client
sidebar_label: Choosing a Client
description: Capability matrix across every MCP client MCP for Unity auto-configures.
---

# Choosing an MCP Client

MCP for Unity auto-configures every client the package detects on your machine. The differences below decide which one fits your workflow.

## Capability matrix

| Client | Transport | Auto-config | Streaming reasoning | Free tier | Notes |
|---|---|---|---|---|---|
| **Claude Desktop** | stdio only | yes | yes | yes (rate-limited) | Easiest setup. Stdio is silently chosen even if HTTP is selected globally. |
| **Claude Code** | HTTP | yes | yes | needs Anthropic plan | First-party. Strong with multi-tool workflows. |
| **Cursor** | HTTP | yes | yes | partial | Requires an MCP toggle in Cursor's own settings after auto-config. |
| **VS Code (Copilot)** | HTTP | yes | yes | with Copilot | Configures under `servers` (not `mcpServers`). |
| **Windsurf** | HTTP | yes | yes | yes | Auto-connects after config. |
| **Cline** | HTTP | yes | yes | yes | Auto-connects after config. |
| **GitHub Copilot CLI** | HTTP | yes | yes | with Copilot | Terminal-based agent. |
| **Codex** | HTTP | yes | yes | with OpenAI | Auto-connects. |
| **Qwen Code** | HTTP | yes | yes | yes | Auto-connects. |
| **Gemini CLI** | HTTP | yes | yes | yes | Auto-connects. |
| **OpenClaw** | HTTP / stdio | yes | yes | yes | Requires `openclaw-mcp-bridge` plugin enabled. Follows MCP for Unity's transport choice. |
| **Antigravity** | HTTP | yes | yes | varies | Requires an MCP toggle in Antigravity settings. |
| **Pi** | stdio / HTTP | yes | yes | yes | Needs an MCP extension (Pi ships no MCP client of its own): `pi install npm:pi-mcp-adapter`. Writes the shared `~/.config/mcp/mcp.json`. |

## ZCode

Select **ZCode** in the Unity MCP window and click **Configure**. The configurator
writes the native user-level `~/.zcode/cli/config.json`, with UnityMCP under
`mcp.servers`. It preserves other MCP servers and unrelated ZCode settings, and
supports the selected HTTP or stdio transport.

In ZCode, open **Settings → MCP Servers** and enable `unityMCP`, then reconnect or
restart the session if needed. ZCode gives native `.zcode` settings priority over
`.agents/mcp.json`, so auto-configuration uses the native file. A workspace-level
`.zcode/config.json` remains project-specific. See the [official ZCode MCP guide](https://zcode.z.ai/en/docs/mcp-services).

Once `~/.zcode/cli/config.json` defines any server, ZCode skips
`~/.agents/mcp.json` entirely. To keep servers from that file, add them in
**ZCode Settings → MCP Servers**, or merge them into `mcp.servers` of the native
config. ZCode reads `~/.agents/mcp.json` again when the native file defines no
servers; the configurator leaves the `.agents` file unchanged.

## How to pick

- **You want it to just work**: Claude Desktop. Stdio means no port conflicts and no firewall prompts.
- **You're building a multi-agent or remote workflow**: anything HTTP. Multiple clients can share one Python server; see [Multi-Instance Routing](/guides/multi-instance).
- **You're already in your IDE**: Cursor, VS Code Copilot, or Cline — keeps you in flow.
- **You want a terminal**: Claude Code, Copilot CLI, Codex, Gemini CLI, Qwen Code, or Pi.

## Manual configuration

If auto-config doesn't run (offline machine, sandboxed install, etc.), copy the snippet under **Manual MCP client configuration** in [Install](./install) into your client's MCP config file.

## Per-client toggle locations

A few clients need an MCP toggle flipped on after the configurator writes their config. Find it here:

- **Cursor** → Settings → MCP → enable the `unityMCP` server
- **Antigravity** → Settings → MCP servers → enable
- **ZCode** → Settings → MCP Servers → enable the `unityMCP` server
- **OpenClaw** → enable the `openclaw-mcp-bridge` plugin
- **Pi** → install an MCP extension first (`pi install npm:pi-mcp-adapter`) and restart Pi; Pi has no
  built-in MCP client, so the config file alone does nothing

Everything else just connects on next launch.

## When you update the package

To update client settings, open **Window → MCP for Unity → Toggle MCP Window** and select **Connect → Configure all…**. Review the detected clients before confirming. If you need to keep a custom launch command, cancel and configure the other clients individually.
