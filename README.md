# GameLauncherWithGit

GameLauncherWithGit は、Windows でゲームを登録・起動し、Git でセーブデータなどを同期するランチャーです。対応するゲームでは、プレイ中のシナリオ本文と話者を記録し、画像や区間と一緒に振り返れます。

## インストール

[GitHub Releases](https://github.com/natumekazuki/GameLauncherWithGit/releases) から配布用の MSIX をダウンロードしてインストールします。証明書のエラーが出た場合は、[インストール時の対処手順](docs/design/windows-msix-keyvault-signing.md#47-0x800b0109ルート証明書未信頼対処)を参照してください。

## 使い始める

1. 「ゲーム追加」でタイトルと実行ファイルを登録し、作品の詳細から起動します。
2. Git で同期する場合は、Git 2.38.0 以降を用意し、作品にローカルの作業ツリーを登録します。変更監視と同期の対象になるため、フォルダ・ブランチ・送信先を確認してから登録してください。HTTPS の認証情報は URL に含めず、Git Credential Helper などを使ってください。
3. シナリオを記録する場合は、作品の詳細から「シナリオを見る」を開きます。ゲームのプロセスにフックを組み込むため、信頼できるゲームだけに接続してください。すべての作品への対応や本文の完全取得は保証しません。

## 関連ドキュメント

- セーブデータ：[Git 同期の仕組み](docs/design/maui-blazor-architecture.md#5-同期フロー)、[セーブリンク](docs/design/game-save-link-manager.md)
- シナリオ：[記録・書き出し](docs/design/scenario-extraction.md)、[記録Webの接続](docs/design/scenario-extraction.md#記録webの接続)、[シナリオ MCP](docs/design/scenario-mcp.md)
- 開発：[Windows でのビルド・検証とリリース運用](docs/development.md)

## ライセンス

本体は GPL-3.0-only です。[LICENSE](LICENSE) を参照してください。第三者部品は [Third-party notices](THIRD-PARTY-NOTICES.md) を参照してください。
