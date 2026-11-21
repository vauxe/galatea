# Contributing

Start with [README.md](README.md) to understand the project.
This guide explains how to propose changes and submit pull requests.
[AGENTS.md](AGENTS.md) lists the required reading, build commands, and checks.

Report security vulnerabilities through the private process in [SECURITY.md](SECURITY.md).
Do not report vulnerability details in a public issue.

## Local development credentials

The default echo model and ordinary test suites need no provider credentials.
For ChatGPT access, follow [the login procedure](docs/configuration.md#chatgpt-plan).
For local API-key development:

1. Copy `.env.example` to `.env` in the repository root.
2. Set the variables required by your configured provider.

Git ignores `.env`. The application reads environment variables.
It does not load `.env` files itself.

With [uv](https://docs.astral.sh/uv/) installed, run this command from the repository root:

```sh
uv run --no-project --env-file .env -- dotnet run --project src/Galatea.App
```

The background host keeps the environment of the command that started it.
After a credential change, run `galatea stop` (`dotnet run --project src/Galatea.App -- stop`); the next launch starts a host with the new environment.
[Configuration](docs/configuration.md) defines provider settings and workspace model defaults.

## Propose a change

- Describe the concrete trigger, user impact, and expected behavior.
- Identify which component and documentation need to change.
- For a broad semantic, persistence, security, or compatibility change, agree on the direction before preparing a large implementation.

A small fix can go directly to a pull request.

## Open a pull request

Keep pull requests focused.
Update code and its owning documentation together.
Include this information:

- What changed, why it changed, and which observable behavior or contract it affects.
- The exact verification commands and results, including relevant checks that were not run.
- Any compatibility or deployment action required from users.

If a related issue exists, link to it.
Exclude unrelated cleanup and generated output.
Do not include credentials, authentication files, user application configuration, or generated stores.

## Prepare commits

- Follow [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/).
- Make atomic commits.
- Stage only the reviewed scope.
