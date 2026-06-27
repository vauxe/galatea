# Contributing

Start with [ARCHITECTURE.md](ARCHITECTURE.md) and [AGENTS.md](AGENTS.md). If documentation and code disagree, the code wins and the docs are fixed; suspected code violations are reviewed as bugs.

## Local Checks

```sh
./run-tests.sh
./run-tests.sh --filter-test-list unit
dotnet run --project src/Galatea.App [-- <store-dir>]
```

Notes:

- The .NET SDK is pinned by `global.json`.
- `Directory.Build.props` treats compiler warnings as errors.
- Live tests are ignored unless their env gates are set: `GALATEA_E2E_LLM=1` + `GALATEA_E2E_CONFIG=<abs path>` for provider tests, and `GALATEA_E2E_AGENTS=1` for Claude/Codex MCP tools. They spend real provider usage.
- `run`/session tests use Unix shell commands and are ignored off Unix.

## Change Rules

- Preserve the body shape: pure `decide`/`assemble`, one writer, `Think`/`Invoke`, honest tool results.
- Add capability as a tool behind `Invoke`; do not add a new core effect.
- Put project-owned MCP servers under `mcp/`.
- Keep inward/self/delegation tools out of world grants: memory, `recall`, `status`, `find_tool`, `wake`, skill reading, and `spawn`.
- Do not add an override edge to the build. A deployment may add one at the edge.
- Keep comments, docs, and test names English, neutral, and mechanism-focused. `seed/constitution.md` is the exception: it is first-person seed text.
- Prefer deleting an unnecessary concept over adding machinery.

## Review and Commits

Before committing:

- Run the relevant tests; the full suite should be green before commit.
- For provider-wire changes, live-verify against the real provider when practical, or state why it was not run.
- Review from a fresh-context, adversarial stance and fix root causes, not symptoms.

Use clear conventional commit subjects such as `feat(...)`, `fix(...)`, `refactor(...)`, or `test(...)`. Never commit `galatea.config.json`, real secrets, or generated local stores.
