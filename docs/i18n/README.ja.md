<div align="center">

# Galatea

バックグラウンドで動き続ける、ローカル実行のターミナル AI エージェント。

[English](../../README.md) · [简体中文](README.zh-CN.md) · **日本語** · [한국어](README.ko.md)

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](../../LICENSE)

</div>

> [!NOTE]
> 本ドキュメントは [README.md](../../README.md) の日本語版です。最新かつ正式な仕様は英語版と `docs/` 配下のドキュメントを参照してください。未実装箇所や検証範囲は [Implementation status](../status.md) に記載しています。

## Galatea の特徴

- **端末を閉じても継続** — ローカルのバックグラウンドホストがタスクとサブエージェントを実行し続け、`galatea attach` で複数ウィンドウからいつでも再接続できます。
- **巻き戻し・分岐・誠実な復旧** — すべての会話とツール出力をローカルに保存し、検索・会話の巻き戻し・フォークが可能です。中断された操作は暗黙に再実行せず、未確認（unknown）として扱います。
- **厳格なローカル境界** — シェルコマンドは既定で [ネットワークを遮断した OS ワークスペースサンドボックス](../execution.md#workspace-write-sandbox) 内で動作し、範囲外の操作には [権限ポリシー](../configuration.md#permissions)が適用されます。信頼できないテキストが権限を付与することはありません。
- **オプションの 3D アバター** — ローカルの PMX モデルを読み込み、ターミナル UI の背後にインタラクティブなキャラクターを描画できます（既定では無効。詳細は [Terminal avatar](../avatar.md)）。

## クイックスタート

Linux・WSL2・macOS、[global.json](../../global.json) に適合する安定版 .NET 10.0 SDK（10.0.300 以降）、および Linux/WSL2 では `bubblewrap` が必要です（macOS は `/usr/bin/sandbox-exec` を使用します）。

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

1. 初回起動時に [アプリケーションデータディレクトリ](../configuration.md#application-data) へ `config.json` が作成されます。`/config` でプロバイダー（`anthropic`、`openai`、`openai-compat`、`chatgpt`）とモデルを選択してください。
2. 認証情報を設定して、新しいセッションを開始します。ホストの起動後に環境変数を設定した場合は、ホストを再起動してください。手順は [Model providers](../configuration.md#model-providers) を参照してください。
3. チャットを開始します。`Ctrl+P` でコマンド検索、`/exit` で切断または終了、`galatea attach` で再接続できます（コマンド一覧は [commands](../configuration.md#commands) を参照）。

非対話実行には `galatea -p` を使用します。パイプ入力・出力形式・セッション選択は [Print mode](../configuration.md#one-shot-execution) を参照してください。

## ドキュメント

以下の技術ドキュメントは英語で提供されています。

| 分類 | ドキュメント |
|---|---|
| **基本とセキュリティ** | [Configuration and operation](../configuration.md) · [Security](../../SECURITY.md) |
| **設計と現状** | [Architecture](../../ARCHITECTURE.md) · [Implementation status](../status.md) |
| **エージェント** | [Agent core](../agent.md) · [Providers](../providers.md) · [Execution](../execution.md) |
| **インターフェース** | [Client protocol](../client.md) · [Terminal client](../terminal-client.md) · [TUI architecture](../tui-architecture.md) |
| **アバター** | [Terminal avatar](../avatar.md) · [Avatar architecture](../avatar-architecture.md) |
| **開発・コントリビュート** | [Agent workflow and checks](../../AGENTS.md) · [Testing](../testing.md) · [Contribution guide](../../CONTRIBUTING.md) |

## ライセンス

[MIT](../../LICENSE)
