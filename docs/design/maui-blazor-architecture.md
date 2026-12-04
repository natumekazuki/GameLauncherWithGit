# MAUI Blazor アーキテクチャ設計（MVP）

更新日: 2026-02-25
対象: Windows 11 / .NET 9 / .NET MAUI Blazor Hybrid
利用開始は [README](../../README.md) を参照する。[MVP 要件](../要件定義.md)と[再開ロードマップ](resume-roadmap.md)は当時の設計・作業記録であり、現在の操作手順や未完了課題の一覧ではない。

## 1. 目的
- `docs/要件定義.md` のMVP要件を、MAUI Blazor Hybrid で実装可能な構成に落とし込む。
- UI（Blazor）と Windows 固有機能（タスクトレイ、Toast、自動起動）を疎結合に分離する。

## 2. 設計方針
- UI は Razor コンポーネントで実装し、状態更新はアプリケーションサービス経由で行う。
- Git 操作・監視・通知はインターフェース化し、テスト時に差し替え可能にする。
- Windows 固有機能は `Platforms/Windows` 側で実装し、共通層からは抽象インターフェースのみ参照する。
- 同期制御は「リポジトリ単位の単一実行 + デバウンス + 再実行フラグ」で競合を回避する。
- PC・記録Webを含む製品UIでは、成功・処理中・入力結果・失敗など、操作に伴うテキストの出現・変更・消失で、既存のボタン・入力・読んでいる本文の位置を上下左右に動かさない。不要な成功報告は出さず、空の通知帯や主操作に重なる通知も設けない。失敗の原因と回復は、対象を識別できる操作から必要時に開けるようにする。明示的なログ閲覧や、確定前の対象・影響の説明はこれと分ける。
- 通常時は画面の目的に必要な情報と操作だけを表示する。一覧の主目的はゲーム選択と起動、記録画面の主目的は話者・本文の閲覧と記録。正常状態や二次操作を全カード・全行に反復せず、すべてをアイコンに置き換えて残すこともしない。必要な二次操作は対象を選ぶなどの明示操作から、キーボードとタッチの両方で利用できるようにする。要対応と再試行、入力・元データ・認可を保ち、開閉時は読み上げ名とフォーカスの所在を明確にする。

## 3. 全体構成
```mermaid
flowchart LR
    UI["Blazor UI\n(Single Pane / GameGrid / Modal / Notification Dock)"] --> APP["Application Services\n(SyncOrchestrator / LauncherService)"]
    APP --> CORE["Domain/Core\n(Entities / Policies / State)"]
    APP --> INFRA["Infrastructure\n(Git / Watcher / Storage / Thumbnail)"]
    APP --> WIN["Windows Bridge\n(Tray / Toast / AutoStart)"]
    INFRA --> FS["FileSystem\n(FileSystem.AppDataDirectory / Repo Paths)"]
    INFRA --> GIT["git.exe"]
    WIN --> OS["Windows 11 APIs"]
```

