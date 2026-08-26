# Contributing

Use this guide when proposing an issue or pull request. Follow
[AGENTS.md](AGENTS.md) for required reading, repository commands, documentation
rules, and verification. Start with [README.md](README.md) for product context.

Report security vulnerabilities through the private process in
[SECURITY.md](SECURITY.md), not through a public issue.

## Propose a change

- Describe the concrete trigger, user impact, and expected behavior.
- Identify the document or layer that owns the affected contract.
- For a broad semantic, persistence, security, or compatibility change, agree
  on the direction before preparing a large implementation.

A small, well-bounded correction can go directly to a pull request.

## Open a pull request

Keep the pull request limited to one reviewable purpose. Update code and its
owning documentation together. Include:

- what changed, why, and which observable behavior or contract it affects;
- the exact verification commands and results, plus any relevant check that
  was not run;
- any compatibility or deployment action required from users.

Link the motivating issue when one exists. Exclude unrelated cleanup, generated
output, credentials, authentication files, real agent configuration, and
generated stores.

## Prepare commits

- Use a conventional subject such as `feat(...)`, `fix(...)`, `refactor(...)`,
  `test(...)`, or `docs(...)`.
- Keep commits focused and stage only the reviewed scope.
