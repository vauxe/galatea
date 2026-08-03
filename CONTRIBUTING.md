# Contributing

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the design contract and
[AGENTS.md](AGENTS.md) for workflow, build, test, and run instructions. Code
must match implemented contracts. A gap from the target design is valid only
when [README Current Status](README.md#current-status) records it.

## Before A Commit

- Run relevant tests; the full suite should pass before commit.
- For provider-wire changes, test the real provider when practical. Otherwise,
  record why live verification was skipped.
- Review the change once from a fresh, adversarial context. Fix root causes, not
  symptoms.
- Use a clear conventional subject such as `feat(...)`, `fix(...)`,
  `refactor(...)`, `test(...)`, or `docs(...)`.
- Never commit `galatea.config.json`, real secrets, or generated local stores.