## 4. コンポーネント責務
- `UI (Blazor)`
  - 単一ペインレイアウトでゲームカード表示、詳細モーダル、操作コマンド発行
  - ViewModel へのバインドと状態表示（待機/同期中/エラー）
  - 画面右下固定の通知領域で、操作結果とエラーを表示
  - ユーザー起点の非同期操作では、必要な処理中表示と重複実行の防止を担当の操作範囲に限る。無関係な操作を覆ったり、入力手段によって操作可能性を変えたりしない
  - 「設定」の「詳細」に通知履歴（時系列、全件コピー、履歴クリア、成功/失敗フィルタ）を提供
  - ゲーム一覧の「ヘルプ」で、アプリ全体の取扱説明を表示
  - Home ユーティリティバーの検索入力でゲームタイトルを即時絞り込み
  - 表紙・タイトルから作品の詳細を開き、対象の起動、シナリオ閲覧、ゲーム設定を選ぶ。カード左下でも起動でき、カード右下でピン留めを切り替える
  - 作品の詳細の「Git状態を更新」で、その作品に設定した関連リポジトリだけを `git status --porcelain --branch` で読み直す。同一リポジトリを使う登録には結果を共有し、他のリポジトリの状態は置き換えない。同期停止時の「同期を再開」は別の操作
  - Home の `+` / `-` でゲームカード表示サイズを即時変更し、設定へ反映
  - 「設定」でカードのタイトル表示と、詳細の同期状態表示を切り替える
  - Git 状態（clean/dirty/ahead/behind/diverged/error）は作品の詳細で確認できる。ahead/behind は手元の追跡ブランチとの比較で、送信先の受領確認ではない。カードには要対応や同期停止の操作を表示する
  - Git 状態の自動更新は `SyncDebounceSeconds` と同じ秒数でポーリング実行
  - ゲーム登録/編集は実行ファイル未設定でも保存可能とし、未設定ゲームの起動ボタンは無効化する
  - 作品詳細の「ブランチ操作（即時反映）」で、関連リポジトリのローカルブランチ一覧とリモート追跡ブランチ（`origin/*` など）を再読込して表示し、ブランチ切り替え、現在ブランチ起点の新規ブランチ作成を実行できる。ゲーム編集の保存・破棄とは独立する
  - ブランチ再読込時は `fetch --all --prune` を実行し、`refs/heads` と `refs/remotes` を収集する（`*/HEAD` は除外）
  - ドロップダウンでリモート追跡ブランチを選択して切り替える場合、対応するローカルブランチが未作成なら `checkout -b <local> --track <remote>` で作成・切り替えを行う
  - ゲーム編集の削除操作で、対象と残るデータを示して確認する。削除確定後、同じ同期先を使う別登録がなければ一覧再取得を待たずに監視を外す
  - 「設定」の「詳細」にログビューア（件数/レベル/キーワードフィルタ、更新、コピー）とログ運用・同期待機値の設定を提供
  - ログビューアは `repo/command/exitCode` を行内表示し、`detail/stdout/stderr` を折りたたみ表示する
- `SyncOrchestrator`
  - 監視イベント受信、デバウンス管理、同期ジョブ実行順序制御
  - `AutoCommitIntervalMinutes` と `AutoPushIntervalMinutes` は各0〜1440分の全体設定。0はその段の追加待機なし、両方0（旧設定で未指定を含む）は従来の同期経路
  - 正の間隔は作業ツリーごとの最初の未処理変更・未送信コミットから数え、後続の変更で延期しない。変更検知の待機や失敗後の再試行と異なる。後続イベントなしでも期限を処理し、未送信の間は同期成功と扱わない
  - 正の間隔では登録時にGitの作業ツリーと未送信を確認する。Home離脱でファイル監視を解除した後も、既に検知した処理は登録が残る限り続ける。期限・再試行の開始前に現在の登録を照合し、照合に失敗したときはGitを実行せず再試行する。アプリ再起動時は既存のGit状態から再検出し、専用の台帳は持たない
  - アプリのブランチ切り替えが成功すると、同じ物理作業ツリーの自動同期間隔を再照合する。変更検知の待機・送信期限・停止状態を維持し、ファイル内容が変わらない切り替えでも選択中の枝を確認する
  - HomeのGit状態、同期受付と排他、開始前の登録照合、トレイ一括の重複除去には同じ物理作業ツリーのキーを使う。ゲームの登録パスは入力を保持し、同じオブジェクトを共有する別作業ツリーは別対象とする
  - 失敗分類とリトライポリシー適用（指数バックオフ再試行、通知抑制、復旧通知）
  - pull は追跡設定（`branch.<name>.remote` / `branch.<name>.merge`）の有効値（`git config --get`）から組み立て、remote/branch を個別の引数として実行する
  - 両方0で処理する既存同期の push は `git push` 既定解決（`branch.<name>.pushRemote` / `remote.pushDefault` 等）を使う。間隔を設定した同期は現在のブランチの送信先を一つに特定し、他のrefを更新しない非強制の送信だけを実行する。保留・再試行の時刻を別ブランチや別の送信先に引き継がない
  - 間隔を設定した同期で送信先を一つに特定できない場合は、送信せず理由を通知する。ブランチを切り替えても元の未送信コミットは消えず、その枝へ戻ったときに再確認する
  - 間隔を設定した送信の受領確認と、Homeが表示するローカルの追跡状態は別。確認済み送信と同じURL・宛先ブランチを追跡する場合にだけ、その追跡refを一度取得する。取得失敗で送信結果を変更したり再送したりしない
  - `branch/config` 取得の「キー未設定（exit=1 かつ出力空）」時は upstream 未設定として pull をスキップする（それ以外の取得失敗は同期エラー）。push の判断は pull の追跡先と区別する
  - 同期結果（成功/失敗/停止）をリポジトリ単位の履歴ストアへ記録
  - 手動の予約受付と同期の結果を分ける。手動同期と明示的な再開は自動実行の間隔を待たない。競合停止は明示的な再開まで維持し、監視やトレイの一括同期では解除しない
