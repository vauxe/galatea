# Galatea - Agent Guide

Read [ARCHITECTURE.md](ARCHITECTURE.md) before changing code. It is the design derivation; the F# types are the executable spec. [README.md](README.md) is the short overview.

## Non-Negotiable Shape

- **The body animates; the model cognizes.** Keep `decide` and `assemble` pure and total. Runtime code routes and records; it does not reason for the model.
- **No default ceiling.** A reply with tool calls continues after the join; a reply with no calls rests. Cost/latency caps are deployment knobs, not body defaults.
- **One effect table.** Effects are `Think` and `Invoke`. Speaking is reply text surfaced by the shell, not an effect. Do not add `Express`, `Cease`, `Remember`, `Wake`, `Fork`, or another special effect.
- **All acts are tools behind `Invoke`.** World reach, memory writes, `recall`, `status`, `wake`, skill reading, and `spawn` all use the same tool path.
- **Self/inward tools are built in.** Do not gate `recall`, `status`, `find_tool`, memory tools, `wake`, or skill reading through world `Capability`. Capabilities bound world effects only.
- **Honor by default.** The build wires no approver, critic, guardrail, reset path, or body-side profile setter. A deployment that wants override adds it at the edge.
- **One writer per store.** The loop is the store writer. Parallel work is `spawn`, not kernel parallel cognition.
- **Lossless record, curated head.** The ledger is append-only. Memory/profile files are the current head, rebuilt from journaled memory edits when possible. Never silently erase or return corrupt state as empty.
- **Honest boundary.** Missing/refused/timed-out tool answers are `Answered(... Refused ...)`; a tool's own failed result stays `Answered(... Returned ...)`. Only a model call with no honest reply is `Faulted`. Never fabricate success.
- **No disposition in code.** Persona, goals, care, warmth, and refusal live in the model plus seed/profile, not in runtime machinery.

## Conventions

- Core and shell are F#. C# is only for a future Unity face.
- Developer docs and code comments are English, neutral, and mechanism-focused. Say model, loop, record, agent, body; do not use gendered or anthropomorphic developer prose.
- `seed/constitution.md` is the exception: it is first-person seed text for the agent.
- Prefer removing concepts to adding features. Correct, concise, elegant.
- Add capability by adding a tool behind `Invoke`, not by changing core shape.

## Build, Test, Run

```sh
./run-tests.sh
./run-tests.sh --filter-test-list unit
dotnet run --project tests/Galatea.Core.Tests
dotnet run --project tests/Galatea.Runtime.Tests
dotnet run --project tests/Galatea.App.Tests
dotnet run --project src/Galatea.App [-- <store-dir>]
```

Test kinds:

- `unit`: pure, fast, CI-suitable.
- `integration`: real filesystem/process/local HTTP.
- `e2e`: whole wired body with scripted or fake mind.
- `live`: ignored unless explicitly enabled. Use `GALATEA_E2E_LLM=1` + `GALATEA_E2E_CONFIG=<abs path>` for provider tests, and `GALATEA_E2E_AGENTS=1` for Claude/Codex MCP tools.

`run`/session tests use Unix shell commands and are ignored off Unix. Product shell resolution remains platform-aware.

Provider keys are read only from environment variables named by `keyEnv`. `galatea.config.json` is gitignored and must never contain raw secrets.
