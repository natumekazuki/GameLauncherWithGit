# シナリオ MCP

## 利用開始

既定では無効です。Windows アプリを終了し、使用中のデータディレクトリを絶対パスで指定して、リポジトリのルートから実行します。

```powershell
pwsh -File scripts/configure-scenario-mcp.ps1 -DataDirectory 'C:\path\to\app-data' -Action Enable
```

1. 作成された `scenario-mcp.json` からキーを選びます。構造だけでよければ `StructureKey`、本文や画像も必要なら `FullKey` を使います。構造用でも区間ごとの話者名は読めます。
2. アプリを起動します。Streamable HTTP に対応したクライアントで `http://127.0.0.1:47831/mcp`（既定ポート）を開き、`Authorization: Bearer <選んだキー>` を設定します。
3. `scenario_games` で作品 ID を調べ、その ID を `scenario_snapshot` の `gameId` に渡します。

設定ファイルごと共有せず、キーはクライアントの認証設定にだけ入力してください。キーが漏れたらアプリを終了し、同じコマンドの `-Action Enable` を `-Action Rotate` に替えて更新します。使わなくなったら `-Action Disable` で無効にできます。