- `LauncherService`
  - OS起動確定後、ゲーム別設定に従いアプリ寿命のシナリオ抽出管理元へ開始を依頼する。起動後の状態・履歴の保存や記録開始に失敗しても起動済みと報告し、失敗した処理を区別する。抽出の保存・分類・履歴・TXTとnative境界は[シナリオ抽出設計](scenario-extraction.md)に従う。
  - 起動前にセーブリンク（ジャンクション）を検証し、リンク先配下の全ファイルを読了して OneDrive 実体化を待つ
  - セーブリンク準備が1件でも失敗した場合はゲーム起動をブロックする
  - ゲーム起動前に `fetch` を実行し、リモート先行でなければ `add -A -> commit(差分時のみ)` を実行
  - その後 `pull --rebase --autostash <remote> <branch>` を実行（追跡設定がない場合は pull をスキップ）
  - unborn branch（初回コミット前）や upstream 未設定は専用判定で分離し、追跡情報取得コマンド自体の失敗は同期失敗として扱う
  - 失敗時の起動ブロックとログ導線制御
- `GitService`
  - Git 2.38.0 以降を使用し、登録対象の作業ツリールートを検証して、各 Git コマンドへそのルートだけの `safe.directory` を command scope で渡す
  - 引数を個別に渡し、UTF-8 の stdout / stderr と終了コードを収集する。失敗時の詳細はログビューアで確認できる
- `RepositoryWatcherService`
  - FileSystemWatcher で変更イベントを集約して通知
- `NotificationService`
  - Windows通知（`AppNotificationManager`）の発火と重複通知抑制
  - 通知API失敗時はログ出力へフォールバック
- `TrayService`
  - Win32トレイアイコン（`Shell_NotifyIcon`）で同期状態を表示（待機/同期中/エラー停止）
  - `Resources/TrayIcon/*.ico`（待機/同期中/エラー停止）を読み込み、状態に応じて切替表示する
  - アイコン読み込みに失敗した場合はシステム既定アイコンへフォールバックする
  - エラー停止時はトレイバルーンで注意喚起
  - 右クリックメニュー（すべて同期 / 設定 / ログを開く / 終了）を提供
  - `WM_CLOSE` 捕捉により「閉じる=非表示、終了=明示操作のみ」を実現
- `App (Single Instance)`
  - Windowsでは名前付き `Mutex` で単一インスタンスを保証する
  - 多重起動時は新規プロセスを終了し、既存インスタンスのトップレベルウィンドウを `ShowWindow(SW_RESTORE)` + `SetForegroundWindow` で前面復帰する
- `ThumbnailService`
  - 画像を長辺 512px の PNG に変換して `FileSystem.AppDataDirectory/thumbnails` に保存
