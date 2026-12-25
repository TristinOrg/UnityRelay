# AI Agent Guide

This document explains how any AI agent or automation client can control one or more Unity Editors through UnityRelay.

## Connect from a local terminal

From the extracted Windows folder, run the following commands in PowerShell. The first request starts UnityRelay in the system tray. Later commands reuse the same UnityRelay and editor sessions.

```powershell
.\unity-relay.cmd list
.\unity-relay.cmd connect "MyProject"
.\unity-relay.cmd status "MyProject"
.\unity-relay.cmd disconnect "MyProject"
```

Use the exact project name, absolute project directory, or Unity process ID from `list`. If names repeat, use a path or PID. Use `connect --all` or `disconnect --all` only when the user intends to target every open editor. First connection installs Coplay through a persistent local UPM reference. Unity must resolve and load it once. Reconnect and disconnect toggle the editor transport without rewriting package files. Keep the referenced cache directory available. Review machine-specific paths in `Packages/manifest.json` and `Packages/packages-lock.json` before committing a Unity project.

Use `unity-relay.cmd stop` to request a graceful shutdown of the shared Relay process. All managed editors disconnect and retain the package. The next command starts Relay again. If automatic connection is enabled, it will reconnect eligible editors. To remove the package intentionally, disable automatic connection, disconnect the project and remove the local Coplay dependency in Unity Package Manager.

Commands return JSON with `ok`, `data`, and `error`. Exit code 2 means invalid syntax and 1 means a request failed. A connection can still be pending after 30 seconds. Poll `status` until the state is `Connected` before using Unity tools. After a batch error, run `list` to check each project. Use **Show Relay** or **Exit** from the tray menu.

## Activity

Run `unity-relay.cmd activity MyProject` or omit the target inside its project directory. The result includes the total received and up to 60 recent entries, newest first, independent of the sidebar filter. Activity records Coplay tool calls completed in that editor. Relay status checks, resource reads, and operations performed outside Coplay do not count. History survives disconnect and reconnect within the same editor process and is cleared when that editor closes or Relay exits.

## CLI routing and readiness

Use the executable or wrapper on PATH from a project subdirectory. Omit the target for status, connect, disconnect, wait, tools and call to resolve the nearest open project. Use `resolve [directory]` to preview the match. Ambiguous names fail. For example, in PowerShell

```powershell
unity-relay.cmd resolve .
unity-relay.cmd wait --timeout 60
unity-relay.cmd tools
'{"action":"get_active"}' | unity-relay.cmd call manage_scene --args -
```

- `auto on|off|status` controls a per-user preference, initially off. Enabling it can change dependencies in every open or newly detected project. Discovery reuses the Relay installation and leaves project-owned Coplay dependencies alone. Disabling it leaves current connections intact. Manual disconnect pauses that editor for the current run.
- `doctor [target]` reports one editor or all editors. `wait [target] [--timeout seconds]` polls Coplay readiness for a matching open editor (default 30, range 1–360). Both return nonzero when readiness cannot be confirmed. First installation still requires Unity to resolve and load the package. Relay does not bring Unity to the foreground.
- `tools [target]` and `call [target] <name> [--args JSON|-]` open a fresh MCP session, verify the selected project hash and close the session after use. Pass a JSON object or use a dash for stdin. Use the exact tool schema from Coplay. Routing overrides are rejected. Concurrent writes to the same project still need coordination. Do not blindly retry a timed-out write.
- Exit any older tray instance before upgrading. The background process is shared by all CLI clients.

## Endpoint and lifecycle

- Public MCP endpoint: `http://127.0.0.1:9000/mcp`
- Transport: MCP Streamable HTTP using JSON-RPC 2.0
- Authentication: none; the endpoint is intentionally bound to the local machine
- Requirement: use the CLI or desktop UnityRelay to connect each target Unity Editor before invoking Unity tools

Do not configure the upstream Coplay endpoint at `127.0.0.1:8080`. Clients should use the stable UnityRelay endpoint at port `9000`.

## Preferred: configure an MCP client

Clients that use JSON MCP configuration can add:

```json
{
  "mcpServers": {
    "unity_relay": {
      "url": "http://127.0.0.1:9000/mcp"
    }
  }
}
```

Codex clients can add this to `~/.codex/config.toml`:

```toml
[mcp_servers.unity_relay]
url = "http://127.0.0.1:9000/mcp"
enabled = true
required = false
startup_timeout_sec = 30
tool_timeout_sec = 300
```

Restart the MCP client after changing persistent configuration. It should discover Coplay's Unity tools automatically.

## Multi-Unity routing

Coplay owns instance discovery and routing. UnityRelay transparently forwards the MCP session and does not duplicate Unity tools.

