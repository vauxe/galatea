# Layout And Config

This note describes current project, role, config, store, and startup resolution.
[README.md](../README.md#current-status) lists deferred work. `Config.fs` owns
config parsing and merging; `Program.fs` owns startup wiring. Adapter-specific
sections name their other implementation owners where useful.

Start with [Boundaries](#boundaries), [Selection](#selection), and
[Resolution](#resolution) for instance identity. Use
[Config Merge](#config-merge) for owner wiring,
[Tool Access](#tool-access) and [Provider Authority](#provider-authority) for
grants, and [Resource Envelope](#resource-envelope) for limits.

## Boundaries

| value | meaning |
|---|---|
| `role` | Reusable, model-independent input directory. Required `constitution.md` and optional `profile.md` seed a new store; optional `skills/` supplies live procedure documents. |
| `project` | Working context used to derive the default store and as the working directory of an authorized `run` call. |
| `store` | One self-contained agent instance and transaction domain. |
| `config` | Owner wiring for providers, credential references, tools, disclosure targets, paths, and limits. |

Selecting a role furnishes only its documented local inputs. Selecting a
project or store grants no provider disclosure or external tool reach. Config
defines those grants explicitly: `tools` grants external tool reach, while the
active model profile grants provider disclosure and spend. Provider choices,
credential references, external tool wiring, and tunable limits belong in
config. Config stores secret names, never secret values.

## Selection

The CLI accepts each option at most once:

- `--role <value>`
- `--project <dir>`
- `--store <dir>`
- `--config <file>`

Startup rejects unknown options, positional arguments, duplicates, missing or
blank values, and `--key=value` syntax.

## Files

```text
~/.config/galatea/
  config.json
  config.local.json          # private local overrides
  roles/<name>/
    constitution.md          # required for a new store
    profile.md               # optional initial profile
    skills/                  # optional live procedure documents

~/.local/state/galatea/<role-slug>-<role-id>/<project-slug>-<project-id>/
  state.sqlite               # genesis, semantic history, operational records
  memory/                    # rebuildable curated-memory projection
  blobs/
  constitution.md            # rebuildable genesis projection
```

`config.local.json` is a private config layer. `~/.local/state` is the XDG
state directory; the two uses of “local” are unrelated.

`XDG_CONFIG_HOME` and `XDG_STATE_HOME` must be absolute when set. Galatea
rejects a relative root instead of resolving it against the current directory.
Exclude XDG config files from dotfiles and backup repositories separately.

## Resolution

Startup has three cases:

| invocation | role and project | store |
|---|---|---|
| no `--store` | Resolve role and project from the invocation, then verify both against genesis if the derived store already exists. | Derive the path from role and project. |
| `--store` without genesis | Resolve role and project from the invocation and record both in a new genesis. | Use the explicit path. |
| `--store` with genesis | Read role and project from genesis. Supplied `--role` or `--project` values are assertions and must match. | Use the explicit path. |

Resolving from the invocation means:

- project is `--project <dir>`, otherwise the current directory;
- `--role <name>` resolves under `~/.config/galatea/roles/`;
- `--role <path>` uses that path;
- without `--role`, Galatea uses `default` when present and otherwise fails.

A role value is a path when it contains `/` or the platform directory
separator, or starts with `~` or `.`; every other value is a name. A lone `~`,
or `~` followed by a directory separator, expands to the user profile. Other
relative paths resolve from the current directory.

To create the default role, add
`~/.config/galatea/roles/default/constitution.md`.

A named role uses its name as identity input. A role path and project use their
normalized absolute path spelling. Galatea does not resolve symlinks for
identity, so different symlink spellings intentionally produce different
stores.

Each safe, bounded slug is paired with a fixed-width, collision-resistant digest
of the complete UTF-8 identity input. SQLite also stores the complete role and
project identities. If an existing derived directory records different
identities, startup refuses it; digest collision or manual reuse cannot combine
histories.

`--store` selects the store location; that path is not a genesis identity
input. A new explicit store initializes genesis from the resolved role and
project by the same rules as the derived-path case. For an existing explicit
store, role and project come from genesis, so `--store <dir>` alone is enough:
the current directory and default role are not consulted. The recorded project
is the `run` baseline. Constitution and profile remain the snapshots in
genesis; only the default live `skills/` source comes from the directory
containing the recorded `constitutionSource`. Conflicting CLI assertions fail
startup.

## Config Merge

Existing layers merge in this order:

```text
~/.config/galatea/config.json
~/.config/galatea/config.local.json
--config <file>
```

Later layers override earlier layers by complete top-level domain:

- `model`, `tools`, `skills`, and `limits` each replace the earlier value.
- Nested objects never merge across layers.
- `model: {}` and `tools: []` explicitly revoke those domains.
- Extending a domain requires repeating every earlier value that remains
  authorized.

This prevents, for example, an endpoint in one layer from inheriting credentials
from another. Galatea performs no project-config discovery, parent-directory
search, `extends`, or `root:true` handling. An owner may still select any file
explicitly with `--config`.

A missing discovered user config contributes nothing. An explicit
`--config` file must exist and be readable. Every present layer must be a
non-blank JSON object; `{}` is the only explicit no-op. Startup rejects blank,
malformed, duplicate-key, unreadable, or non-object layers.

After merging, Galatea validates the complete result once as typed owner config.
Unknown fields and invalid explicit limits are rejected. Defaults apply only to
absent fields.

Procedure-document resolution does not depend on the project or cwd:

- If the complete merged config has no `skills` value, Galatea uses the role's
  `skills/` directory when it exists; otherwise no procedure-document source is
  available.
- `skills: null` disables the role directory and revokes every lower-layer
  override.
- An absolute string selects a different owner directory.

For an existing store, the role directory comes from the genesis
`constitutionSource`; a CLI assertion cannot retarget its live procedure
documents. A `skills` override and provider `authFile` must be
absolute and are normalized before authority is derived. The effective skills
directory is part of tool-authority identity, so a pending call cannot resume
against a different directory. Relative, blank, or malformed overrides reject
startup.

## Tool Access

Config and path resolution produce candidates; they do not publish tools.

Each `tools` entry must match exactly one variant:

| kind | allowed fields |
|---|---|
| `run` | `kind`, `timeout`, `shell`, `shellArgs`, `unconfined` |
| stdio MCP | `kind`, `command`, `args`, `prefix` |
| HTTP MCP | `kind`, `url`, `prefix` |

Unsupported kinds, fields from another variant, or an MCP entry with neither or
both transports reject startup.

Path-based `fs` entries are also rejected. Galatea exposes no `fs_*` config or
tool until an OS-backed boundary exists. See
[Sandbox Boundary](sandbox.md#current-boundary).

### `run`

At most one `run` entry is allowed. It must contain literal
`unconfined: true`; absent or false values reject startup. An accepted entry
publishes `run` and `run_session`.

Within this two-tool process-session interface, only `run` starts a command;
`run_session` only operates on one already-started command. A configured stdio
MCP mount separately starts its server process during startup. Before deriving
`run` authority, Galatea resolves the configured shell and selected project
directory:

- omitted `cwd` uses the selected project;
- relative `cwd` resolves against that project;
- `run` starts one explicit command through the configured shell.

The call waits up to `waitMs`, default 10 seconds. Its result contains:

- `output`,
- `exitCode`,
- `droppedUtf8Bytes`,
- `error`,
- a process-local `session` while the command remains available, otherwise
  null.

`run_session` accepts one strict `io | close` action:

- `io` writes optional `input` exactly to stdin, optionally closes stdin with
  `eof: true`, then reads available output. The default read wait is one second.
- `close` stops and releases the command.

Natural completion immediately closes the live process and pipes. The host keeps
up to 128 bounded final observations for one-shot retrieval and drops the oldest
when full. Session actions follow Runtime's serial cadence. An overlapping
action is refused before process IO. Non-empty input after completion is refused
without consuming the final observation.

These tools do not create a reusable interactive shell. They provide no TTY, job
control, window size, or Ctrl-C character convention.

Requested waits are capped at 30 seconds. The configured `timeout`, default 30
seconds, must be a JSON number in `(0, 86400]` whose effective duration is at
least one runtime clock tick. Its exact decimal value is range-checked before
conversion. It caps the initial `run` wait and a stdin write. It is not a
command or session lifetime and not a global reconciliation deadline.

Process stdin, stdout, and stderr use strict UTF-8. The process-local buffer
keeps the newest complete Unicode scalars whose encoding fits 65,536 UTF-8
bytes. `droppedUtf8Bytes` reports discarded older bytes. `error` reports capture
or encoding failure separately. Merged stdout/stderr order is not a causal
guarantee because the two streams use independent pipes.

Sessions are not recoverable. Normal App shutdown closes every session and each
descendant still visible to the process API. This is lifecycle cleanup, not OS
confinement; it cannot contain a command that deliberately detaches.

### MCP

MCP access is owner-trusted external reach:

- Use exactly one of `command` or `url`. Only `command` accepts `args`.
- Discovered tools publish as `<prefix>_<tool>`. Resource and prompt helpers use
  `<prefix>_resource` and `<prefix>_prompt`.
- Every published name, including the prefix, must match
  `[a-zA-Z0-9_-]{1,64}`.
- Every discovered tool must provide `inputSchema`.
- Resource and prompt helpers expose exact schemas: `{}` lists items; a typed
  object reads or gets one item.
- Malformed arguments are refused before any MCP request.

An invalid prefix rejects startup. An invalid discovered name or missing schema
rejects the mount.

HTTP MCP requires an absolute `http` or `https` URL. Every request goes to that
exact URL; redirects are disabled. DNS, address selection, and TLS validation
remain platform behavior. Stdio and HTTP share the configured call deadline and
complete-message byte limit.

When no durable effect awaits reconciliation, Galatea mounts MCP candidates
synchronously at startup. A successful mount adds its discovered contracts to
one startup catalog. A failed mount publishes nothing and creates no durable
catalog or implementation-association record.

Any collision among discovered names or existing external tools rejects the
entire MCP catalog candidate. Galatea disposes all candidate clients; candidate
order never chooses a winner. The catalog is fixed after startup; there is no
dynamic publication, draining, or crash-reconciled adapter lifecycle.

Exact `recall` is not external tool access. Other built-ins are model-authored
tool calls but have no external reach; see I3 and I5 in
[ARCHITECTURE.md](../ARCHITECTURE.md#invariants).

In-process built-ins publish stable catalog entries after local validation.
Without an available role-local `skills/` directory or owner override, `skill`
returns an empty set; `status` reports unavailable when no live source exists.
External tool policy cannot hide or replace either tool.

The skill reader accepts at most 256 directory entries and only direct,
non-symlink, seekable files. Stream-like entries such as FIFOs and sockets are
not skills; Unix opens are non-blocking so they cannot wait for a peer. A list
hint reads at most 1,024 UTF-8 bytes, never splits a Unicode scalar, and ends in
`…` when its selected line is truncated. One complete list or named file value
is limited to 1 MiB of strict UTF-8; overflow or invalid encoding refuses the
value without returning a prefix.

### Joined Scratch Spawn

`spawn` is an App-owned effectful tool with a maximum nesting depth of 3. The
parent opens an attempt before creating a fresh scratch child. The child
receives only the authored task and optional context. It has separate genesis,
semantic history, and curated memory.

The child reuses the parent's active model and external bindings in the same
unconfined process. This is delegation, not isolation.

The call returns only after the child reaches rest, its output is collected, and
its scratch store is deleted. Failure after attempt opening is `Uncertain`
unless non-execution is proved. Restart reconciliation never creates another
child. Without durable parent-call/child identity, the ordering barrier remains
unknown.

Example entries:

```jsonc
{
  "kind": "run",
  "unconfined": true,
  "timeout": 120
}

{
  "kind": "mcp",
  "command": "/usr/local/bin/reviewed-mcp-server",
  "args": ["/srv/galatea-workspace"],
  "prefix": "workspace"
}

{
  "kind": "mcp",
  "url": "http://127.0.0.1:8765/mcp",
  "prefix": "local"
}
```

See [ARCHITECTURE.md § Trust Boundaries](../ARCHITECTURE.md#trust-boundaries)
and [Sandbox Boundary](sandbox.md).

## Provider Authority

Tool access never authorizes provider disclosure. Selecting an active provider
profile authorizes Galatea to send the assembled frame to that profile's
endpoint and credential principal and to incur its cost. Attempt and pause rules
are invariant I2.

Provider resolution reads local config and checks credential presence. Every
external profile requires `contextWindow`. Anthropic also requires
`maxTokens`; OpenAI profiles may omit it. When present, these two token counts
must be mathematically whole JSON numbers from 1 through 2,147,483,647;
`contextWindow` must additionally be at least 1,000.

`contextWindow` is the provider's input-token target, not a character or byte
limit. Galatea uses it to establish a finite hard frame capacity, then uses
valid provider-reported input-token usage to calibrate only the optional history
projection for that runtime session. See
[Memory Design § Furnishing](memory.md#furnishing).

An active profile must exist and use a supported kind. API-key profiles must
name their environment-variable source. ChatGPT profiles use `authFile` or the
documented Codex auth-file default. Missing environment keys or ChatGPT sessions
fail startup. Only an absent active profile selects the local stub. A `baseUrl`
override changes only the endpoint; that endpoint must implement the chosen
kind's full request, response, and authentication contract.

### Provider Kinds

`openai` is the Chat Completions compatibility path:

- Every request sends `model`, `messages`, `stream: true`,
  `stream_options.include_usage: true`, and `store: false`.
- It sends `tools` only for a non-empty catalog. It sends optional `max_tokens`
  under the legacy compatibility name and optional `reasoning_effort` only when
  each value is configured.
- Text-only user input uses the legacy string shape; images use content-part
  arrays.
- It omits redundant `tool_choice: "auto"`.
- It does not send the OpenAI-specific `prompt_cache_key` on this generic
  compatibility wire.

This is one fixed wire contract, not a capability probe. The adapter never
removes fields, remembers an endpoint profile, or sends a second inference
request after rejection. Any HTTP, transport, or stream failure fails the
current call; Runtime records the failure and pauses the still-due model step as
required by I2. A valid returned input-token usage value may calibrate the next
session-local optional-history projection. Missing or invalid usage leaves that
calibration unchanged. `store: false` expresses the owner's retention request;
the selected endpoint is responsible for honoring it.

Use `openai-responses` when the selected endpoint implements the OpenAI
Responses request/response wire. Galatea never falls back automatically between
the two wires; a second dispatch could spend twice and violate I2.

`openai-chatgpt` and `openai-chatgpt-lite` use subscription authentication
against the fixed ChatGPT Codex backend:

- The first uses the standard Codex Responses request.
- The second uses Responses Lite, moves tools and developer instructions into
  `input`, and disables parallel tool calls.
- The owner selects the wire explicitly. Galatea does not infer it from a model
  name, fetch a model catalog at startup, or retry on the other wire.
- `baseUrl`, `keyEnv`, and `maxTokens` must be absent. Null, empty, and
  whitespace values do not count as absent.

Optional `authFile` follows the absolute-path rule. Without it, an unset or
empty `CODEX_HOME` selects `~/.codex/auth.json`. A non-empty `CODEX_HOME` must
be absolute and is normalized.

### ChatGPT Transport

Subscription calls prefer Codex Responses WebSocket v2 when safe. The root and
each spawned instance use separate transport sessions but share the same pinned
credential principal. One connection carries one request at a time.

After a completed response, Galatea may send `previous_response_id` plus only
the exact new `input` suffix. It does so only when every non-input request
property and the complete previous request/output prefix still match. Otherwise
it sends a full `response.create`.

Responses Lite is marked on every request. Its backend turn-state token is
reused only within the current user-input turn, in the header or WebSocket
metadata required by the selected transport.

The socket and cached response ID are disposable acceleration state. The
assembled frame and provider artifact remain authoritative.

- HTTP 426 during upgrade selects HTTP/SSE for the rest of that transport
  session.
- Other handshake failures select HTTP/SSE for the current call only, because
  no inference frame was sent.
- A bounded receive pump handles WebSocket control frames between calls.
- Closed, polluted, or aging connections are replaced before another inference
  frame. Replacement preserves `modelTimeoutSec` plus one minute before
  ChatGPT's 60-minute connection limit.
- A timeout of 59 minutes or more uses HTTP/SSE without trying WebSocket.
- After `response.create` starts sending, any failure pauses the durable model
  attempt. Galatea never switches transport or redispatches that request.

A rejected handshake may refresh the captured credential and retry only the
upgrade. A 401 after upgrade records that connection credential as rejected for
a later Runtime-owned attempt; it never replays the current request.

### ChatGPT Credentials

Startup makes no provider metadata request outside a model attempt. API keys
come only from environment variables. ChatGPT credentials come only from the
selected auth file.

The startup token snapshot is bound to optional Codex account ID, optional user
ID, and workspace class. Without a stable user ID, a non-secret fingerprint of
the initial ID token keeps artifacts under one credential identity. A different
initial ID-token snapshot after restart creates a different credential identity.
Galatea omits the routing header when no account ID is stored.

Refresh behavior:

- Cancellation is honored before the token request starts.
- The token exchange has its own 20-second deadline.
- Once rotation returns, the short local writeback is deliberately
  uncancellable so the new refresh token is not lost.
- A provider 401 never replays the model request. Diagnostic handling may
  refresh and persist the rejected credential once; otherwise the next
  Runtime-owned attempt refreshes before dispatch.
- Same-principal refresh patches the selected file by atomic replacement and
  preserves unrelated Codex fields.
- If the file no longer contains the snapshot being refreshed, the provider
  stops until the owner resolves the credential and restarts Galatea.

Galatea interprets only the ChatGPT authority fields it uses and preserves other
Codex fields as opaque data. It adds no private lock that Codex would ignore.
The selected `auth.json` must have one writer while Galatea runs. Use a dedicated
`CODEX_HOME` if Codex and Galatea might refresh the same file.

ARCHITECTURE.md owns frame fit, provider rejection, credential principals, and
provider-artifact identity.

### Reasoning Effort

`reasoningEffort` is optional for every provider profile. When set, it overrides
the provider/model default:

- Anthropic uses it for output effort. It does not enable thinking mode, and
  Galatea does not enable prompt caching without owner policy.
- `openai` should use it only when the compatible endpoint supports that
  extension.
- Both ChatGPT subscription kinds send `ultra` as `max`, matching the Codex
  wire. This does not enable Codex proactive multi-agent mode. Galatea's
  [`spawn`](#joined-scratch-spawn) remains a joined App effect chosen by the
  model.

## Resource Envelope

`limits` is one complete mechanical-safety domain. A later config layer replaces
it as a whole. Missing fields use these defaults. Timeout fields must be JSON
numbers in `(0, 86400]` whose effective runtime duration is non-zero; byte and
count fields must be mathematically whole JSON numbers from 1 through
2,147,483,647. All range and integrality checks use the exact JSON decimal value
before its typed conversion.

| field | default | meaning |
|---|---:|---|
| `modelTimeoutSec` | 600 | Wall-clock deadline for one provider response, including its body. |
| `mcpTimeoutSec` | 600 | Deadline for one MCP call. Each startup mount has its own separate 30-second deadline shared by initialization and discovery; mounts are attempted sequentially. |
| `maxResponseBytes` | 16,777,216 | Maximum complete provider HTTP response, aggregate provider WebSocket response, MCP stdio message, MCP JSON body, or aggregate MCP SSE response. |
| `maxIngressBytes` | 16,777,216 | Maximum complete UTF-8 console line or `@image` file. |
| `maxCadenceSteps` | 128 | Maximum due model/tool actions in one loop pass. |
| `ingressCapacity` | 64 | Console inputs that may wait for the single semantic writer. |

If `modelTimeoutSec` expires during a ChatGPT token exchange, that exchange may
finish under its own 20-second deadline and complete its short local writeback.
Session disposal cancels the call and WebSocket receive pump immediately. Final
transport disposal follows its active lease instead of blocking shutdown. The
request is never redispatched.

HTTP and WebSocket response bytes are counted while streaming. An oversized
declared HTTP length fails before reading. Stdio MCP counts strict UTF-8 bytes
without the newline delimiter. Invalid UTF-8 and overflow fail the complete
operation; Galatea never turns them into a truncated protocol value.

The ingress writer waits when its queue is full. Oversized or malformed input is
rejected before enqueue. Reaching the cadence limit preserves due semantic work,
emits an operational notice, and stops the interactive run as not-at-rest.

These limits implement the listed value, wait, queue, and cadence portions of
I7. They do not approve semantics or impose total quotas. Provider spend, store
growth, live children, adapter-process count, and wake count remain unmetered.
Owner config files are fixed at 1 MiB each and role constitution/profile files
at 16 MiB each; both are complete strict UTF-8 values. Projection comparison is
bounded by the expected UTF-8 value. These are mechanism defaults, not extra
owner configuration.

This domain does not bound traversal of the complete current-memory or
armed-wake sets. Selected auth and blob integrity reads remain outside these
limits.
[README.md](../README.md#current-status) tracks those implementation gaps.

A scheduled wake stores an absolute millisecond instant. The loop waits in
cancelable intervals of at most one day and rereads the clock and durable
schedule between intervals. Platform timer limits therefore do not narrow the
accepted instant range.

A deployment may add broader resource policy outside Core.