- `PathPickerService`
  - 実行ファイル、サムネイル画像、関連リポジトリフォルダ、任意フォルダ（セーブリンク用）の選択をOSピッカー経由で提供
  - UI層から Windows API へ直接依存しないための抽象境界を維持
- `GameLibraryService`
  - ゲーム登録/更新/削除のアプリケーション操作を提供。登録時のゲーム情報とセーブリンク定義は同じSQLiteトランザクションで保存し、実リンクは作成しない
  - 削除時に `thumbnails` 配下の管理対象サムネイルをクリーンアップ
- `SaveLinkService`
  - ゲームごとのセーブリンク定義（複数）を保存/取得する
  - 起動前にリンクごとのジャンクション適用とリンク先読了処理を実行する
- `LocalSaveLinkOperator`
  - 既存セーブフォルダを退避してリンク先へ移行し、ジャンクションを作成する
  - リンク先配下の全ファイルを読了し、OneDrive のプレースホルダを実体化する
- `LogAccessService`
  - `MonochromeMemory.Log` を使って `FileSystem.AppDataDirectory/logs/app-events.jsonl` へ構造化エラーログを記録
  - 最新エラーログ/ログフォルダをOSシェルで開く
  - `app-events.jsonl` の直近ログを読み込み、レベル/キーワードで絞り込んでUIへ返す
  - `record.data` / `record.data.keyValues` から `repositoryId` / `command` / `exitCode` / `stdout` / `stderr` を抽出し、未設定時は `repo=` / `command=` / `exitCode=` のテキストをフォールバック解析する
  - 起動時にログメンテナンス（保持日数超過の削除、サイズ超過時ローテーション）を実行
- `AppSettingsService`
  - `FileSystem.AppDataDirectory/settings.json` を読込/保存し、同期/通知/ログ運用/カード表示設定/ウインドウサイズを管理。書込完了後にプロセス内の設定を確定する
- `SettingsPanelService`
  - トレイメニューなどUI外部から設定モーダルを開くためのイベントブリッジ
- `AutoStartService`
  - Windowsの自動起動設定を `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` で管理する
  - Windows の `StartupApproved` 状態を参照し、UI表示と実際の起動可否を一致させる
  - 有効化時は `StartupApproved` の既存無効フラグをクリアし、再起動後に起動できる状態へ復帰させる
  - MSIX環境は `explorer.exe shell:AppsFolder\<PackageFamilyName>!App`、Unpackaged環境は実行ファイル（必要時は `dotnet.exe <AppDllPath>`）を登録する
- `GameLibraryStore (SQLite)`
  - ゲーム設定（タイトル/実行ファイル/関連リポジトリ/サムネイルパス/状態/ピン留め）をSQLiteへ保存・読込
  - `GameSaveLinks` テーブルでセーブリンク定義（`LocalPath`、`TargetPath`、`EnsureOnLaunch`、`OrderNo`）を保存・読込
  - 並び順を `IsPinned DESC -> LastPlayedAt DESC -> Title` で返却
- `RepositorySyncHistoryStore (SQLite)`
  - 同期履歴（`RepositoryId`、`Status`、`StartedAt`、`FinishedAt`、`DurationMs`、`Command`、`Reason`）を保存
  - カード表示向けにリポジトリ単位で直近N件を取得

## 5. 同期フロー

