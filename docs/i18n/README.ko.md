<div align="center">

# Galatea

"난 Galatea. 네 터미널 안에서 언제든 코딩할 준비가 되어 있어. ……확인."

[English](../../README.md) · [简体中文](README.zh-CN.md) · [日本語](README.ja.md) · **한국어**

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](../../LICENSE)

</div>

> 로컬 3D PMX 모델을 주면 터미널 뒤에 앉아 있을 수도 있어([설정](../avatar.md)). ……대기 중.

## 빠른 시작

현재는 소스에서 실행. Linux, WSL2, macOS와 [global.json](../../global.json)의 .NET 10.0 SDK(10.0.300+), Linux/WSL2는 `bubblewrap` 필요. Linux 로컬 클립보드·이미지 붙여넣기는 `wl-clipboard` 또는 `xclip`. 3D 아바타 렌더러는 `cmake`와 C/C++ 컴파일러([자세히](../avatar.md)).

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

모델이 설정되지 않은 첫 실행 시 설정 마법사가 자동으로 열립니다(`Esc`로 건너뛰기). `galatea setup` 또는 `/setup`으로 모델, 인증, 2D 컴패니언을 설정할 수 있습니다. `Ctrl+P`는 명령어, `galatea -p`는 스크립트용. ……완료.

## 문서

아래 문서는 영문 원본(공식 기준은 [README.md](../../README.md)):

| | |
|---|---|
| **시작과 현황** | [Configuration & commands](../configuration.md) · [Implementation status](../status.md) · [Security](../../SECURITY.md) |
| **터미널과 아바타** | [Terminal client](../terminal-client.md) · [TUI architecture](../tui-architecture.md) · [Terminal avatar](../avatar.md) · [Avatar architecture](../avatar-architecture.md) |
| **코어** | [Architecture](../../ARCHITECTURE.md) · [Agent core](../agent.md) · [Providers](../providers.md) · [Execution](../execution.md) · [Client protocol](../client.md) |
| **함께 기여** | [Agent workflow](../../AGENTS.md) · [Testing](../testing.md) · [Contribution guide](../../CONTRIBUTING.md) |

## 라이선스

[MIT](../../LICENSE)
