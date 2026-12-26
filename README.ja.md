# UnityRelay

**1つのローカル MCP エンドポイントから、複数の Unity Editor へ。** 公式の [Coplay MCP for Unity](https://github.com/CoplayDev/unity-mcp) を通じて、Codex などの MCP クライアントを実行中の Unity プロジェクトに接続します。

[English](README.md) · [简体中文](README.zh-CN.md) · [日本語](README.ja.md)

![1つの UnityRelay が3つの Unity Editor に接続するイメージ](Docs/images/unity-relay-hero.png)

> この画像は機能を表すイラストであり、アプリのスクリーンショットではありません。

## CLI 自動化

新規ユーザーは導入済みプロジェクトに自動再接続します。新しいプロジェクトへの自動インストールは `auto-install on` で別途有効にします。`package status MyGame` で状態を確認し、更新や削除の前に切断してください。

CLI は既定で簡潔な JSON を返します。`--fields` で項目を選択し、`--max-chars` で長さを制限できます。完全な応答は `--raw` で取得できます。書き込みの再試行前にリクエスト ID と対象の状態を確認してください。

```powershell
.\unity-relay.cmd list
.\unity-relay.cmd context --all --fields scene,ready
.\unity-relay.cmd tools MyGame --search scene
.\unity-relay.cmd tools MyGame --params manage_scene
'{"action":"get_active"}' | .\unity-relay.cmd call MyGame manage_scene --args - --wait --fields path,isDirty
.\unity-relay.cmd request --last 3
.\unity-relay.cmd watch --all --once
```

`--search` でツール名を検索し、`--params` で引数の一覧、`--schema` で完全な定義を確認できます。`call --keep-result` を指定すると、2 分以内に `request ID --result` でメモリ上の結果を再取得できます。

[AI Agent Guide](MCP_AGENT_GUIDE.md)

## 主な特長

- **共通の接続先：** MCP クライアントには `http://127.0.0.1:9000/mcp` を設定するだけです。
- **複数プロジェクト：** 実行中の Unity Editor を検出し、必要なプロジェクトを接続できます。アクティブな Editor は Coplay が MCP クライアントのセッションごとに管理します。
- **常駐インストール**　初回接続時にローカル UPM 参照を追加します。再接続、切断、終了時は通信のみを制御します。パッケージキャッシュを保持し、プロジェクトを共有する前にマシン固有のパスを確認してください。
- **Coplay のツールを利用：** Unity のツール、ツール検出、インスタンスの切り替えは Coplay が担当し、UnityRelay はローカル接続のライフサイクルを管理します。
- **オフライン配布：** Windows x64 向けパッケージには .NET、Python、Coplay サーバー、Unity パッケージを同梱できます。

## クイックスタート

### Windows オフラインパッケージ

[Releases](https://github.com/TristinOrg/UnityRelay/releases) に Windows x64 ZIP がある場合は、ダウンロードして展開し、`UnityRelay.exe` を実行してください。オフラインパッケージの利用者は .NET、Python、`uv`、Git を別途インストールする必要がありません。

### ソースから実行

Windows、.NET 8 SDK、Unity 2021.3 以降、および `uvx` が `PATH` にある [uv](https://docs.astral.sh/uv/) が必要です。

```powershell
dotnet run --project src/UnityRelay.UI
```

1. Unity プロジェクトを1つ以上開きます。
2. UnityRelay でプロジェクトを選んで **Connect** をクリックします。他のプロジェクトも同様に接続します。
3. 画面の **Copy** で MCP 接続先をコピーし、クライアントに設定します。

```toml
[mcp_servers.unity_relay]
url = "http://127.0.0.1:9000/mcp"
enabled = true
```

4. 複数の Editor を接続した場合、`mcpforunity://instances` を読み取り、変更操作の前に**各** MCP クライアントのセッションで Coplay の `set_active_instance` を呼び出してください。

JSON 設定、複数インスタンスの切り替え、手動 HTTP 呼び出しの例は [AI Agent Guide](MCP_AGENT_GUIDE.md) を参照してください。

## 仕組み

```text
Codex / MCP クライアント → 127.0.0.1:9000/mcp → UnityRelay
                                                  ↓ 透過プロキシ
                                     Coplay サーバー (127.0.0.1:8080)
                                                  ↓
                                        Unity Editor A · B · C
```

UnityRelay は現在 Windows 専用で、公開 MCP エンドポイントはローカルホストにバインドされます。Coplay 10.3.0 の Unity パッケージと対応するサーバーを使用します。同じクライアントに UnityRelay の 9000 番ポートと Coplay 内部の 8080 番ポートを同時に設定すると、Unity ツールが重複します。

## ビルドとパッケージ作成

```powershell
dotnet test UnityRelay.sln
dotnet build UnityRelay.sln --configuration Release
pwsh ./tools/build-offline.ps1
pwsh ./tools/test-offline.ps1
```

オフラインパッケージの作成前に、UnityRelay から Unity プロジェクトを一度接続して Coplay Unity パッケージをキャッシュしてください。ZIP と SHA-256 ファイルは `artifacts/` に生成されます。

## 開発状況と参加方法

実装済みの機能と今後の予定は [ROADMAP.md](ROADMAP.md) をご覧ください。[Issues](https://github.com/TristinOrg/UnityRelay/issues) での不具合報告、使い勝手や翻訳への提案、PR を歓迎します。役に立った場合は Star を付けていただけると、ほかの Unity 開発者にも見つけてもらいやすくなります。

## ライセンス

MIT。Coplay MCP for Unity は Coplay が別途保守し、同リポジトリのライセンスで提供しています。Unity は Unity Technologies の商標であり、本プロジェクトは Unity Technologies と提携していません。
