# Contributing

Galatea is built from a single derivation: every structure is forced by a fact about the model, and the
runtime is the **body** — it animates a continuous life and never steers the model. Read
[ARCHITECTURE.md](ARCHITECTURE.md) (the complete design) and [AGENTS.md](AGENTS.md) (the engineering rules)
before changing anything; on any conflict between a doc and the code, the code wins and the doc is fixed.

## Build, test, run

- `./run-tests.sh` — the whole Expecto suite (Core + Runtime + App), built once then run as three native
  runners. Filter by kind: `./run-tests.sh --filter-test-list unit` (fast, CI), or `integration` / `e2e`.
- The **live** opt-in tests are Ignored unless their env gate is set (`GALATEA_E2E_LLM=1` +
  `GALATEA_E2E_CONFIG`; `GALATEA_E2E_AGENTS=1` for the claude / codex MCP tools) — they spend real provider
  usage. The `run` / session tests are Unix-only (Ignored off a Unix host).
- `dotnet run --project src/Galatea.App [-- <store-dir>]` starts an instance. With no `galatea.config.json` it
  runs the honest stub mind; copy `galatea.config.example.json` (JSONC — comments allowed), set the
  provider's key env var, to let it think.
- The .NET SDK is pinned by `global.json`; `Directory.Build.props` makes compiler warnings errors. Keep the
  build warning-free.

## How to change things

- **Each change is implemented, then independently reviewed (a fresh, context-free adversarial review), the
  root cause fixed, and only then committed** — green and, where it touches a provider wire, live-verified.
- **Add a capability = a tool behind `Invoke`** (world reach, or an un-gateable inward/self tool) — never a
  new `Effect`, never an override edge (an approver / critic / setter in the act-path), never a counterfeit
  of a disposition, never a touch to the pure core. Project-owned MCP servers live under `mcp/`.
- Comments, docs, and test names are **English and neutral-engineering** (document the machine — the
  model / loop / record — not an anthropomorphic "she/her"; docs and comments alike stay neutral).
- Prefer **removing a concept to adding a feature**; correct, concise, elegant.

## Commits

Write clear, conventional commit subjects (`feat(...)`, `fix(...)`, `refactor(...)`, `test(...)`). Never
commit `galatea.config.json` or any real secret. Open a PR against `main`.