1. Read the MCP resource `mcpforunity://instances` to discover connected Unity Editors.
2. If more than one instance is connected, call `set_active_instance` with the exact `Name@hash` value.
3. Invoke Unity tools such as `manage_asset`, `manage_gameobject`, or `manage_prefabs`.

Example tool call arguments:

```json
{
  "name": "set_active_instance",
  "arguments": {
    "instance": "MyUnityProject@6fa1436890f43744"
  }
}
```

The active Unity selection belongs to the MCP client session. Every agent should initialize its own MCP session and select its own target. Do not share an `mcp-session-id` between independent agents.

## Manual JSON-RPC over HTTP

An agent without native MCP integration can call the endpoint with any HTTP client. The required sequence is:

```text
initialize
notifications/initialized
resources/read or tools/list
tools/call set_active_instance (when multiple Unity Editors are connected)
tools/call <Unity tool>
```

Every request after `initialize` must send the returned `mcp-session-id` header. Clients must also accept both JSON and Server-Sent Events responses.

### Minimal PowerShell example

```powershell
$endpoint = "http://127.0.0.1:9000/mcp"
$accept   = "application/json, text/event-stream"

$initializeBody = @{
    jsonrpc = "2.0"
    id      = 1
    method  = "initialize"
    params  = @{
        protocolVersion = "2025-06-18"
        capabilities    = @{}
        clientInfo      = @{
            name    = "manual-unity-agent"
            version = "1.0.0"
        }
    }
} | ConvertTo-Json -Depth 10

$initialize = Invoke-WebRequest `
    -UseBasicParsing `
    -Uri $endpoint `
    -Method Post `
    -ContentType "application/json" `
    -Headers @{ Accept = $accept } `
    -Body $initializeBody

$sessionId = $initialize.Headers["mcp-session-id"]
if (!$sessionId)
{
    throw "The MCP server did not return mcp-session-id."
}

$headers = @{
    Accept            = $accept
    "mcp-session-id" = $sessionId
}

$initializedBody = @{
    jsonrpc = "2.0"
    method  = "notifications/initialized"
} | ConvertTo-Json -Depth 5

Invoke-WebRequest `
    -UseBasicParsing `
    -Uri $endpoint `
    -Method Post `
    -ContentType "application/json" `
    -Headers $headers `
    -Body $initializedBody | Out-Null

$toolsListBody = @{
    jsonrpc = "2.0"
    id      = 2
    method  = "tools/list"
    params  = @{}
} | ConvertTo-Json -Depth 5

$tools = Invoke-WebRequest `
    -UseBasicParsing `
    -Uri $endpoint `
    -Method Post `
    -ContentType "application/json" `
    -Headers $headers `
    -Body $toolsListBody

$tools.Content
```

Windows PowerShell 5.1 can report an `underlying connection was closed` receive error for the empty successful response to `notifications/initialized`. If that occurs, continue with `tools/list`; treat the session as failed only if the subsequent request fails. PowerShell 7 does not normally exhibit this legacy `Invoke-WebRequest` behavior.

To invoke a tool, send:

```powershell
$callBody = @{
    jsonrpc = "2.0"
    id      = 3
    method  = "tools/call"
    params  = @{
        name      = "manage_asset"
        arguments = @{
            action           = "get_info"
            path             = "Assets"
            generate_preview = $false
        }
    }
} | ConvertTo-Json -Depth 10

$result = Invoke-WebRequest `
    -UseBasicParsing `
    -Uri $endpoint `
    -Method Post `
    -ContentType "application/json" `
    -Headers $headers `
    -Body $callBody

$result.Content
```

If the response content type is `text/event-stream`, parse the JSON value from the SSE `data:` line instead of treating the complete response body as JSON.

## Operational rules for agents

- Prefer native MCP configuration for routine work; use manual HTTP primarily for diagnostics and integration tests.
- Cache tool schemas within one session instead of repeatedly calling `tools/list`.
- Always inspect `mcpforunity://instances` and select the intended instance before mutating a project when multiple Editors are connected.
- Use exact asset paths beginning with `Assets/`.
- Check tool errors and the Unity Console after mutations.
- Avoid concurrent writes to the same Unity instance unless the workflow explicitly coordinates them.
- Reinitialize if UnityRelay restarts or returns an invalid/expired session error.
- Never expose port `9000` to a network without adding authentication, authorization, and transport security.

## Architecture

```text
AI agent or MCP client
        |
        | Streamable HTTP / JSON-RPC 2.0
        v
http://127.0.0.1:9000/mcp
        |
        v
UnityRelay transparent proxy
        |
        v
Coplay MCP Server
        |
        +-- Unity Editor A
        +-- Unity Editor B
        +-- Unity Editor C
```
