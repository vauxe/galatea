# Layout And Config

This note specifies current project, role, config, store, and startup resolution.
Deferred work is listed in [README.md](../README.md#current-status). The owning
config code lives in `Config.fs` and `Program.fs`.

The command line accepts at most one occurrence of each of `--role <value>`,
`--project <dir>`, `--store <dir>`, and `--config <file>`. Unknown options,
positional arguments, duplicates, missing or blank values, and `--key=value`
syntax reject startup. Resolving a project does not grant file or process
access. External tool reach is configured through `tools`; model-provider
disclosure/spend is separate owner authority.

## Boundaries

- `role`: reusable, model-agnostic seed. It contains `constitution.md` and may
  contain `profile.md` and `skills/`. It must not contain provider keys,
  provider choices, or machine paths.
- `store`: one agent instance. It has one cooperating writer and is
  self-contained:
  `state.sqlite` contains genesis, semantic history, and operational records;
  memory/seed projections, blobs, and lock state remain in the directory.
  Writable copy/restore is unsupported.
- `config`: owner wiring. It names providers, key environment variables, tool
  access, disclosure destinations, paths, and resource bounds.
  It stores secret names, never secret values.
- `project`: the directory whose absolute path keys the derived store and becomes
  the working directory of an already-authorized `run` capability. Selecting it
  grants no provider, process, network, credential, or file authority.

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
  constitution.md            # projection of the authoritative genesis seed

```

The two `local` names mean different things. `config.local.json` is a private
override layer; `~/.local/state` is the XDG state directory. When
`XDG_CONFIG_HOME` or `XDG_STATE_HOME` is used for discovery or derivation, its
value must be an absolute path; a relative root is rejected instead of being
interpreted through the process's current directory. XDG config files must be
excluded from any dotfiles or backup repository separately.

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
~/.config/galatea/config.local.json
--config <file>
```

Each top-level domain is a complete value. If a later layer contains `model`,
`tools`, `skills`, or `limits`, that value replaces the earlier domain; nested
objects never merge across layers. Thus a provider endpoint cannot
inherit a credential source from another layer. `model: {}` and `tools: []`
explicitly revoke those domains. Extending an earlier domain requires repeating
the complete value the later layer still authorizes. There is no project-config
discovery, walk-up search, `extends`, or `root:true`. An owner may explicitly
select any file, including a project file, with `--config`.

A missing discovered user-root layer contributes nothing; an explicitly selected
`--config` file must exist and be readable. Every present layer must be a
non-blank JSON object; `{}` is the explicit no-op layer. Blank, malformed,
duplicate-key, unreadable, or non-object layers reject startup. After all layers
merge, the complete result is validated once into typed owner configuration.
Unknown fields and explicit invalid numeric limits in that effective value are
rejected; documented defaults apply only when their fields are absent.

Configured file-read authority is cwd-independent. An absent `skills` setting
selects the role's `skills/` directory when it exists; `skills: null` explicitly
revokes that fallback and any lower-layer directory; a string selects an owner
directory. A selected owner `skills` directory or provider `authFile` must be an
absolute path, and Galatea normalizes it before deriving effective
configuration. The effective skills directory is part of tool-authority
identity, so a pending call authorized for one directory cannot resume against
another. Relative, blank, and malformed values reject startup instead of being
interpreted through the selected project or process working directory.

## Tool Access

Path resolution and config loading produce activation candidates; they do not
publish tools.

Each `tools` entry is one exact variant. `run` accepts only `kind`, `timeout`,
`shell`, `shellArgs`, and `unconfined`; stdio MCP accepts `kind`, `command`,
`args`, and `prefix`; HTTP MCP accepts `kind`, `url`, and `prefix`. Unsupported
kinds, cross-variant fields, and an MCP entry with zero or two transports reject
startup instead of being silently ignored.

- `fs` entries are rejected in the current build; no `fs_*` configuration
  state or tool is created until an OS-backed boundary exists. The rationale
  is owned by [sandbox.md](sandbox.md#current-boundary).
- At most one `run` entry is permitted. It must contain the literal
  `unconfined: true`; an absent or false value rejects startup. An accepted
  entry publishes two tools.
  `run` is the only command-start operation: it starts one explicit command
  through the effective configured shell. That shell and the selected project
  directory are resolved once before authority is derived. Omitting `cwd` uses
  the selected project; a relative `cwd` resolves against it. `run` waits up to
  `waitMs` (10 seconds by default) for completion. Its
  structured result contains `output`, `exitCode`, `droppedChars`, `error`, and
  either a process-local `session` when the command is still available or null
  after a terminal observation. `run_session` is a strict `io | close` action
  union over an existing session. `io` writes optional `input` exactly to stdin,
  closes stdin after that input when `eof: true`, and pulls unread output
  (waiting up to one second by default);
  `close` stops and releases the command. Natural completion immediately closes
  the live process and pipe resources. The Host retains up to 128 recent,
  lightweight bounded final observations for one-shot consumption; when full,
  it discards the oldest completed entry. Session actions follow the runtime's
  serial cadence, and an overlapping action is refused before process I/O.
  Non-empty input after completion is refused without consuming the final
  observation. Neither tool starts a reusable interactive shell.
  There is no TTY, job control, window size, or Ctrl-C character convention.
  Requested waits are at most 30 seconds; the configured `timeout` (default
  30 seconds) caps the initial `run` wait and a stdin write, but is not a
  command/session lifetime or a global reconciliation deadline.
  The process-local buffer
  retains the newest 65,536 unread characters; `droppedChars` reports discarded
  older text and `error` reports capture failure separately. The merged order
  observed from the independent stdout and stderr pipes is not a causal ordering
  guarantee. Sessions are non-recoverable; normal App shutdown closes all of
  them and the descendants the process API can still observe. This lifecycle
  cleanup is not OS confinement and does not contain a command that deliberately
  detaches.
- `mcp` is owner-trusted stdio or Streamable HTTP reach. Use exactly one of
  `command` or `url`; `args` applies only to `command`. Discovered tools
  publish as `<prefix>_<tool>` (the resource and prompt tools as
  `<prefix>_resource` and `<prefix>_prompt`). Every published name — so the
  `prefix` too — must match the provider tool-name contract
  `[a-zA-Z0-9_-]{1,64}`; an unpublishable prefix rejects startup and an
  unpublishable discovered name rejects the mount. A discovered tool must
  supply its `inputSchema`, or the candidate is rejected before disclosure.
  When a server advertises resources or prompts, their synthesized tools
  publish exact schemas: `{}` is the list operation, while read/get requires
  its typed object. Malformed input is refused before an MCP request is sent.
  An HTTP URL must be an absolute `http` or `https` endpoint. Galatea sends each
  request only to that exact URL and does not follow redirects; DNS, address
  selection, and TLS validation remain the platform's. Stdio and HTTP use the
  same call deadline and complete-message byte boundary described below.
- Exact `recall` does not go through external tool access. Other built-in tools
  remain model-authored tool calls but are not external reach; see invariants
  I3 and I5 in [ARCHITECTURE.md](../ARCHITECTURE.md#invariants).

In-process built-in tools publish stable catalog entries after pure local
validation. An unconfigured `skill` reports an empty set, and a context without
live status sources reports status unavailable; external tool policy cannot
hide or replace either tool.

### Joined Scratch Spawn

`spawn` is an App-owned, depth-bounded effectful tool. The parent attempt opens
before a fresh scratch child is created. The child receives only the authored
task and optional context, and has separate genesis, semantic history, and
curated memory; it reuses the parent's active model and external bindings in
the same unconfined process, so delegation is not isolation.

The call returns only after the child rests, its output is collected, and its
scratch store is deleted. Failure after attempt opening is `Uncertain` unless
non-execution is proven. Restart reconciliation never creates another child;
without durable parent-call/child identity it retains the ordering barrier as
still unknown. That durable identity and recovery protocol remain deferred.

When no durable effect awaits reconciliation, current MCP candidates mount
synchronously at startup. A successful mount contributes its discovered
contracts to one startup catalog; a failed mount does not publish tools and has
no durable activation record. If discovered names collide with each other or
another external binding, the complete MCP catalog candidate is rejected, all
candidate clients are disposed, and no MCP binding is published; binding order
never selects a winner. Dynamic publication and crash-reconciled adapter
lifecycle are deferred.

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

See [ARCHITECTURE.md § Trust Boundaries](../ARCHITECTURE.md#trust-boundaries)
for the current trust boundary and [sandbox.md](sandbox.md) for the target
process sandbox design.

## Provider Authority

External tool access never authorizes sending history to a model provider.
Selecting an active provider profile is an owner decision to disclose the
assembled frame to that profile's endpoint and credential principal and to
incur its cost; attempt binding and pause behavior are invariant I2 in
[ARCHITECTURE.md](../ARCHITECTURE.md#invariants).

Provider resolution reads only local configuration and credential presence.
Every external provider profile must set `contextWindow`; the current Anthropic
adapter also requires `maxTokens`, while OpenAI adapters allow it to be omitted.
An active profile must exist, use a supported provider kind, and name the required
credential source. If its environment key or ChatGPT session is unavailable,
startup fails; only an absent active provider selects the local stub.
A `baseUrl` override changes only the endpoint; it must implement the selected
kind's request, response, and authentication contract.
The `openai` kind is the compatibility path for legacy Chat Completions
endpoints. It sends the common streaming `messages`/`tools` contract and the
legacy `max_tokens` field when configured, without requiring OpenAI-specific
cache or stream-usage extensions. Text-only user content uses the legacy string
shape; native image input opts into content-part arrays. The redundant
`tool_choice: "auto"` field is omitted because `auto` is already the default when
tools are present. Use `openai-responses` for the current OpenAI API and
reasoning models; there is no automatic fallback between the two wires, because
a second dispatch could spend twice and violate invariant I2.
`openai-chatgpt` and `openai-chatgpt-lite` use subscription authentication
against the fixed ChatGPT Codex backend. The first selects Codex's standard
Responses request; the second selects Responses Lite, where tools and developer
instructions move into `input` and parallel tool calls are disabled. The owner
selects this wire explicitly from current provider/model information; Galatea
does not guess from a model name, fetch a model catalog at startup, or retry on
the other wire. For both kinds, `baseUrl`, `keyEnv`, and `maxTokens` must be
omitted entirely; explicit null, empty, or whitespace values are not absence.
Its optional `authFile` follows the absolute-path rule above. When `authFile` is
omitted, an unset or empty `CODEX_HOME` selects `~/.codex/auth.json`; a non-empty
`CODEX_HOME` must be absolute and is normalized before use.

ChatGPT subscription calls lazily prefer Codex's Responses WebSocket v2 wire.
The root and every spawned instance have distinct transport sessions while
sharing the same pinned credential principal. One connection carries one
request at a time. A completed response may compress the next logical request
to `previous_response_id` plus the exact new `input` suffix only when every
non-input request property and the full prior request/output prefix still
match; otherwise the same connection receives a full `response.create`.
Responses Lite is marked in each request, and the backend turn-state token is
replayed only within the current user-input turn: as an HTTP header or
WebSocket request metadata, matching the selected transport.
The socket and its cached response id are disposable acceleration state: the
assembled frame and provider artifact remain authoritative. An explicit 426
upgrade rejection selects HTTP/SSE for the rest of that transport session.
Other handshake failures select HTTP/SSE only for the current call, because no
inference frame was sent; a later call may try WebSocket again. A bounded
receive pump remains active between requests so WebSocket control frames are
handled. Before another inference frame is sent, a closed or polluted
connection is replaced; an aging connection is replaced early enough to retain
the configured `modelTimeoutSec` plus one minute before ChatGPT's 60-minute
connection limit. A timeout of 59 minutes or more selects HTTP/SSE without
attempting WebSocket. Once `response.create` starts sending, any failure pauses
the durable model attempt; Galatea never switches transport or redispatches it.
A rejected handshake may refresh the captured credential and repeat only the
upgrade. A 401 event after upgrade records the exact connection credential as
rejected for a later Runtime-owned attempt without replaying the current one.

Startup performs no provider metadata request outside a model attempt. API keys
are read only from environment variables; ChatGPT credentials come only from
the selected auth file. Startup binds its token snapshot to Codex's optional
account ID, optional user ID, and workspace class. When the token has no stable
user ID, a non-secret fingerprint of the initial ID token keeps provider
artifacts inside that credential lineage; loading a different initial ID-token
snapshot on restart starts a new lineage. The routing header is omitted when
the stored account ID is absent.
Refresh is asynchronous: cancellation is honored before the token request
starts, and the token HTTP exchange has its own 20-second deadline. Once an
exchange returns a rotation, the short local writeback is intentionally
uncancellable so the rotated refresh token is not lost. A provider 401 never
replays the model request. It may refresh and persist that request's rejected
credential once before bounded diagnostic handling finishes the failed call;
otherwise the next Runtime-owned attempt refreshes before dispatch. A
successful same-principal refresh patches the selected file by atomic
replacement while preserving unrelated Codex fields. If the file no longer
contains the snapshot being refreshed, the provider stops and requires restart
after the owner resolves the credential.
Only the managed ChatGPT authority fields Galatea consumes are interpreted;
other Codex fields remain opaque and are preserved rather than acquiring a
second local schema.
Galatea adds no private lock that Codex would ignore: the selected `auth.json`
must have one writer while Galatea is running. Use a dedicated `CODEX_HOME` when
Codex and Galatea would otherwise refresh the same file concurrently. Frame fit
(I4) and provider rejection, credential principals, and artifact lineage (I2)
are owned by ARCHITECTURE.md.

For every provider profile, `reasoningEffort` optionally overrides the
provider/model default. On Anthropic it controls output effort without enabling
a thinking mode, and the adapter does not opt into prompt caching without an
owner policy. On the legacy `openai` compatibility path, configure effort only
when the selected endpoint explicitly supports that extension. For both
ChatGPT subscription kinds, `ultra` follows Codex's provider wire and is sent as
`max`; it does not enable Codex's proactive multi-agent mode, and Galatea's
[`spawn`](#joined-scratch-spawn) remains a joined App effect chosen by the model.

## Resource Envelope

`limits` is one complete mechanical-safety domain. A later config layer replaces
it as a whole; omitted fields inside the selected domain use the defaults below.
Every value must be positive.

| field | default | meaning |
|---|---:|---|
| `modelTimeoutSec` | 600 | Wall-clock deadline for Runtime to await one provider response, including its response body. A ChatGPT token exchange already started when this deadline fires may finish under its own 20-second network deadline, followed by short uncancellable local writeback. Session disposal immediately cancels the call and WebSocket receive pump, then leaves final transport disposal with its active lease instead of making shutdown wait for uncooperative work. It cannot redispatch the model request. |
| `mcpTimeoutSec` | 600 | Wall-clock deadline for one MCP protocol call; startup mounting also has a 30-second total handshake deadline. |
| `maxResponseBytes` | 16,777,216 | Maximum complete provider HTTP response, aggregate provider WebSocket response, MCP stdio message, MCP JSON body, or aggregate MCP SSE response. |
| `maxIngressBytes` | 16,777,216 | Maximum complete UTF-8 console line or `@image` file. |
| `maxCadenceSteps` | 128 | Maximum due model/tool actions completed by one loop activation. |
| `ingressCapacity` | 64 | Accepted console inputs that may wait for the single semantic writer. |

HTTP bodies and WebSocket response events are counted while streaming, and
declared oversized HTTP lengths fail before reading. Stdio MCP counts strict
UTF-8 message bytes without the newline delimiter. Invalid UTF-8 and overflow
fail the complete operation; neither is turned into a truncated protocol value.
The ingress writer waits when its queue is full; oversized or malformed
console/file input is rejected before enqueue.
Reaching the cadence limit preserves due semantic work, emits an
operational notice, and stops the interactive run as not-at-rest rather than
inventing completion.

These controls implement I7; they do not approve semantic choices or impose a
total quota. Provider spend, store growth, live children, adapter-process count,
and wake count remain unmetered. A scheduled wake stores its absolute
millisecond instant; the loop waits in cancelable slices of at most one day and
rereads the clock and durable schedule between slices, so platform timer limits
do not narrow the accepted instant range. A deployment may add broader resource
policy outside Semantic Core; Galatea has no runtime approver.
