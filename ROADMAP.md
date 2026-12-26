# UnityRelay Roadmap

## Implemented

- Detect multiple running Unity Editor processes.
- Manage a resident Coplay package with explicit installation, update, repair and uninstall commands.
- Load the official Coplay MCP for Unity package instead of duplicating Unity commands.
- Download and validate one shared local Coplay package cache, add UnityRelay auto-connect integration, and inject one local `file:` dependency.
- Start a version-matched official Coplay MCP server through `uvx`.
- Expose a stable UnityRelay MCP endpoint through a transparent HTTP reverse proxy.
- Display Coplay connection state for discovered Unity projects.
- Delegate tool discovery, tool execution, and MCP-session instance selection to Coplay.
- Reconnect installed editors independently of automatic package installation. Disconnecting and quitting leave the package in place.
- Resolve CLI targets by directory, PID or exact project name. Require an unambiguous selection for each call.
- Query editor context, wait for readiness and inspect in-memory request receipts.
- Stream connection and activity changes, resume from a cursor and query recent changes or failures.
- Reduce CLI responses with name-only tool lists, individual schemas, field selection and character limits.
- Build a self-contained Windows x64 offline release with the .NET runtime, Python runtime, Coplay server, and Unity package.

## Next

- Drain in-flight proxy requests during shutdown and extend protocol tests for cancellation.
- Verify the pinned Coplay package archive against a published checksum before caching it.
- Add a connection diagnostics view and copyable MCP client configuration snippets.
- Make public and upstream ports configurable from the UI and command line.
- Add a Unity package compilation fixture.
- Add an installer and optional one-click MCP client configuration.

For a prioritized technical review, see [Docs/PROJECT_REVIEW.zh-CN.md](Docs/PROJECT_REVIEW.zh-CN.md).
