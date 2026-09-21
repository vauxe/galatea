# Galatea

Galatea is a self-hosted AI agent that uses tools to complete tasks. It saves
conversations and action history so it can resume work after a restart.

It supports local files, Docker Sandbox commands, Skills, MCP tools, and
subagents. Models connect through OpenAI, Anthropic, compatible endpoints,
or ChatGPT/Codex authentication. See [implementation status](docs/status.md)
for the difference between current capabilities and the design.

## Quick start

Install the .NET SDK pinned by `global.json`, then run from the repository root:

```sh
dotnet restore galatea.slnx --locked-mode
dotnet build galatea.slnx --no-restore -v quiet -graphBuild -m:1
dotnet run --project src/Galatea.App --no-build
```

First launch initializes the [application data directory](docs/layout-and-config.md#application-data)
with a local echo model that needs no credentials. Enter a line to receive a
JSONL reply; press Ctrl-D on an empty line to exit (Ctrl-Z then Enter on Windows).
Run again to start a new conversation with existing data retained, or use
`--thread <thread-id>` to resume one.

For [a real model](docs/operations.md#use-a-real-model-provider) or
[file access](docs/operations.md#give-the-agent-local-file-access), see the
operations guide.

## Documentation

- Start here: [operations](docs/operations.md),
  [configuration](docs/layout-and-config.md), [security](SECURITY.md).
- Design: [architecture](ARCHITECTURE.md), [implementation status](docs/status.md),
  [refactoring plan](docs/refactoring-plan.md), [evaluation](docs/evaluation.md).
- Model loop: [context and memory](docs/memory.md),
  [providers](docs/providers.md), [tools](docs/tool-interface.md).
- Execution: [delegation](docs/subagents.md), [shell](docs/shell.md),
  [process and network boundary](docs/sandbox.md).
- Interface: [client protocol and terminal](docs/client.md).

Contributing: [workflow and checks](AGENTS.md), [contribution guide](CONTRIBUTING.md).
