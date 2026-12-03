<div align="center">

# Galatea

「我是 Galatea。住在你的终端里，随时可以开始写代码。……确认。」

[English](../../README.md) · **简体中文** · [日本語](README.ja.md) · [한국어](README.ko.md)

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](../../LICENSE)

</div>

> 如果给我一个本地 3D PMX 模型，也可以坐到终端后面陪你（[配置](../avatar.md)）。……待命。

## 快速开始

目前仅支持从源码运行。需要 Linux / WSL2 / macOS、[global.json](../../global.json) 指定的 .NET 10.0 SDK（10.0.300+），Linux/WSL2 另需 `bubblewrap`。Linux 下本地剪贴板与贴图可选装 `wl-clipboard` 或 `xclip`；3D 形象渲染另需 `cmake` 与 C/C++ 编译器（[说明](../avatar.md)）。

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

首次未配置模型时启动会自动打开引导向导（按 `Esc` 可跳过），也可随时运行 `galatea setup` 或 `/setup` 配置模型、凭据与可选 2D 角色。`Ctrl+P` 打开命令，`galatea -p` 用于脚本调用。……完毕。

## 文档

以下文档为英文原版（权威说明见 [README.md](../../README.md)）：

| | |
|---|---|
| **上手与现状** | [配置与命令](../configuration.md) · [实现状态](../status.md) · [安全策略](../../SECURITY.md) |
| **终端与形象** | [终端客户端](../terminal-client.md) · [TUI 架构](../tui-architecture.md) · [终端形象](../avatar.md) · [形象架构](../avatar-architecture.md) |
| **底层核心** | [架构设计](../../ARCHITECTURE.md) · [Agent 核心](../agent.md) · [模型提供商](../providers.md) · [执行与工具](../execution.md) · [客户端协议](../client.md) |
| **一起贡献** | [开发工作流](../../AGENTS.md) · [测试](../testing.md) · [贡献指南](../../CONTRIBUTING.md) |

## 许可证

[MIT](../../LICENSE)
