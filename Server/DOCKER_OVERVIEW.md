# MCP for Unity Server (Docker Image)

[![MCP](https://badge.mcpx.dev?status=on 'MCP Enabled')](https://modelcontextprotocol.io/introduction)
[![License](https://img.shields.io/badge/License-MIT-red.svg 'MIT License')](https://opensource.org/licenses/MIT)
[![Discord](https://img.shields.io/badge/discord-join-red.svg?logo=discord&logoColor=white)](https://discord.gg/y4p8KfzrN4)

Model Context Protocol server for Unity Editor integration. Control Unity through natural language using AI assistants like Claude, Cursor, and more.

**Maintained by [Coplay](https://www.coplay.dev/?ref=unity-mcp)** - This project is not affiliated with Unity Technologies.

💬 **Join our community:** [Discord Server](https://discord.gg/y4p8KfzrN4)

**Required:** Install the [Unity MCP Plugin](https://coplaydev.github.io/unity-mcp/getting-started/install) to connect Unity Editor with this MCP server.

---

## Quick Start

### 1. Pull the image

```bash
docker pull msanatan/mcp-for-unity-server:v10
```

### 2. Run the server

```bash
docker run --rm -p 127.0.0.1:8080:8080 msanatan/mcp-for-unity-server:v10 \
  --transport http --http-host 0.0.0.0 --http-port 8080
```

The image defaults to stdio. Here the HTTP server listens on all interfaces inside the container, while Docker publishes port 8080 only on the host's loopback address. From another terminal, run `curl -fsS http://127.0.0.1:8080/health` and look for `"status":"healthy"`.

To build and run the checked-out source instead, run `docker compose up --build` at the repository root.

### 3. Configure your MCP Client

Point the Unity bridge at the running HTTP server. For an HTTP client such as Cursor, use this configuration.

```json
{
  "mcpServers": {
    "UnityMCP": {
      "url": "http://127.0.0.1:8080/mcp"
    }
  }
}
```

---

## Configuration

The image entry point runs `mcp-for-unity`. Pass server arguments after the image name. An explicit `--transport` takes priority over `UNITY_MCP_TRANSPORT`, which defaults to `stdio`.

To opt out of anonymous telemetry, add `-e DISABLE_TELEMETRY=true` before the image name.

---

## Remote-Hosted Mode

For a shared service, run an HTTPS reverse proxy on the host and forward requests to `127.0.0.1:8080`, including WebSocket upgrades for `/hub/plugin`. Enable remote authentication and replace the example validation and login URLs with your own.

```bash
docker run --rm -p 127.0.0.1:8080:8080 \
  -e UNITY_MCP_HTTP_REMOTE_HOSTED=true \
  -e UNITY_MCP_API_KEY_VALIDATION_URL=https://auth.example.com/api/validate-key \
  -e UNITY_MCP_API_KEY_LOGIN_URL=https://app.example.com/api-keys \
  msanatan/mcp-for-unity-server:v10 \
  --transport http --http-host 0.0.0.0 --http-port 8080
```

In this mode:

- All MCP tool/resource calls and Unity plugin WebSocket connections require a valid `X-API-Key` header.
- Each user only sees Unity instances that connected with their API key.
- Users must explicitly call `set_active_instance` to select a Unity instance.

**Remote-hosted environment variables:**

| Variable | Description |
|----------|-------------|
| `UNITY_MCP_HTTP_REMOTE_HOSTED` | Enable remote-hosted mode (`true`, `1`, or `yes`) |
| `UNITY_MCP_API_KEY_VALIDATION_URL` | External endpoint to validate API keys (required) |
| `UNITY_MCP_API_KEY_LOGIN_URL` | URL where users can obtain/manage API keys |
| `UNITY_MCP_API_KEY_CACHE_TTL` | Cache TTL for validated keys in seconds (default: `300`) |
| `UNITY_MCP_API_KEY_SERVICE_TOKEN_HEADER` | Header name for server-to-auth-service authentication |
| `UNITY_MCP_API_KEY_SERVICE_TOKEN` | Token value sent to the auth service |

**MCP client config with API key:**

```json
{
  "mcpServers": {
    "UnityMCP": {
      "url": "https://mcp.example.com/mcp",
      "headers": {
        "X-API-Key": "<your-api-key>"
      }
    }
  }
}
```

For full details, see the [Remote Server Auth Guide](https://coplaydev.github.io/unity-mcp/guides/remote-server-auth).

---

## Example Prompts

Once connected, try these commands in your AI assistant:

- "Create a 3D player controller with WASD movement"
- "Add a rotating cube to the scene with a red material"
- "Create a simple platformer level with obstacles"
- "Generate a shader that creates a holographic effect"
- "List all GameObjects in the current scene"

---

## Documentation

For complete documentation, troubleshooting, and advanced usage, please visit the GitHub repository:

📖 **[Full Documentation](https://github.com/CoplayDev/unity-mcp#readme)**

---

## License

MIT License - See [LICENSE](https://github.com/CoplayDev/unity-mcp/blob/main/LICENSE)
