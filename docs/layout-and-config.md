# Layout And Config

This note specifies current project, role, and config resolution plus the target
store and activation contract. Current implementation status is listed in
[README.md](../README.md#current-status). The owning config code lives in
`Config.fs` and `Program.fs`.

Positional arguments are invalid. Use `--project <dir>` to select a project and
`--store <dir>` to select a store. Resolving a project does not grant file or
process access. External tool reach is configured through `tools`; model-provider
disclosure/spend is separate owner authority.

## Boundaries

- `role`: reusable, model-agnostic seed. It contains `constitution.md` and may
  contain `profile.md` and `skills/`. It must not contain provider keys,
  provider choices, or machine paths.
- `store`: one agent instance. It has one cooperating writer and is
  self-contained:
  `state.sqlite` contains genesis, semantic history, and operational records;
  memory/seed projections, blobs, logs, and lock state remain in the directory.
  Genesis assigns a stable `InstanceId`; an exclusive writable restore keeps
  that identity, while copies are read-only.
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
  memory/                    # curated-memory projection rebuilt from genesis + history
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
therefore explicitly clears an inherited list. `ToolAccessConfig` entries are atomic:
entries are never deep-merged across layers, and the complete final list is
validated only after the stack merges. Extending an earlier list requires
repeating the entries the later layer still authorizes. There is no walk-up
search, `extends`, or `root:true`.

## Tool Access

Path resolution and config loading produce activation candidates; they do not
publish tools.

- `fs` entries are unavailable in the current build. A path string plus root
  check cannot enforce filesystem authority across links, hardlinks, and races;
  Galatea warns and registers no `fs_*` tools until an OS-backed boundary exists.
- `run` is shell/process reach and is skipped unless `unconfined: true`.
- `mcp` is owner-trusted stdio or Streamable HTTP reach. Use exactly one of
  `command` or `url`; `args` applies only to `command`.
- Exact `recall` does not go through external tool access. Other built-in tools still use
  `CallTool` but are not external reach; see
  [ARCHITECTURE.md § Tool Access](../ARCHITECTURE.md#tool-access).

In-process built-in tools publish stable catalog entries after pure local
validation. An unconfigured `skill` reports an empty set, and a context without
live status sources reports status unavailable; external tool policy cannot
hide or replace either tool.

Target external candidates activate under the operational lifecycle in the
[adapter activation contract](../ARCHITECTURE.md#adapter-activation-and-catalog-publication).
Effectful MCP startup and discovery begin only after a durable activation
attempt generation opens. Successful discovery produces a ready resource
generation and lease. Its immutable binding contains the content-addressed
`ToolContractRef`, implementation/configuration digest, owner-authority
revision, and resource generation. A model-visible catalog revision publishes
only at an effect-closed boundary and remains pinned for the complete reply/tool
group. Activation failure stays outside the catalog as operational
`Unavailable` or `UncertainBlocked` diagnostics.

A model call records the exact catalog revision it saw and an accepted call
retains that contract, binding, and resource generation. Revocation or loss
de-publishes the generation before drain and cleanup. If the generation is
provably unavailable before its effect attempt opens, execution resolves
`Refused` rather than rebinding by name. An uncertain generation cannot be
reused until quiescence. Dynamic discovery publishes a new revision at a future
effect-closed boundary.

Example entries:

```jsonc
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

External tool access never authorizes sending history to a model provider.
Selecting an active provider profile is an owner decision to disclose the
assembled frame to that profile's endpoint and credential principal and to
incur its cost. Before each physical provider dispatch, the target runtime
records a new attempt generation bound to the logical model step, immutable
observation frontier, current append head, frame digest,
catalog revision, provider dialect/endpoint/model, credential principal,
authority revision, and spend reservation.

Provider resolution reads only local configuration and credential presence.
Every external provider profile must set `contextWindow`; the current Anthropic
adapter also requires `maxTokens`, while OpenAI adapters still allow it to be
omitted. Strict `ProviderFit` requires an explicit output reservation for every
provider, so that OpenAI default is part of the deferred alignment work listed
in README. The target gate measures the complete native request, including
wrappers, schemas, images, artifacts, and output reserve. Core `FrameFit`
remains an exact character-budget invariant rather than a token claim. Startup
performs no provider metadata request outside a model attempt.

Provider rejection of an estimated frame is an operational model failure: the
semantic step remains due and no content is silently removed. Each redispatch,
including an adapter retry, opens a new physical generation, receives new spend
admission, and fences older responses from semantic acceptance. After a request
may have reached the provider, policy must explicitly
permit duplicate disclosure/spend or rely on provider idempotency before another
dispatch.

`credentialPrincipal` is the authorized account/tenant and auth modality, not a
raw or rotating token. Changing provider dialect, endpoint identity, credential
principal, model, authority revision, catalog revision, or frame lineage
invalidates provider-private artifacts. Raw provider credentials remain
environment-only.

## Resource Envelope

External configuration grants authority; it is not a quota system. The loop
does mechanically admit variable content against the actual candidate frame,
preserving projected content in blobs. Provider spend, store growth, live
children, sessions, and wakes otherwise have no default quota. A deployment may
add mechanical resource policy outside Semantic Core. Galatea has no default
semantic step cap or runtime approver.
