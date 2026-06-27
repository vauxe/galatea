# Galatea

Galatea is a self-hosted runtime that gives a stateless large model a continuous body: a lossless record, a pure decision loop, and honest tools for reaching the world.

The model stays the cognizer. The body stores experience, assembles context, dispatches effects, records results, and never fabricates success. What an instance becomes in use is set by the owner through the seed, model, tools, and honor/override edge.

Read next:

- [ARCHITECTURE.md](ARCHITECTURE.md) - compact design derivation.
- [AGENTS.md](AGENTS.md) - engineering rules for agents and contributors.
- [docs/README.md](docs/README.md) - longer design notes.

## Core Ideas

- **Lossless record:** the ledger is append-only; the curated self is a model-authored head over it.
- **Model-owned cadence:** tool calls continue the loop; a reply with no calls rests. No step cap is built in by default.
- **One effect table:** `Think` calls the model; `Invoke` runs every tool, including memory, recall, status, wake, world tools, and spawn.
- **Honor by default:** the build does not wire an override edge. A deployment can add one at the edge for controlled-tool use.
- **Honest boundary:** an unregistered, refused, timed-out, or throwing tool is reported as refusal; a tool's own failed result is still an attributed result. Only a failed model call faults. The body never fakes success.

## Current Status

Implemented:

- Core/runtime/app test suites.
- Append-only ledger, snapshots, blobs, outbox, wakes, and model-curated memory files.
- `recall`, `status`, `wake`, `remember`, `revise`, `retire`, and near-overflow checkpoint signaling.
- Tools behind `Invoke`: world reach via `run`, `fs_read`, `fs_write`, `fs_edit`, and MCP mounts; inward/context/delegation tools via `recall`, `status`, `find_tool`, memory tools, the skill reader, and `spawn`.
- Native provider adapters for OpenAI Chat Completions, Anthropic Messages, and OpenAI Responses.

Deferred:

- OS sandbox for `run`.
- Semantic `search` and large-scale recall indexing.
- Authenticated peer bus.
- Rich web / 3D faces.

## Run

```sh
./run-tests.sh
./run-tests.sh --filter-test-list unit
dotnet run --project src/Galatea.App -- --role <role>
dotnet run --project src/Galatea.App -- <store-dir>  # legacy explicit store path
```

Without any config layer, the app uses the honest stub mind. To use a provider, copy `galatea.config.example.json` to `<project>/galatea.config.json` or `~/.config/galatea/config.json`, choose a recognized provider, set `keyEnv` to an environment variable name, and set that variable outside the repo. Project-local overrides live at `<project>/galatea.config.local.json` and are ignored by this repo; XDG config files must be excluded from any dotfiles or backup repository separately. OpenAI providers require `contextWindow` because their models endpoint does not report one. Anthropic can discover the input window; `maxTokens` is its output cap and can be set manually when discovery is unavailable. Never commit real config or secrets.

Runtime input:

- Type text on stdin.
- Use `@image <path> [caption]` for image input.
- Send Ctrl-D to let the instance rest.

## Seed

`seed/constitution.md` is the default given. It states only facts about the body and should stay first-person. An owner may provide a richer role seed or optional `seed/profile.md`; the runtime copies the starting profile once and the model revises its runtime profile after that.
