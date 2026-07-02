# Contributing

Start with [ARCHITECTURE.md](ARCHITECTURE.md) and [AGENTS.md](AGENTS.md). `ARCHITECTURE.md` is the design source; `AGENTS.md` carries contributor and agent guardrails plus the build, test, and run commands. If documentation and code disagree, fix the docs or review the code as a bug.

## Review and Commits

Before committing:

- Run the relevant tests; the full suite should be green before commit.
- For provider-wire changes, live-verify against the real provider when practical, or state why it was not run.
- Review from a fresh-context, adversarial stance and fix root causes, not symptoms.

Use clear conventional commit subjects such as `feat(...)`, `fix(...)`, `refactor(...)`, `test(...)`, or `docs(...)`. Never commit `galatea.config.json`, real secrets, or generated local stores.
