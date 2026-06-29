# Layout And Config

This note records the role, project, config, seed, and store layout wired through
`Config.fs` and `Program.fs`. The old cwd-only layout remains the fallback.

## Invariants

- One store is one agent instance and has one writer.
- A store is self-contained, lossless, and never grantable as world filesystem
  reach.
- A role is a reusable seed, not an instance.
- A role is model-agnostic: no provider, key, or machine-specific setting belongs
  there.
- Config is owner wiring: provider choice, key env var names, grants, paths, and
  CLI overrides. It stores secret names, never secret values.
- Grants validate only after all config layers merge.

## Artifacts

| artifact | purpose |
|---|---|
| code | the cloned repo |
| role | reusable seed material under `~/.config/galatea/roles/<name>/`, containing `constitution.md` plus optional `profile.md`, `skills/`, and future `faces/` assets |
| store | per-instance state: `state.sqlite` authority/control data, human-readable memory/status projections, blobs, logs, lock, and copied seed |
| config | owner wiring: provider, grants, paths, and key env var names; no raw secrets |

## Default Layout

```text
~/.config/galatea/
  config.json
  config.local.json
  roles/<name>/
    constitution.md
    profile.md
    skills/
    faces/        # reserved for future faces

~/.local/state/galatea/<role>/<sanitized-project>/
  state.sqlite
  memory/
  status/
  blobs/
  logs/
  constitution.md

<project>/
  galatea.config.json
  galatea.config.local.json
```

Common case: run `galatea --role <role>` inside a project. Role, provider
defaults, and store path are derived. A bare positional argument remains the
legacy store path. World reach is still explicit; no project path is auto-granted.

## Merge Stack

Later layers override earlier layers:

```text
~/.config/galatea/config.json
<project>/galatea.config.json
~/.config/galatea/config.local.json
<project>/galatea.config.local.json
--config <file>
```

Merge rules:

- objects deep-merge,
- scalars use the more specific value,
- arrays concatenate and deduplicate by JSON text,
- capability-backed grants are validated after merge,
- no walk-up search, `extends`, or `root:true`.

## Resolution

- project = `--project` or current directory.
- role = `--role`, the single valid configured role, `default`, or `<cwd>/seed`
  fallback.
- store = `--store`, legacy positional store, derived `(role, project)` store,
  or `<cwd>/.galatea` fallback.
- bare role names resolve under `~/.config/galatea/roles/`; path roles are
  literal.

The derived store key uses the normalized absolute project path. Symlink spelling
can produce distinct stores; this matches the current convention and avoids
hidden canonicalization.

## Grants

`tools` entries configure world reach.

Capability-enforced grants:

- `fs`: bounded reads/writes.

Dimensions include reads, writes, egress, timeout, shell, command, and args as
applicable. Today `fs` enforces path bounds. `egress` is reserved for the sandbox
backend and does not constrain current `run` or MCP reach.

Unconfined grants:

- `run`: shell/process reach; skipped unless `unconfined: true`. Reads, writes,
  and egress are not enforced until OS sandboxing lands.
- `mcp`: stdio server command/args or HTTP/SSE endpoint. Stdio servers are local
  unconfined processes with the Galatea process's privileges; they are not
  constrained by `Capability`, so the "store is never grantable" rule does not
  confine them. HTTP/SSE endpoints are trusted endpoints, not
  egress-allowlist-vetted. MCP tools are not bounded by fs/egress grants. Mount
  only trusted servers.

Inward/self/delegation tools (`recall`, `status`, `find_tool`, memory tools,
`wake`, skill reader, `spawn`) are not granted through `Capability`.

## Implemented

- `Config.fs`: JSONC file loading, fixed-stack merge, and `Layout` path
  derivation.
- `Program.fs`: CLI parsing, project/role/store resolution, config merge,
  genesis seeding from role dirs, and grant validation.
- Backward compatibility: no config-home or project override falls back to cwd
  config/seed and `cwd/.galatea`.
- No auto-grant: world reach remains only the `tools` config.
