# Contributing

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the design contract and
[AGENTS.md](AGENTS.md) for workflow, build, test, and run instructions. Code
and documentation must describe the same implemented contract.

## Before A Commit

- Run relevant tests; the full suite should pass before commit.
- For provider-wire changes, test the real provider when practical. Otherwise,
  record why live verification was skipped.
- Keep each English design document and its Chinese mirror structurally and
  semantically aligned.
- Review the change once from a fresh, adversarial context. Fix root causes, not
  symptoms.
- Use a clear conventional subject such as `feat(...)`, `fix(...)`,
  `refactor(...)`, `test(...)`, or `docs(...)`.
- Never commit a real agent `config.json`, credentials, or generated stores.
