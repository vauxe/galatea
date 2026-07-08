# Layout And Config

This note defines how Galatea resolves a project, role, config stack, and one
durable store. The code lives in `Config.fs` and `Program.fs`.

## Quick Path

Common run:

```sh
cd /home/ada/app
galatea --role default
```

resolves to:

```text
project = /home/ada/app
role    = ~/.config/galatea/roles/default/
store   = ~/.local/state/galatea/default/-home-ada-app/
```

Positional arguments are invalid. Use `--project <dir>` to select a project and
`--store <dir>` to select a store.

Resolving a project does not grant file or process access. External reach is
configured only through `tools`.

## Boundaries

- `role`: reusable, model-agnostic seed. It contains `constitution.md` and may
  contain `profile.md` and `skills/`. It must not contain provider keys,
  provider choices, or machine paths.
- `store`: one agent instance. It has one writer and is self-contained:
  `state.sqlite`, memory projections, blobs, logs, lock state, and copied seed.
- `config`: owner wiring. It names providers, key environment variables, tool
  access, paths, and CLI overrides. It stores secret names, never secret values.
- `project`: the directory whose project config is read and whose absolute path
  keys the derived store.

## Files

```text
~/.config/galatea/
  config.json
  config.local.json          # private local config overrides
  roles/<name>/
    constitution.md          # required seed for new stores
    profile.md               # optional initial profile
    skills/                  # optional procedure documents

~/.local/state/galatea/<role>/<sanitized-project>/
  state.sqlite               # authoritative events, snapshots, outbox, wakes
  memory/                    # readable projection rebuilt from the ledger
  blobs/
  logs/
  constitution.md            # copied at genesis; existing stores do not follow role edits

<project>/
  galatea.config.json
  galatea.config.local.json  # private local project overrides
```

The two `local` names mean different things. `config.local.json` is a private
override layer; `~/.local/state` is the XDG state directory.

## Resolution

`project`:

- `--project <dir>`, else the current directory.

`role`:

- `--role <name>` resolves under `~/.config/galatea/roles/`.
- `--role <path>` is used literally.
- With no `--role`, Galatea uses `default` if it exists.
- If no role resolves, startup fails. Create
  `~/.config/galatea/roles/default/constitution.md` or pass
  `--role <name-or-path>`.

`store`:

- `--store <dir>`, else the derived path:
  `~/.local/state/galatea/<role>/<sanitized-project>/`.
- `<sanitized-project>` is the normalized absolute project path with path
  separators and Windows drive colons replaced by `-`.
- Symlink spellings can produce distinct stores. Galatea does not hide this with
  canonicalization.

## Config Merge

Existing layers merge in this order; later layers override earlier ones:

```text
~/.config/galatea/config.json
<project>/galatea.config.json
~/.config/galatea/config.local.json
<project>/galatea.config.local.json
--config <file>
```

Objects deep-merge, scalars replace earlier values, and arrays concatenate with
JSON-text deduplication. `ToolAccess` validates only after the full stack merges.
There is no walk-up search, `extends`, or `root:true`.

## Tool Access

Path resolution and config loading do not authorize tools.

- `fs` tools enforce configured read/write bounds.
- `run` is shell/process reach and is skipped unless `unconfined: true`.
- `mcp` is owner-trusted stdio or Streamable HTTP reach. Use exactly one of
  `command` or `url`; `args` applies only to `command`.
- Inward/delegation tools (`recall`, `status`, `find_tool`, memory tools,
  `wake`, `skill`, `spawn`) do not go through `ToolAccess`.

Example entries:

```jsonc
{
  "kind": "fs",
  "reads": ["/srv/galatea-workspace"],
  "writes": ["/srv/galatea-workspace"]
}

{
  "kind": "run",
  "unconfined": true,
  "timeout": 120
}

{
  "kind": "mcp",
  "command": "npx",
  "args": ["-y", "@modelcontextprotocol/server-filesystem", "/srv/galatea-workspace"],
  "prefix": "files"
}

{
  "kind": "mcp",
  "url": "http://127.0.0.1:8765/mcp",
  "prefix": "local"
}
```

See [ARCHITECTURE.md § Tool Access](../ARCHITECTURE.md#tool-access) for the
current trust boundary and [sandbox.md](sandbox.md) for the target process
sandbox design.

## Code

- `Config.fs`: JSONC loading, merge rules, and `Layout` path derivation.
- `Program.fs`: CLI parsing, resolution, config merge, genesis seeding, and tool
  access validation.
