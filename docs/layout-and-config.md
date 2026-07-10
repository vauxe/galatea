# Layout And Config

This note specifies the contract for resolving a project, role, config stack,
and one durable store. Implementation-alignment work introduced by contract
changes is listed in the root README. The owning code lives in `Config.fs` and
`Program.fs`.

Positional arguments are invalid. Use `--project <dir>` to select a project and
`--store <dir>` to select a store. Resolving a project does not grant file or
process access. External tool reach is configured through `tools`; model-provider
disclosure/spend is separate owner authority.

## Boundaries

- `role`: reusable, model-agnostic seed. It contains `constitution.md` and may
  contain `profile.md` and `skills/`. It must not contain provider keys,
  provider choices, or machine paths.
- `store`: one agent instance. It has one writer and is self-contained:
  `state.sqlite` contains genesis, semantic history, and operational records;
  memory/seed projections, blobs, logs, and lock state remain in the directory.
- `config`: owner wiring. It names providers, key environment variables, tool
  access, disclosure destinations, paths, resource bounds, and CLI overrides.
  It stores secret names, never secret values.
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

~/.local/state/galatea/<role-slug>-<role-id>/<project-slug>-<project-id>/
  state.sqlite               # genesis, semantic history, operational authority
  memory/                    # product projection rebuilt from genesis + history
  blobs/
  logs/
  constitution.md            # projection of the authoritative genesis seed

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
  `~/.local/state/galatea/<role-slug>-<role-id>/<project-slug>-<project-id>/`.
- A named role's identity input is its name. A literal role path and the project
  use their normalized absolute path spellings. Galatea does not resolve
  symlinks for identity, so distinct symlink spellings intentionally remain
  distinct stores.
- Each bounded, filesystem-safe slug is paired with a fixed-width
  collision-resistant digest of the complete UTF-8 identity input. SQLite stores
  the complete role and project identities; an existing derived directory whose
  recorded identity does not match is refused, so a digest collision or manual
  directory reuse cannot combine histories.
- `--store` is an explicit owner selection. A new explicit store records the
  same identity and genesis metadata; reopening it uses that stored genesis
  identity rather than silently reseeding from a changed role.

## Config Merge

Existing layers merge in this order; later layers override earlier ones:

```text
~/.config/galatea/config.json
<project>/galatea.config.json
~/.config/galatea/config.local.json
<project>/galatea.config.local.json
--config <file>
```

Objects deep-merge; scalars and arrays replace the earlier value. An empty array
therefore explicitly clears an inherited list. `ToolAccess` entries are atomic:
entries are never deep-merged across layers, and the complete final list is
validated only after the stack merges. Extending an earlier list requires
repeating the entries the later layer still authorizes. There is no walk-up
search, `extends`, or `root:true`.

## Tool Access

Path resolution and config loading do not authorize tools.

- `fs` tools enforce configured read/write bounds.
- `run` is shell/process reach and is skipped unless `unconfined: true`.
- `mcp` is owner-trusted stdio or Streamable HTTP reach. Use exactly one of
  `command` or `url`; `args` applies only to `command`.
- Exact `recall` does not go through `ToolAccess`. Other product tools still use
  `CallTool` but are not external reach; see
  [ARCHITECTURE.md § Tool Access](../ARCHITECTURE.md#tool-access).

The final catalog assigns every exposed tool schema a content-addressed
`ToolContractRef`. A model call records the exact catalog revision it saw; an
accepted call retains that ref. Opening an effect attempt additionally pins the
concrete implementation binding digest. If the implementation presented by the
recorded catalog is gone or changed before the attempt opens, execution is
refused rather than silently rebound by name.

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

## Provider Authority

`ToolAccess` never authorizes sending history to a model provider. Selecting an
active provider profile is an owner decision to disclose the assembled frame to
that profile's endpoint and credential principal and to incur its cost. Before
external provider IO, the runtime records a model attempt bound to the semantic
frontier, frame digest, catalog revision, provider/credential identity,
authority revision, and budget reservation.

Changing provider, endpoint, credential principal, or model is a new authority
and disclosure decision. Provider-private artifacts from an older binding do
not replay across it. Finer disclosure scopes and dynamic budget policy belong
to contract-alignment work; raw provider credentials remain environment-only.

## Resource Envelope

`ToolAccess` grants authority; it is not a quota system. Deployment policy may
separately bound provider spend, store growth, live children, sessions, wakes,
and tool output. These bounds apply mechanically to product and external tools.
Saturation returns an attributed `Refused`, pauses an owed model step, or stops
losslessly where no individual call can be refused. It never creates a semantic
failure/rest event. Galatea has no default semantic step cap or runtime approver.
