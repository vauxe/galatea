<div align="center">

# Galatea

백그라운드에서 계속 실행되는 로컬 터미널 AI 에이전트.

[English](../../README.md) · [简体中文](README.zh-CN.md) · [日本語](README.ja.md) · **한국어**

[![CI](https://github.com/vauxe/galatea/actions/workflows/ci.yml/badge.svg)](https://github.com/vauxe/galatea/actions/workflows/ci.yml)
![.NET 10 / F#](https://img.shields.io/badge/.NET%2010-F%23-512BD4?style=flat)
![Platforms](https://img.shields.io/badge/platform-Linux%20%7C%20WSL2%20%7C%20macOS-0969da?style=flat)
[![License: MIT](https://img.shields.io/badge/license-MIT-2ea44f?style=flat)](../../LICENSE)

</div>

> [!NOTE]
> 이 문서는 [README.md](../../README.md)의 한국어 번역본이며, 영문 원본과 `docs/` 기술 문서가 공식 기준입니다. 현재 미구현 사항과 검증 범위는 [Implementation status](../status.md)에서 확인할 수 있습니다.

## Galatea를 쓰는 이유

- **터미널을 닫아도 작업 유지** — 로컬 백그라운드 호스트가 작업과 서브에이전트를 계속 실행하며, `galatea attach`로 하나 이상의 창에서 언제든 다시 연결할 수 있습니다.
- **되감기, 분기, 정직한 복구** — 모든 대화와 도구 출력을 로컬에 보관해 검색·대화 되감기·분기를 지원합니다. 중단된 작업은 몰래 재실행하지 않고 미확인(unknown) 상태로 기록합니다.
- **단단한 로컬 경계** — 셸 명령은 기본적으로 [네트워크를 차단한 OS 워크스페이스 샌드박스](../execution.md#workspace-write-sandbox) 안에서 실행되고, 범위를 벗어나는 작업에는 [권한 정책](../configuration.md#permissions)을 적용하며, 신뢰할 수 없는 텍스트는 권한을 부여할 수 없습니다.
- **선택형 3D 아바타** — 로컬 PMX 모델을 불러와 터미널 UI 뒤에 인터랙티브 캐릭터를 렌더링할 수 있습니다(기본 비활성화, 자세한 내용은 [Terminal avatar](../avatar.md)).

## 빠른 시작

Linux, WSL2 또는 macOS와 [global.json](../../global.json)에 맞는 안정 버전의 .NET 10.0 SDK(10.0.300 이상)가 필요하며, Linux/WSL2에서는 `bubblewrap`을 설치해야 합니다(macOS는 내장 `/usr/bin/sandbox-exec` 사용).

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild
dotnet run --project src/Galatea.App --no-build
```

1. 처음 실행하면 [애플리케이션 데이터 디렉터리](../configuration.md#application-data)에 `config.json`이 생성됩니다. `/config`에서 프로바이더(`anthropic`, `openai`, `openai-compat`, `chatgpt`)와 모델을 선택합니다.
2. 인증 정보를 설정한 뒤 새 세션을 시작합니다. 호스트를 시작한 뒤 인증 환경 변수를 설정했다면 호스트를 다시 시작하세요. 자세한 내용은 [Model providers](../configuration.md#model-providers)를 참고하세요.
3. 대화를 시작합니다. `Ctrl+P`로 명령을 검색하고, `/exit`로 분리하거나 종료하며, `galatea attach`로 다시 연결할 수 있습니다(전체 명령은 [commands](../configuration.md#commands) 참고).

비대화형 실행에는 `galatea -p`를 사용합니다. 파이프 입력, 출력 형식, 세션 선택은 [Print mode](../configuration.md#one-shot-execution)를 참고하세요.

## 문서 안내

아래 기술 문서는 영문으로 제공됩니다.

| 영역 | 문서 |
|---|---|
| **시작 및 보안** | [Configuration and operation](../configuration.md) · [Security](../../SECURITY.md) |
| **설계 및 현황** | [Architecture](../../ARCHITECTURE.md) · [Implementation status](../status.md) |
| **에이전트** | [Agent core](../agent.md) · [Providers](../providers.md) · [Execution](../execution.md) |
| **인터페이스** | [Client protocol](../client.md) · [Terminal client](../terminal-client.md) · [TUI architecture](../tui-architecture.md) |
| **아바타** | [Terminal avatar](../avatar.md) · [Avatar architecture](../avatar-architecture.md) |
| **기여 안내** | [Agent workflow and checks](../../AGENTS.md) · [Testing](../testing.md) · [Contribution guide](../../CONTRIBUTING.md) |

## 라이선스

[MIT](../../LICENSE)
