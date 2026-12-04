# Contributing

Start with [README.md](README.md) for a product overview and [AGENTS.md](AGENTS.md) for required reading, build targets, and verification rules.

Report security vulnerabilities privately following [SECURITY.md](SECURITY.md); never post vulnerability details in a public issue.

## Local development credentials

Standard test suites use fake providers and need no credentials. For ChatGPT access, see [ChatGPT plan](docs/configuration.md#chatgpt-plan). For local API-key runs, either configure an owner-only `key_file` via `/setup` or `config.json`, or inject environment variables from a local `.env` file:

1. Copy `.env.example` to `.env` at the repository root.
2. Fill in the environment variables required by your configured provider.

Git ignores `.env`. Galatea reads environment variables directly and does not load `.env` files itself. Launch from the repository root in a subshell so credentials do not remain exported in your interactive shell:

```sh
(set -a; . ./.env; set +a; exec dotnet run --project src/Galatea.App)
```

Run `galatea stop` (`dotnet run --project src/Galatea.App -- stop`) after changing host environment variables or credentials so the next host starts with the updated environment. Use `/reload` in the terminal client to pick up manual changes to MCP mounts, user Skills, or custom themes without restarting. See [Configuration](docs/configuration.md) for provider settings and workspace defaults.

## Propose a change

- Describe the concrete trigger, user impact, and expected behavior.
- Identify which components and owning documents will change.
- For broad semantic, persistence, security, or compatibility changes, align on direction before implementing.

Small fixes can go straight to a pull request.

## Open a pull request

Keep pull requests focused and update owning documentation alongside code. Include:

- What changed, why it changed, and which observable behavior or contract is affected.
- Exact verification commands and results, including any relevant checks that were not run.
- Any compatibility or migration steps required from users.

Link related issues, omit unrelated cleanup and generated output, and never commit credentials, auth files, user config, or generated stores.

## Prepare commits

- Follow [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/).
- Make atomic commits and stage only the reviewed scope.
