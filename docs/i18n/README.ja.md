<div align="center">

# Galatea

「わたしは Galatea。あなたのターミナルで、いつでもコードを書ける。……確認。」

[English](../../README.md) · [简体中文](README.zh-CN.md) · **日本語** · [한국어](README.ko.md)

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](../../LICENSE)

</div>

> ローカルの 3D PMX モデルを渡してくれれば、ターミナルの奥にも座れる（[設定](../avatar.md)）。……待機中。

## クイックスタート

現在はソースから実行。Linux・WSL2・macOS、[global.json](../../global.json) の .NET 10.0 SDK（10.0.300+）、Linux/WSL2 では `bubblewrap` が必要。Linux のローカルクリップボード・画像貼り付けは `wl-clipboard` または `xclip`。3D アバター描画は `cmake` と C/C++ コンパイラ（[詳細](../avatar.md)）。

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

モデル未設定の初回起動時はセットアップウィザードが自動で開きます（`Esc` でスキップ可能）。`galatea setup` または `/setup` でモデル・認証・2D コンパニオンを設定できます。`Ctrl+P` でコマンド、`galatea -p` でスクリプト実行。……完了。

## ドキュメント

以下は英語ドキュメント（正式版は [README.md](../../README.md)）：

| | |
|---|---|
| **基本と進捗** | [Configuration & commands](../configuration.md) · [Implementation status](../status.md) · [Security](../../SECURITY.md) |
| **端末とアバター** | [Terminal client](../terminal-client.md) · [TUI architecture](../tui-architecture.md) · [Terminal avatar](../avatar.md) · [Avatar architecture](../avatar-architecture.md) |
| **コア** | [Architecture](../../ARCHITECTURE.md) · [Agent core](../agent.md) · [Providers](../providers.md) · [Execution](../execution.md) · [Client protocol](../client.md) |
| **コントリビュート** | [Agent workflow](../../AGENTS.md) · [Testing](../testing.md) · [Contribution guide](../../CONTRIBUTING.md) |

## ライセンス

[MIT](../../LICENSE)
