# シナリオ MCP

## 利用開始

既定では無効。Windows アプリを終了し、使用中のデータディレクトリを絶対パスで指定して、リポジトリのルートから次を実行する。データディレクトリはアプリの実行形態によって異なる。検証には[隔離したデータディレクトリ](../development.md#windows-での-ui-確認)を使う。

```powershell
pwsh -File scripts/configure-scenario-mcp.ps1 -DataDirectory 'C:\path\to\app-data' -Action Enable
```

1. `scenario-mcp.json` が作成されたら、必要な権限のキーを選ぶ。全資料が不要なクライアントには `StructureKey` のみを設定する。スクリプトはキーを表示しない。
2. アプリを起動し、クライアントに `http://127.0.0.1:47831/mcp`（ポート未変更時）と `Authorization: Bearer <選んだキー>` を設定する。Streamable HTTP と Bearer ヘッダーの手動設定に対応するクライアントが必要。OAuth 専用クライアントには対応しない。
3. `scenario_games` で作品IDを調べ、`scenario_snapshot` で資料を読む。画面と同じフロー図は [`scenario_range_flow`](#フロー図を読む) で取得する。枝別の資料は[ブランチ別の記録を読む](#ブランチ別の記録を読む)を参照する。

停止中に同じスクリプトを `-Action Rotate` で実行すると両キーを更新し、`-Action Disable` で無効化する。いずれも次回起動時に反映する。キーをプロンプト、コマンド履歴、リポジトリ、共有設定、問い合わせ記録に貼り付けない。

## 認証と二権限

各 HTTP 要求に `Authorization: Bearer <APIキー>` が必要。キーがないか不正なら 401 を返す。Host はループバックと実際の待受ポートに限る。Origin がある場合は同じポートのループバック HTTP に限る。CORS、外部待受、旧 SSE には対応しない。

- `StructureKey` ではフローの構造と接続、出現位置、タグ、範囲、分類、添付画像の一覧、区間ごとの話者名と件数を取得できる。本文や抜粋、各出現や `graph` の個別話者、画像本体やサムネイルの項目は返さない。本文と話者の検索も、一致の有無から内容を推測できるため利用できない。
- `FullKey` では本文、個別の話者、画像本体も取得できる。

権限は要求ごとのキーで決まり、ツール引数、URI、対象 ID、MCP セッション ID では変わらない。MCP セッションや再送ストリームは提供しない。

この権限は API に限る。設定ファイルを読める利用者はキーを取得できるため、ファイルやシェル、SSH へのアクセスは別に管理する。アプリはキーの配送やクライアント側の保管、OAuth の自動検出や認可を提供しない。

## 共通 snapshot と参照

同じ資料版と選択結果なら、対象 ID、`version`、`selectionVersion` は権限や出力形式が変わっても同じ。ID は取得した資料版と組にして使い、訂正・削除後に古い参照を別の本文へ付け替えない。手動の `sceneFlow` と観測結果の `graph` の違い、場面やタグの絞り込みは[手動場面フロー](scenario-extraction.md#手動場面フロー)を参照。

`ranges[]` の `speakerCounts: [{speakerName, dialogueCount}]` と `unknownSpeakerDialogueCount` は両方のキーで同じ値を返す。数え方は[区間話者集計](scenario-extraction.md#区間話者集計)を参照。資料、区間の直接参照、リソースで同じ集計を使う。ZIP では `material.json.ranges` にあり、`manifest.json` の `ranges` は位置・タグ・収録範囲の索引。

作品・取得回・分類・区間などの数値 ID は、入出力とも正の整数を表す十進文字列で扱う。`"9007199254740993"` のような ID も JSON の数値に変換しない。受信連番、原文内の UTF-16 の位置と長さ、版番号は数値。返された `source` と `version` はそのまま次の要求に渡せる。

`selectionVersion` は、選択結果の `occurrenceIds`、`rangeIds`、`sceneIds`、`tagIds` を並び順ごと表す。条件が異なっても四つの ID 列が同じなら選択結果は同じ。選択結果を指定する要求では、資料の `version` と一緒に返された値を使う。

`scenario_snapshot` は選択した資料を返す。`scenario_export_json` は同じ JSON を返し、サーバー側にファイルを書かない。`scenario_by_id` は `collection` と ID を指定する。場面とタグの ID は `sceneFlow` の `scenes` と `tags` から取る。`scenario_by_source` は本文断片ではなく元の出現参照を指定する。直接参照にも同じ権限と選択範囲が適用され、版が異なる場合や対象が選択外の場合はエラーになる。ZIP は [PC の書き出し](scenario-extraction.md#書き出し)を使う。

リソース URI `scenario://material/{gameId}/{revision}/{matchingRevision}` は記録先全体の資料を返す。`scenario://item/{gameId}/{revision}/{matchingRevision}/{collection}/{id}` はその中の対象を返す。絞り込みにはツールの `selection` 引数を使う。

### ブランチ別の記録を読む

`scenario_games` は作品 ID の一覧を返す。`scenario_history_scopes` に作品 ID を渡すと、保存済みの記録範囲ごとの `captureGameId` と `branchRef` を返す。リポジトリのパス、作品名、本文は返さない。ブランチ情報のない記録は `branchRef` が `null` で、元の ID は変わらない。この呼び出しは記録範囲を作成しない。

返された `captureGameId` を資料やフロー図を読むツールの `gameId` として渡す。版、出現位置、画像はその記録範囲に属し、別の記録範囲には使えない。

## フロー図を読む

`scenario_range_flow({ "gameId": "<captureGameId>" })` は、PC・記録Webの「フロー」で使う現在の図を、指定した記録範囲全体について返す。保存した矢印の追加・削除や箱のマージを含む。保存前の下書きは含めない。

両方のキーで、図ごとの箱の並び（`charts`）、箱の名前と元の本文範囲（`nodes[].sources`）、矢印（`edges`）を同じように取得できる。元の本文範囲は開始を含み、終了を含まない。本文や画像が必要な場合は、FullKey で通常の資料取得を使う。

`version.observation` は元の資料版、`version.edit` は図の保存で進む版。照合が完了しているかは `matchingComplete` で分かる。この図は、資料の観測経路（`graph`）や手動場面（`sceneFlow`）とは別。

## 画像境界

画像本体は FullKey でのみ取得できる。`scenario_image` には記録先、選択条件、資料版、選択版、出現 ID、画像 ID を渡す。`scenario_image_by_source` では出現 ID の代わりに元の出現参照を使う。全体選択にはリソース URI `scenario://image/{gameId}/{revision}/{matchingRevision}/{occurrenceId}/{imageId}` も使える。指定した版と選択内の出現に添付された PNG だけを返す。ファイルパスは受け付けず、公開もしない。

## 設定と寿命

設定はアプリのデータディレクトリの `scenario-mcp.json` に置く。項目は `Enabled`、`Port`、`StructureKey`、`FullKey`。二つのキーには異なる 256 ビットの十六進文字列が必要。設定がない、不正、またはポートが使用中の場合は MCP を起動せず、アプリ本体は起動する。設定内容、HTTP ヘッダー、秘密はコンソール、ログ、エラー本文に出さない。

`Enable` は既存設定を上書きしない。ポートを変える場合は `Rotate` の `-Port`、または停止中の設定編集を使う。

MCP は Windows アプリの起動中に利用できる。独立したサービスの登録や OS・ネットワーク設定の変更は不要。

Windows での ASP.NET Core ランタイムの同梱・更新方針は[Windows 配布運用](windows-msix-keyvault-signing.md#5-運用上の注意)に従う。

## 一次資料

- [公式 C# SDK transport](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/docs/concepts/transports/transports.md)
- [公式 C# SDK resources](https://github.com/modelcontextprotocol/csharp-sdk/blob/main/docs/concepts/resources/resources.md)
- [.NET の配布形式](https://learn.microsoft.com/dotnet/core/deploying/)
