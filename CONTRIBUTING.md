# Contributing

Start with [ARCHITECTURE.md](ARCHITECTURE.md) and [AGENTS.md](AGENTS.md). `ARCHITECTURE.md` is the design source; `AGENTS.md` carries contributor and agent guardrails. If documentation and code disagree, fix the docs or review the code as a bug.

## Local Checks

```sh
# quick local check
./run-tests.sh --filter-test-list unit

# full suite before submitting
./run-tests.sh
```

Notes:

- The .NET SDK is pinned by `global.json`.
- `Directory.Build.props` treats compiler warnings as errors.
- Live tests are ignored unless explicitly enabled, and spend real provider usage.
- `run`/session tests use Unix shell commands and are ignored off Unix.

## Change Rules

- Follow the working contract in [AGENTS.md](AGENTS.md).
- Keep changes scoped to the layer that owns the behavior.
- Prefer deleting an unnecessary concept over adding machinery.

## Review and Commits

Before committing:

- Run the relevant tests; the full suite should be green before commit.
- For provider-wire changes, live-verify against the real provider when practical, or state why it was not run.
- Review from a fresh-context, adversarial stance and fix root causes, not symptoms.

Use clear conventional commit subjects such as `feat(...)`, `fix(...)`, `refactor(...)`, `test(...)`, or `docs(...)`. Never commit `galatea.config.json`, real secrets, or generated local stores.
