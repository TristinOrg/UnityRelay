# UnityRelay

> One connection. Multiple Unity Editors.

UnityRelay is a lightweight gateway for connecting AI coding assistants to multiple Unity Editor instances through a single local MCP endpoint. It integrates [Coplay MCP for Unity](https://github.com/CoplayDev/unity-mcp).

[English](README.md) · [简体中文](README.zh-CN.md) · [日本語](README.ja.md)

![Illustration of one hub connecting three Unity Editor sessions](Docs/images/unity-relay-hero.png)

> The banner is a conceptual illustration, not a screenshot of the application.

## CLI automation

New profiles reconnect projects with an installed Relay package. Installing Coplay in newly detected projects requires a separate opt-in with `auto-install on`. Check a project with `package status MyGame`. Disconnect before package changes.

The CLI defaults to compact JSON. Choose fields with `--fields`, set a budget with `--max-chars`, or get full output with `--raw`. If a write times out, inspect its request ID and target before retrying.

```powershell
.\unity-relay.cmd list
.\unity-relay.cmd context --all --fields scene,ready
.\unity-relay.cmd tools MyGame --search scene
.\unity-relay.cmd tools MyGame --params manage_scene
'{"action":"get_active"}' | .\unity-relay.cmd call MyGame manage_scene --args - --wait --fields path,isDirty
.\unity-relay.cmd request --last 3
.\unity-relay.cmd watch --all --once
```

Use `--search` to find a tool by name and `--params` to inspect its arguments. `--schema` returns the full definition. For a second look at a result, opt in with `call --keep-result` and read it with `request ID --result` within two minutes. This uses memory only.

[AI Agent Guide](MCP_AGENT_GUIDE.md)

## Why use it?

- **One address:** point your MCP client to `http://127.0.0.1:9000/mcp`.
- **Multiple projects:** discover running Unity Editors and connect the projects you need. Coplay selects the active Editor per MCP client session.
- **Persistent installation** — First connection adds a local UPM reference. Subsequent connections, disconnections and Relay shutdown only control communication. Keep the cache available and review machine-specific paths in both package files before sharing your project.
- **Use Coplay's tools:** Unity commands, tool discovery, and routing are supplied by Coplay; this app manages the local connection lifecycle.
- **Offline distribution:** a Windows x64 package can include the .NET and Python runtimes, the pinned Coplay server, and its Unity package.

## Get started

### Windows offline package

Download a Windows x64 ZIP from [Releases](https://github.com/TristinOrg/UnityRelay/releases) when available, extract it, and run `UnityRelay.exe`. The offline package does not require end users to install .NET, Python, `uv`, or Git.

### Run from source

Requirements: Windows, .NET 8 SDK, Unity 2021.3+, and [uv](https://docs.astral.sh/uv/) with `uvx` on `PATH`.

```powershell
dotnet run --project src/UnityRelay.UI
```

1. Open one or more Unity projects.
2. In UnityRelay, select a project and click **Connect**. Repeat for other projects.
3. Copy the MCP endpoint from the app and add it to your client:

```toml
[mcp_servers.unity_relay]
url = "http://127.0.0.1:9000/mcp"
enabled = true
```

4. When multiple Editors are connected, read `mcpforunity://instances` and call Coplay's `set_active_instance` in **each** MCP client session before changing a project.

See the [AI Agent Guide](MCP_AGENT_GUIDE.md) for JSON configuration, multi-instance routing, and a manual HTTP example.

## How it works

```text
Codex / MCP client → 127.0.0.1:9000/mcp → UnityRelay
                                            ↓ transparent proxy
                              Coplay server on 127.0.0.1:8080
                                            ↓
                               Unity Editor A · B · C
```

UnityRelay is Windows-specific and binds its public endpoint to localhost. It uses a pinned Coplay 10.3.0 package and matching server. Do not configure both UnityRelay's port 9000 and Coplay's internal port 8080 in the same client; that duplicates the Unity tool list.

## Build and package

```powershell
dotnet test UnityRelay.sln
dotnet build UnityRelay.sln --configuration Release
pwsh ./tools/build-offline.ps1
pwsh ./tools/test-offline.ps1
```

The offline build requires the Coplay package to be cached by connecting one Unity project first. The build script creates a ZIP and SHA-256 file in `artifacts/`.

To verify CLI routing and compact output, run `python tools/test-ai.py path/to/UnityRelay.exe MyGame AnotherGame` against two connected editors. The test reads the active scenes and checks request receipts and events. Add `--tokens` with `tiktoken` installed for response sizes using `o200k_base`.

## Project status and contributing

See [ROADMAP.md](ROADMAP.md) for implemented features and planned work. Bug reports, usability feedback, translations, and pull requests are welcome through [Issues](https://github.com/TristinOrg/UnityRelay/issues). If this tool helps your Unity workflow, a GitHub star helps others find it.

## License

MIT. Coplay MCP for Unity is maintained and licensed separately by Coplay. Unity is a trademark of Unity Technologies; this project is not affiliated with Unity Technologies.
