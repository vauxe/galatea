<div align="center">

# Galatea

常驻后台、全程可控的本地终端 AI Agent。

[English](../../README.md) · **简体中文** · [日本語](README.ja.md) · [한국어](README.ko.md)

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](../../LICENSE)

</div>

> [!NOTE]
> 本文是 [README.md](../../README.md) 的简体中文版，英文原版与 `docs/` 技术文档为权威说明。当前实现缺口、兼容限制与验证边界见 [实现状态](../status.md)。

## 与众不同之处

- **关窗不中断** — 本地后台宿主在关闭终端后继续推进任务与子代理，随时可用 `galatea attach` 从一个或多个窗口重新接入。
- **可回退、可分叉、不悄悄重放** — 每轮对话与工具输出全部保存在本地，支持检索、对话回退和分叉。中断的外部操作会如实标为未知，绝不自动重放。
- **硬边界隔离** — Shell 命令默认运行在 [断网的系统工作区写沙箱](../execution.md#workspace-write-sandbox) 内，越界动作按 [权限策略](../configuration.md#permissions) 审查，外部文本永远无法提权。
- **可选 3D 形象** — 支持加载本地 PMX 模型，在终端界面后方实时渲染可交互角色（默认关闭，详见 [终端形象](../avatar.md)）。

## 快速开始

需要 Linux、WSL2 或 macOS，[global.json](../../global.json) 所选的稳定版 .NET 10.0 SDK（10.0.300 或更高版本），以及 Linux/WSL2 下的 `bubblewrap`（macOS 使用自带的 `/usr/bin/sandbox-exec`）。

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

1. 首次启动会在 [应用数据目录](../configuration.md#application-data) 生成 `config.json`。运行 `/config` 选择模型提供商（`anthropic`、`openai`、`openai-compat` 或 `chatgpt`）与模型。
2. 配置凭据后开启新会话。如果在宿主启动后才导出凭据变量，请重启宿主。详见 [模型提供商配置](../configuration.md#model-providers)。
3. 开始对话。按 `Ctrl+P` 搜索命令，输入 `/exit` 分离或退出，用 `galatea attach` 重新接入（完整命令见 [命令参考](../configuration.md#commands)）。

非交互场景可使用 `galatea -p`，管道输入、输出格式与会话选择见 [单次执行模式](../configuration.md#one-shot-execution)。

## 文档导航

下列技术文档均为英文原版：

| 主题 | 文档 |
|---|---|
| **入门与安全** | [配置与运维](../configuration.md) · [安全策略](../../SECURITY.md) |
| **设计与现状** | [架构设计](../../ARCHITECTURE.md) · [实现状态](../status.md) |
| **代理核心** | [Agent 核心契约](../agent.md) · [模型提供商](../providers.md) · [执行与工具](../execution.md) |
| **客户端与界面** | [客户端协议](../client.md) · [终端客户端](../terminal-client.md) · [TUI 架构](../tui-architecture.md) |
| **终端形象** | [终端形象上手](../avatar.md) · [形象渲染架构](../avatar-architecture.md) |
| **开发与贡献** | [开发工作流与检查](../../AGENTS.md) · [测试规范](../testing.md) · [贡献指南](../../CONTRIBUTING.md) |

## 许可证

[MIT](../../LICENSE)
