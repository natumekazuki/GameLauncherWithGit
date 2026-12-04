# 開発・リリース運用

## Windows 開発環境

Windows、.NET 9 の MAUI 開発環境、PowerShell 7、Git 2.38.0 以降が必要です。ネイティブ部品のビルドには Visual Studio 2022 の C++ x86/x64 ツール、C++ ATL、Windows SDK、CMake を用意します。

Git チェックアウトの初回は、リポジトリのルートで次を実行します。サブモジュールとネイティブ依存の取得にはネットワークが必要です。

```powershell
git submodule update --init --recursive
./scripts/build-luna-native.ps1
pwsh -File scripts/run-local-unpackaged.ps1 -BuildOnly
```

配布ソースからビルドする場合は、サブモジュールとネイティブ依存を同梱した Release 添付の `GameLauncherWithGit-vX.Y.Z[-preview.N]-source.zip` を使います。GitHub が自動生成するソース ZIP では代用できません。展開先で次を実行します。NuGet と .NET ワークロードの取得にはネットワークが必要です。

```powershell
./scripts/build-luna-native.ps1
dotnet build src/GameLauncherWithGit/GameLauncherWithGit.csproj -f net9.0-windows10.0.19041.0 -c Release
```

## Windows での UI 確認

実データや実リモートを使わず、アプリの保存先と WebView2 を分けて起動します。

```powershell
$env:GAMELAUNCHER_DATA_DIRECTORY = Join-Path ([System.IO.Path]::GetTempPath()) ("GameLauncherWithGit-ui-" + [guid]::NewGuid().ToString("N"))
$env:WEBVIEW2_USER_DATA_FOLDER = Join-Path $env:GAMELAUNCHER_DATA_DIRECTORY "webview2"
pwsh -File scripts/run-local-unpackaged.ps1
```

保存先を指定しないと、通常のデータで起動して登録済みリポジトリを監視・同期します。保存先を分けると単一起動制御が無効になるため、同じ検証先で複数起動しないでください。Windows の自動起動設定は保存先を分けても共有されるため、変更しないでください。

一覧表示だけならタイトルのみの登録で確認できます。自動確認には合成データと非表示の描画経路を使い、画像を共有する前にパスや個人情報が写っていないか確認します。画面変更は [製品 UI の設計方針](design/maui-blazor-architecture.md#2-設計方針) に従い、変更前後の実描画と操作を確認します。合成データの結果は、実ゲームの取得精度や長時間の動作を保証しません。

## テスト

以下は実ユーザー DB を使わず実行できます。MCP の設定スクリプトのテストには PowerShell 7 が必要です。

```powershell
dotnet test tests/GameLauncherWithGit.Capture.Tests
dotnet test tests/GameLauncherWithGit.Mcp.Tests
```

## 課題と対応予定

- [GitHub Issues](https://github.com/natumekazuki/GameLauncherWithGit/issues) で課題を管理し、重複は既存の Issue にまとめます。データの安全性や主要な同期動作に関わるものを優先します。
- 対応版が決まった課題は `vX.Y.Z` の Milestone に割り当てます。未指定の課題は対応版未定とします。範囲決定時と公開前に、対象版の未完了課題と関連する未割当課題を確認し、延期理由と引継ぎ先を Issue に残します。
- 対応した Issue は `main` に反映し、必要な確認を終えてから閉じます。重複や不採用は理由を残して閉じます。Milestone は公開後、残った課題を整理してから閉じます。

## 互換性とデータ保護

ゲーム登録、関連リポジトリ、セーブリンク、アプリ設定、サムネイル、セーブデータ、同期先および適用済みのデータ移行は、利用中のデータとその意味を保ちます。公開タグがなくても実際に使われているデータは対象です。開発中の仕様との互換性を一律には維持しません。データを失う、または利用できなくなる場合は、メジャーバージョンを上げるだけで実施せず、影響と対応方法を示して承認を得ます。

## 公開

正式版は `X.Y.Z` とし、互換性を壊す変更はメジャー、互換性を保つ機能追加・改善はマイナー、不具合修正・内部改善・依存更新・文書変更はパッチを上げます。番号とパッケージの更新は [Windows 配布のチェックリスト](design/windows-msix-keyvault-signing.md#7-バージョン更新チェックリスト) に従います。

- **正式版**は作業ブランチで番号を更新し、`main` に統合します。確認を終えた `main` のコミットに `vX.Y.Z` タグを付け、同じタグで GitHub Release を作成します。
- **プレビュー**は作業ブランチの確定コミットに `vX.Y.Z-preview.N`（`N` は 1 から増加）を付け、GitHub Release で Prerelease・非 Latest として公開します。プレビューのために `main` へ統合しません。プレビューでも利用中のデータを保護します。
- リリースノートは `docs/releases/` に置き、変更内容、互換性・移行・利用・安全への影響と既知の制限を書きます。文書やソースへのリンクは公開版の完全なコミットハッシュで固定します。ビルド、動作、配布物の確認結果と未確認範囲は、公開コミットと対応づけて別に記録します。
- MSIX とともに、ビルドに必要なサブモジュール、ネイティブ依存、ライセンスと手順を含む対応ソースを配布します。公開済みタグやパッケージは差し替えません。同名タグがリモートと食い違う場合は強制更新せず、原因と対応を確認します。

この手順は Issue・Milestone の更新、push、統合、タグ操作、公開の実行許可を兼ねません。
