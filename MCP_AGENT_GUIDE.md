# AI Agent Guide

This document explains how any AI agent or automation client can control one or more Unity Editors through UnityRelay.

## Connect from a local terminal

From the extracted Windows folder, run the following commands in PowerShell. The first request starts UnityRelay in the system tray. Later commands reuse the same background process and editor connections.

```powershell
.\unity-relay.cmd list
.\unity-relay.cmd connect "MyProject"
.\unity-relay.cmd status "MyProject"
.\unity-relay.cmd disconnect "MyProject"
```

Use the exact project name, absolute project directory, or Unity process ID from `list`. If names repeat, use a path or PID. Use `connect --all` or `disconnect --all` only when the user intends to target every open editor. First connection installs Coplay through a persistent local UPM reference. Unity must resolve and load it once. Reconnect and disconnect toggle the editor transport without rewriting package files. Keep the referenced cache directory available. Review machine-specific paths in `Packages/manifest.json` and `Packages/packages-lock.json` before committing a Unity project.

Use `unity-relay.cmd stop` to exit the shared process. This disconnects managed editors and clears the memory-only receipts and activity. Quit older tray versions before switching CLI builds.

## Low-token workflow

From a project subdirectory, omit the target to resolve the nearest open editor. Use a path or PID when names collide. Commands return JSON. Test `ok` and the exit code (0 success, 1 failed, 2 syntax). Compact output omits nulls. Watch streams JSON lines.

```powershell
unity-relay.cmd context --fields scene,ready
unity-relay.cmd tools --search scene
unity-relay.cmd tools --params manage_scene
'{"action":"get_active"}' | unity-relay.cmd call manage_scene --args - --wait --timeout 45 --fields path,isDirty
unity-relay.cmd activity --since 12 --changes
```

- `context [target|--all]` reads Coplay's editor state and the last two activity summaries. Use `--last 0` to skip history. `--scene` or requesting `unsaved` reads the active scene with one extra tool call when ready. A missing flag means unknown. Check `ready` even when the snapshot succeeded.
- `tools [target]` lists names. Narrow the list with `--search TEXT` (case-insensitive substring). Use `--params NAME` for an argument index with required fields, types, top-level enums and safety hints. Use `--schema NAME` for examples, nested fields and exact constraints. Native MCP clients still receive original Coplay schemas and responses.
- `--compact` is the CLI default. It removes duplicate content, abbreviates editor lists, and replaces encoded images, audio and blobs with size markers. `--fields editors.project,editors.state` selects fields under data, including array members. Identity and errors are retained. Use `--raw` for the full response, including media. Do not repeat writes to retrieve omitted details.
- `--max-chars 2048` or the environment variable `UNITY_RELAY_MAX_CHARS` limits compact JSON length (minimum 128 characters). A shortened response carries `truncated:true`. This is a character budget, not a tokenizer. `--raw` ignores the environment budget and cannot be combined with explicit limits or fields. Watch has its own stream format.
- `doctor [target]` checks all editors by default. `wait [target]` waits up to 30 seconds. Use `wait --all --timeout 60` after startup to wait for all detected editors concurrently under a shared deadline. It reports each editor and leaves disconnected projects alone. Add `--wait` to `tools` or `call` to wait for registration and readiness before dispatch. `--timeout` covers the whole command on the server (1–360 seconds, 300 by default for tools and call). A closed editor is never silently retargeted.
- The default is a fresh CLI session. To reuse a session, supply a unique `--session KEY` per AI working session or set `UNITY_RELAY_SESSION`. Up to 16 idle sessions are kept for 60 seconds, separated by editor and scope. Concurrent invocations do not share an in-flight session. Coordinate concurrent edits yourself.

## Request receipts

Use `call [target] TOOL --id UNIQUE_KEY --args -` with a JSON object on stdin. Choose a new key for every intended operation. A retained key cannot be submitted twice. Without a key, Relay assigns one. Use `request KEY` or `request --last 5` to inspect metadata. These receipts live in memory (256 entries). They do not retain the complete arguments or result.

`Pending` precedes dispatch and `Running` means dispatch started. `Cancelled` means Relay stopped before sending the tool. `Rejected` with `sent:false` applies to the current attempt. Look up the original receipt when the ID is a duplicate. Compact call responses keep `requestId` and `status` at the top level even if the tool response was lost.

A missing receipt or `Unknown` outcome cannot establish whether a write ran. Inspect the target before considering another write. Relay never resends a dispatched tool. Relay evicts confirmed outcomes before uncertain ones. Deduplication ends at eviction or restart.

The HTTP proxy also observes single uncompressed JSON-RPC `tools/call` requests up to 128 KiB and returns `X-UnityRelay-Request-Id` for tracked requests. The response limit applies per SSE event. Large, encoded or incomplete results may yield `Unknown`. Native calls get unique receipts. Duplicate protection applies only to CLI calls.

### Inspect more fields without repeating a call

Add `--keep-result` only when you may need another view of the same successful response. Check for `retained:true`. The separate in-memory cache holds at most eight results for two minutes each, up to 1 MiB per serialized result. Restart, eviction or expiry makes a result unavailable. It may include sensitive fields and media omitted from compact output. No results are written to disk.

```powershell
$reply = '{"action":"get_active"}' | .\unity-relay.cmd call MyGame manage_scene --args - --keep-result --fields path | ConvertFrom-Json
if ($reply.retained) {
    .\unity-relay.cmd request $reply.requestId --result --fields isDirty
}
```

`request ID --result --raw` retrieves the full cached tool result. Reading a cached result does not invoke Unity or extend the retention time. A failed lookup with `status:"Succeeded"` means the original tool succeeded and the cached response is unavailable.

## Activity and watch

`activity [target|--all]` returns the latest five summaries per editor by default. Use `--last 1..60`, `--since N`, `--changes` or `--errors`. The activity sequence is per editor. Only completed Coplay tools count. History survives a disconnect but ends with the editor or Relay process. A `gap` value marks the last evicted sequence. If `reset:true` appears, take a fresh snapshot. After restarting an editor or Relay, discard saved numeric cursors even if the new count has already caught up.

`watch [target|--all] --json` emits a snapshot followed by connection changes, activity and observed readiness changes. Readiness comes from state queries such as context, doctor and wait. Watch does not issue extra Unity calls. Use `--once` for one page, or `--since N` to resume by **global watch event ID**. A gap or reset means the old cursor is no longer usable. Take a new snapshot after a Relay restart.

## Resident packages

- `auto on|off|status` controls reconnecting installed projects. Fresh profiles default to on. Existing choices are retained. Manual disconnect pauses that instance until reconnect or restart.
- `auto-install on|off|status` separately opts into installing the package in newly discovered eligible projects when auto is on. Defaults to off. Explicit `connect` can still install the package.
- `package status [target]` reports current, absent, outdated, broken, external or legacy and suggests a next step where available. After disconnecting the editor, use `package install|update|repair|uninstall [target]` to manage the pinned integration. These operations can change the manifest and trigger Unity package resolution. External packages are left alone. Disable automatic installation before permanently uninstalling.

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

- For small responses use CLI field selection and fetch one schema at a time. Native MCP supports the full Coplay tool catalog. Reserve manual HTTP for diagnostics and integration tests.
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