以下は自動コミット・自動プッシュの追加間隔が両方0の基本経路である。どちらかが正の場合は[コンポーネント責務](#4-コンポーネント責務)の `SyncOrchestrator` に示すように、コミットと送信の期限を別々に扱う。

```mermaid
sequenceDiagram
    participant W as Watcher
    participant O as SyncOrchestrator
    participant G as GitService
    participant N as NotificationService

    W->>O: 変更イベント通知
    O->>O: デバウンス(Repo単位)
    O->>G: git fetch
    G-->>O: result
    O->>G: git pull --rebase --autostash
    G-->>O: result
    alt pull成功
        O->>G: git add -A
        G-->>O: result
        O->>G: git commit (差分時のみ)
        G-->>O: result
        O->>G: git push
        G-->>O: result
    else 一時失敗（ネットワーク/リモート不達など）
        O->>O: 指数バックオフで再試行予約
        O->>N: 初回失敗のみ通知（連続失敗は抑制）
    else 競合/致命的失敗
        O->>N: エラー停止通知
        O->>O: ErrorPausedへ遷移
    end
```

## 6. 起動ランチャーフロー
```mermaid
sequenceDiagram
    participant UI as GameCard
    participant L as LauncherService
    participant S as SaveLinkService
    participant G as GitService
    participant P as ProcessLauncher

    UI->>L: 起動要求(gameId)
    L->>S: セーブリンク検証/適用（ジャンクション）
    L->>S: リンク先全ファイル読了（OneDrive実体化）
    alt セーブリンク準備失敗
        L-->>UI: 起動中止 + 失敗理由表示
    else セーブリンク準備成功
    opt 関連リポジトリを設定済み
    L->>G: 関連リポジトリを fetch
    L->>G: remote ahead判定
    alt remote aheadでない
        L->>G: add/commit(差分時のみ)
    end
    L->>G: pull --rebase --autostash
    end
    alt 起動前処理成功
        L->>P: exe起動
        L-->>UI: 起動成功
    else 1件でも失敗
        L-->>UI: 起動中止 + ログ導線
    end
    end
```

## 7. 状態モデル
- リポジトリ同期状態
  - `Idle`: 待機
  - `Debouncing`: 変更待機
  - `Syncing`: 同期実行中
  - `ErrorPaused`: 競合などで自動同期停止
- ゲームカード状態
  - `Unknown`, `Syncing`, `Synced`, `Error`
- Git 可視化状態（作品詳細）
  - `NotConfigured`, `Unknown`, `Clean`, `Dirty`, `Ahead`, `Behind`, `Diverged`, `Error`
- ゲーム設定モデル
  - `ExecutablePath`: 実行ファイルパス（登録時は任意、起動時は必須）
  - `ThumbnailPath`: 生成済みサムネイル画像パス（任意）
  - `RelatedRepositoryPath`: 関連リポジトリフォルダ（任意、単一）
- セーブリンク設定モデル（ゲームごと複数）
  - `LocalPath`: ゲーム側セーブフォルダ（ジャンクション作成先）
  - `TargetPath`: 実データ保存先フォルダ（OneDrive 配下を想定）
  - `EnsureOnLaunch`: 起動前チェック対象フラグ

## 8. DI ライフサイクル（MVP）
| サービス | ライフサイクル | 理由 |
|---|---|---|
| SyncOrchestrator | Singleton | 監視と同期キューを全体で一元管理するため |
| RepositoryWatcherService | Singleton | FileSystemWatcher を重複生成しないため |
| RepositoryStateStore | Singleton | リポジトリ状態共有のため |
| NotificationService | Singleton | 通知抑制状態を共有するため |
| TrayService | Singleton | アプリ全体でトレイを単一管理するため |
| AppSettingsService | Singleton | `settings.json` の読込/保存と設定値参照を共有するため |
| SettingsPanelService | Singleton | トレイなど外部導線から設定モーダル表示要求を共有するため |
| AutoStartService | Singleton | Windows Runキーの自動起動設定を集約するため |
| LogAccessService | Singleton | ログ記録とログ表示導線を共有するため |
| LocalSaveLinkOperator | Singleton | ジャンクション作成/リンク先読了を共有するため |
| GitService | Transient | コマンド実行を独立単位で扱うため |
| ThumbnailService | Scoped | UI操作単位で生成しやすくするため |
| LauncherService | Scoped | 画面操作からの起動処理単位で扱うため |
| GameLibraryService | Scoped | 画面操作からのゲーム設定処理単位で扱うため |
| SaveLinkService | Scoped | 画面操作/起動前処理からセーブリンク管理を扱うため |

## 9. 永続化
- 通常の保存先: `FileSystem.AppDataDirectory`。開発・検証時に切り替える手順は[隔離したUI確認](../development.md#windows-での-ui-確認)を参照する。
- 保存対象
  - `game-library.db`: ゲーム設定（タイトル、実行ファイル、関連リポジトリ、サムネイルパス、状態、最終プレイ日時）
    - `GameSaveLinks` テーブル: ゲームごとのセーブリンク定義（`LocalPath`、`TargetPath`、`EnsureOnLaunch`、`OrderNo`）
    - `RepositorySyncHistory` テーブル: リポジトリ単位の同期履歴（最新50件/リポジトリ）
    - シナリオの本文・編集・区間などは[シナリオ抽出設計](scenario-extraction.md#保存と登録削除)を参照
  - `settings.json`: 同期/通知/ログ/表示設定（自動コミット・自動プッシュの間隔分、デバウンス秒、再試行初期秒、再試行最大秒、通知抑制秒、ログ保持日数、ログ最大サイズMB、カードサイズ%、カードタイトル表示、カード同期ステータス表示、ウインドウ幅、ウインドウ高さ）
  - `logs/app-events.jsonl`: 構造化エラーログ（MonochromeMemory.Log）
  - `logs/app-events-*.jsonl`: ローテーション済みログ
  - `thumbnails/*.png`: 変換済みサムネイル
  - `scenario-images/`: [シナリオ画像](scenario-extraction.md#手動スクリーンショットと分析用zip)
  - `scenario-mcp.json`: [MCPを設定した場合の待受設定と秘密鍵](scenario-mcp.md#設定と寿命)
- 資産
  - `Resources/AppIcon/appicon.svg` + `appiconfg.svg`: アプリ本体アイコン（ゲームパッドモチーフ）
  - `Resources/TrayIcon/tray-idle.ico`: 待機状態トレイアイコン
  - `Resources/TrayIcon/tray-syncing.ico`: 同期中トレイアイコン
  - `Resources/TrayIcon/tray-error.ico`: エラー停止トレイアイコン

## 10. エラーハンドリング方針
- 競合（rebase conflict）
  - 対象リポジトリを `ErrorPaused` に遷移し自動同期停止
  - Toast + トレイ + ログで通知
- オフライン/リモート不達
  - 同期ジョブを `Idle` に戻し、指数バックオフで自動再試行
  - 初回失敗と復旧時のみ通知（連続失敗は通知抑制）
- 認証/権限エラー
  - ガイド付きメッセージ（再ログイン、権限確認）を表示

## 11. テスト観点
- 同期: デバウンス、単一実行制御、同期順序、再実行フラグ。旧設定の互換、コミットと送信の独立期限、無変更・未送信の扱い、再登録と再起動からの再検出、競合停止と明示的な再開も確認する
- ランチャー: 起動前 pull 成功時のみ起動、失敗時ブロック
- セーブリンク: ジャンクション作成、既存フォルダ移行、リンク先全ファイル読了、読了失敗時の起動ブロック
- Windows連携: トレイ状態遷移、Toast 発火、自動起動設定
- サムネイル: 512px変換、PNG化、失敗時フォールバック
- ログビューア: JSONL破損行スキップ、フィルタ結果表示、`repo/command/exitCode` 表示、`detail/stdout/stderr` 折りたたみ、拡張メタデータ込みクリップボードコピー
- 通知センター: 通知追加順（最新優先）、上限200件、全件コピー/履歴クリア、成功/失敗フィルタ、通知ドックとの併用表示
- ログ運用: 保持日数削除、サイズ超過ローテーション
- 表示設定: カードサイズ変更の即時反映と再起動後復元
- 表示設定: タイトル/同期ステータス表示切替の即時反映と再起動後復元、サムネイルカード高さ追従
- ウインドウ設定: 初回起動時は既定サイズで開き、サイズ変更後は最後に使った幅/高さを再起動後に復元
- 同期履歴: 成功/失敗/停止と所要時間の記録
- 削除操作: 確認モーダル、SQLite削除、サムネイル削除、監視再構成
- ゲーム編集: 実行ファイル未設定で保存可能、未設定カードで起動ボタンが無効化されること
- 検索操作: タイトル部分一致の即時絞り込みと0件表示
- ピン操作: ピン留め状態更新とピン優先表示
- Git状態表示: 作品詳細から対象リポジトリのみ手動で再取得し、同一リポジトリを使う作品に反映。未設定・別リポジトリ・定期取得との競合を確認する。定期取得は `SyncDebounceSeconds` 間隔
- Help表示: 取扱説明モーダルの表示、Git状態一覧と推奨アクションの参照
- 処理中: ユーザー起点の遅延操作の重複防止、無関係な操作の利用、処理完了時の再操作
- 操作結果の表示: 保存・処理中・失敗・回復の前後で、同じ操作・入力・本文の描画座標とフォーカスを確認。PC・狭幅Webの通常画面と詳細を開いた画面を実描画で確認
- ブランチ操作: 作品詳細から即時反映の画面を開き、ローカル/リモート追跡ブランチ一覧再読込、切り替え（必要時は追跡ブランチ作成）、新規作成（作成後チェックアウト）の成功/失敗を確認

## 12. 実装ステータス（2026-02-07）

以下は当時の記録。現行の画面導線は「コンポーネント責務」を参照。

- 実装済み
  - MAUI Blazor Hybrid の初期スキャフォールド（`GameLauncherWithGit.sln` / `src/GameLauncherWithGit`）
  - `Domain` / `Application` / `Infrastructure` の基本フォルダとインターフェース
  - `GameLibraryStore` による SQLite 永続化（`game-library.db`）
  - DI 登録の初期実装
  - `GitService` の実装（`git` プロセス実行、stdout/stderr/exit code 取得）
  - `LauncherService` の実装（起動前 `fetch -> remote ahead判定 -> (必要時のみ)add/commit -> pull --rebase --autostash`、失敗時の起動ブロック）
  - ゲーム一覧カードUI（先頭の「+ 新規追加」カード、`▶ 起動`、`設定`、起動結果表示）
  - サイドバーを廃止し、`MainLayout` を1画面向けの単一ペイン構成に変更
  - ホーム画面のダークテーマ化（カード/モーダル/ボタン配色更新）
  - 通知/エラー表示を右下固定の通知ドックへ集約
  - 環境設定モーダルに通知センター追加（最新優先履歴、全件コピー、履歴クリア、成功/失敗フィルタ、200件上限）
  - ホーム画面に「環境設定」導線を追加（自動起動トグル、最新エラーログ/ログフォルダを開く）
  - ホーム画面に `Help` 導線を追加（基本操作、カードの見方、Git状態一覧、トラブル時導線）
  - Home ユーティリティバーにタイトル検索導線を追加（入力中に即時フィルタ）
  - Home ユーティリティバーに「Gitステータス更新」導線を追加（手動再取得）
  - Home ユーティリティバーにカードサイズ変更導線を追加（`+` / `-`、即時保存）
  - 環境設定にカード表示設定を追加（タイトル/同期ステータス切替、サムネイルカード高さ調整）
  - ゲームカードに Git 状態の視覚表示を追加（枠/背景色、手動更新 + `SyncDebounceSeconds` 間隔ポーリング）
  - Homeカードに同期履歴タイムライン（直近3件、所要時間/command/reason表示）を追加
  - カード操作にピン留め導線を追加（SQLite永続化、ピン優先並び）
  - 環境設定モーダルにログビューア追加（件数/レベル/キーワード、更新、コピー）
  - ログビューアで `repo/command/exitCode` の表示、`detail/stdout/stderr` の折りたたみ表示、拡張メタデータ込みコピーを実装
  - 環境設定にログ運用設定を追加（保持日数、最大サイズMB）
  - `settings.json` 永続化（同期/通知/ログ運用/カード表示設定）
  - ゲーム登録/編集モーダル（タイトル/実行ファイル/関連リポジトリ）
  - ゲーム編集モーダルにブランチ操作導線を追加（ローカル + リモート追跡ブランチドロップダウン、切り替え、作成して切り替え）
  - ゲーム登録/編集モーダルにセーブリンク管理を追加（複数リンク、ローカル/同期先フォルダ選択、起動前チェック対象フラグ）
  - `GameSaveLinks` テーブル永続化（ゲーム単位の置換保存、削除連動）
  - `SaveLinkService` / `LocalSaveLinkOperator` を追加（ジャンクション適用、既存フォルダ移行、リンク先全ファイル読了）
  - `LauncherService` の起動前処理にセーブリンク準備を追加（読了失敗時は起動ブロック）
  - ゲーム削除導線（確認モーダル + SQLite削除 + サムネイル削除）
  - ゲーム登録/編集モーダルのサムネイル画像選択（参照/解除）
  - `ThumbnailService` の実装（長辺512px・PNG変換、`FileSystem.AppDataDirectory/thumbnails` 保存）
  - サムネイル登録済みカードの表示モード切替（文字情報非表示、画像+操作ボタンのみ表示）
  - パス選択UI（実行ファイル参照、関連リポジトリフォルダ追加）
  - 単一リポジトリ選択UI（フォルダ選択/解除、手入力なし）
  - ゲーム登録/更新時の関連リポジトリ検証（`git rev-parse --is-inside-work-tree`）
  - アプリ起動時の Git 利用可否チェック（`git --version`）。未導入/起動不可時は Home でエラー表示し、ランチャーUIを非表示
  - RepositoryWatcherService の FileSystemWatcher 実装（登録/解除、変更イベント通知）
  - SyncOrchestrator の監視イベント購読、10秒デバウンス、リポジトリ単位の単一実行制御
  - SyncOrchestrator の同期本体（`fetch -> pull --rebase --autostash -> add -A -> status -> commit(差分時のみ) -> push`）
  - SyncOrchestrator の同期失敗時指数バックオフ再試行（初回失敗通知、連続失敗通知抑制、復旧通知）
  - pull/rebase 競合時の `ErrorPaused` 遷移、それ以外の同期失敗時の `Idle` 復帰
  - 監視キーのリポジトリパス統一（同一リポジトリ重複監視の抑止）
  - Home 初期化時/保存後の監視対象再構成（関連リポジトリごとに監視登録）
  - Home で `ErrorPaused` を検知したゲームカードに「再開」ボタンを表示し、手動で即時同期再開可能
  - NotificationService のWindows通知実装（重複抑制・失敗時フォールバック）
  - TrayService のトレイ状態表示実装（Win32 `Shell_NotifyIcon`）
  - AppIcon / TrayIcon のブランド資産反映（独自デザイン + 状態別トレイアイコン）
  - TrayService のトレイメニュー実装（今すぐ同期 / 設定 / ログを開く / 終了）
  - TrayService の `WM_CLOSE` 捕捉による常駐継続（閉じる時は非表示、終了は明示操作のみ）
  - SyncOrchestrator から通知/トレイ更新を連携（失敗通知と状態反映）
  - LogAccessService の `MonochromeMemory.Log` 連携（`app-events.jsonl` 出力）
  - `SettingsPanelService` によるトレイ→設定モーダル導線
  - Windows 実行/配布スクリプト（`scripts/run-local-unpackaged.ps1` / `scripts/publish-windows-msix.ps1`）
- 未実装
  - なし（MVP定義範囲）

## 13. Windows 配布モデル（Unpackaged / MSIX）
開発時のローカル実行は Unpackaged、配布時は MSIX を使用する。準備と実行は[Windows 開発環境](../development.md#windows-開発環境)、署名・サイドロード用の番号と配布前確認は[Windows 配布運用](windows-msix-keyvault-signing.md)を参照する。
