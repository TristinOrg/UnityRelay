# UnityRelay

**一个本地 MCP 地址，连接多个 Unity Editor。** 通过官方 [Coplay MCP for Unity](https://github.com/CoplayDev/unity-mcp)，让 Codex 等 MCP 客户端访问正在运行的 Unity 项目。

[English](README.md) · [简体中文](README.zh-CN.md) · [日本語](README.ja.md)

![一个 UnityRelay 连接三个 Unity Editor 的概念图](Docs/images/unity-relay-hero.png)

> 上图是功能概念图，不是软件界面截图。

## CLI 自动化

首次使用默认自动重连已安装 Relay 插件的项目。自动给新项目安装 Coplay 需单独开启 `auto-install on`。用 `package status MyGame` 查看插件状态，更新、修复或卸载前先断开连接。

CLI 默认返回精简 JSON。用 `--fields` 选择字段，`--max-chars` 限制长度，`--raw` 获取完整结果。写操作超时后，先用 `request 请求ID` 核对记录并检查项目，避免重复执行。

```powershell
.\unity-relay.cmd list
.\unity-relay.cmd context --all --fields scene,ready
.\unity-relay.cmd tools MyGame --search scene
.\unity-relay.cmd tools MyGame --params manage_scene
'{"action":"get_active"}' | .\unity-relay.cmd call MyGame manage_scene --args - --wait --fields path,isDirty
.\unity-relay.cmd request --last 3
.\unity-relay.cmd watch --all --once
```

用 `--search` 搜索工具名，`--params` 查看参数简表，需要完整定义时再用 `--schema`。如果可能需要补看结果，调用时加 `--keep-result`，两分钟内可用 `request 请求ID --result` 读取。结果仅存在内存中。

[AI Agent Guide](MCP_AGENT_GUIDE.md)

## 为什么使用

- **统一入口：** MCP 客户端只需配置 `http://127.0.0.1:9000/mcp`。
- **多项目连接：** 自动发现运行中的 Unity Editor，按需连接项目；Coplay 为每个 MCP 客户端会话分别选择当前 Editor。
- **常驻安装**　首次连接时添加本地 UPM 引用，Unity 需要解析并加载一次。后续连接、断开和退出只控制通信。请保留本机包缓存，提交 Unity 项目前检查 `manifest.json` 和 `packages-lock.json` 中的本机路径。
- **沿用 Coplay 工具：** Unity 工具、工具发现和实例路由由 Coplay 提供，UnityRelay 负责本地连接生命周期。
- **离线分发：** Windows x64 离线包可包含 .NET、Python、Coplay 服务端和 Unity 包。

## 快速开始

### 使用 Windows 离线包

如 [Releases](https://github.com/TristinOrg/UnityRelay/releases) 页面提供 Windows x64 ZIP，下载并解压后运行 `UnityRelay.exe`。离线包用户无需单独安装 .NET、Python、`uv` 或 Git。

### 从源码运行

需要 Windows、.NET 8 SDK、Unity 2021.3 或更新版本，以及已将 `uvx` 加入 `PATH` 的 [uv](https://docs.astral.sh/uv/)。

```powershell
dotnet run --project src/UnityRelay.UI
```

1. 打开一个或多个 Unity 项目。
2. 在 UnityRelay 中选择项目并点击 **Connect**；其他项目重复此操作。
3. 点击界面的 **Copy**，把 MCP 地址配置到客户端：

```toml
[mcp_servers.unity_relay]
url = "http://127.0.0.1:9000/mcp"
enabled = true
```

4. 连接多个 Editor 时，先读取 `mcpforunity://instances`，再在**每个** MCP 客户端会话中调用 Coplay 的 `set_active_instance`，然后操作目标项目。

JSON 配置、多实例路由和手动 HTTP 调用示例见 [AI Agent Guide](MCP_AGENT_GUIDE.md)。

## 工作原理

```text
Codex / MCP 客户端 → 127.0.0.1:9000/mcp → UnityRelay
                                             ↓ 透明代理
                               127.0.0.1:8080 的 Coplay 服务
                                             ↓
                                  Unity Editor A · B · C
```

UnityRelay 目前仅支持 Windows，公开的 MCP 地址绑定在本机回环接口。项目固定使用 Coplay 10.3.0 的 Unity 包和对应服务端。不要在同一个客户端同时配置 UnityRelay 的 9000 端口和 Coplay 内部的 8080 端口，否则会出现重复的 Unity 工具。

## 构建与打包

```powershell
dotnet test UnityRelay.sln
dotnet build UnityRelay.sln --configuration Release
pwsh ./tools/build-offline.ps1
pwsh ./tools/test-offline.ps1
```

首次构建离线包前，需通过 UnityRelay 连接一次 Unity 项目，以缓存 Coplay Unity 包。脚本会在 `artifacts/` 生成 ZIP 和 SHA-256 文件。

## 路线图与参与

已实现功能和计划见 [ROADMAP.md](ROADMAP.md)。欢迎通过 [Issues](https://github.com/TristinOrg/UnityRelay/issues) 反馈问题、改进体验或参与翻译，也欢迎提交 PR。如果这个项目对你有帮助，给仓库点一个 Star 能让更多 Unity 开发者发现它。

## 许可证

本项目采用 MIT 许可证。Coplay MCP for Unity 由 Coplay 独立维护并按其仓库许可证发布。Unity 是 Unity Technologies 的商标，本项目与 Unity Technologies 无关联。
