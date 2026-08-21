# Tool Interface

## One External Tool Path

Every published external tool becomes `Effect.CallTool`. Runtime handles each
call through one path:

```text
published contract
  -> CallTool
  -> durable Operation
  -> durable Attempt
  -> EffectHandler
  -> durable Observation
  -> optional OperationChange Event
```

Provider transports, built-in adapters, MCP mounts, and persistence share this
Core contract. Adding a tool requires one publication and one handler, rather
than a new persistence subsystem.

Profile, goal, memory, reminder, and continuation functions are semantic
effects. Core validates them and Runtime applies or schedules them directly.
They participate in the same ordered decision and operation history.

Console reply delivery is an external effect handler. It uses the same attempt
and observation lifecycle and writes the JSONL record selected by the committed
reply operation.

## Publications and Contracts

A registration contains:

```fsharp
type ToolRegistration =
    { name: string
      description: string
      inputSchema: string
      handler: EffectHandler }
```

`ToolRegistry` validates entry count, bounded nonblank fields, JSON object
schemas, unique names, and handler adapters. It publishes these exact fields:

```text
name + description + input schema -> ToolContractKey
```

The provider receives the publication. A returned native tool call is decoded
against that publication and becomes a `ToolRequest` carrying the same contract
key. Runtime resolves the key to one handler. A contract field change produces
a new key.

Names beginning with `galatea_` are reserved for semantic decision functions.
External registrations use other names.

## Handler Contract

```fsharp
type AttemptPolicy =
    | Repeatable
    | AtMostOnce

type EffectResult =
    | Returned of StateContent option
    | Refused of StateContent
    | Failed of StateContent
    | Unknown of StateContent

type EffectHandler =
    { adapter: string
      policy: AttemptPolicy
      recover: (string -> Effect -> CancellationToken -> Task<EffectResult option>) option
      execute: string -> Effect -> CancellationToken -> Task<EffectResult> }
```

`execute` and `recover` receive the stable operation identity. Runtime has
already stored the operation and running attempt when execution starts.

`Returned` records successful completion. `Refused` records a request the
adapter did not accept. `Failed` records a known failed execution. `Unknown`
records an outcome the boundary cannot determine. Handler exceptions and
expired Runtime waits become `Unknown` with bounded diagnostics.

Runtime checks every exact content reference in the observation transaction.
An unavailable reference becomes an inline `Unknown` result. Reconciliation
keeps an uncertain operation open until a conclusive result can be retained.

A content-bearing result creates an `OperationChange` event on the operation's
thread. A content-free acknowledgment settles mechanically.

An interrupted `Repeatable` operation returns to `Ready`. An interrupted
`AtMostOnce` operation becomes `Uncertain`. A recovery-capable handler may
instead inspect its stable external resource and return a conclusive result.
Runtime also asks it to reconcile previously uncertain operations on later
starts.

## Built-in Tool Surface

The host assembles one registry from enabled built-in and MCP tools:

| tool | role | replay policy |
|---|---|---|
| `status` | bounded current state, pending work, outcome counts, capacity, and offered tools | repeatable read |
| `recall` | snapshot-paged search of history, current memory, and content metadata | repeatable read |
| `skill` | catalog and load activated skill instructions or package resources | repeatable read |
| `open` | open one exact local regular file | repeatable read |
| `search` | bounded path or strict UTF-8 text search with snapshot-bound pagination | repeatable read |
| `apply_patch` | preconditioned file create, update, and delete | at most once |
| `shell` | run, interact with, or terminate a durable pipe session | at most once with reconciliation |
| `subagent` | start, steer, or cancel a bounded scratch context | repeatable with stable-handle deduplication |
| `message` | deliver text to a configured persistent peer | repeatable with receiver-event deduplication |
| `<prefix>_<name>` | call one discovered MCP server tool | at most once |

`status` and `recall` are always registered. `skill` appears when enabled and a
valid package exists. Local, shell, subagent, peer, and MCP tools follow explicit
configuration.

## Skills

Skill activation reads up to 64 direct package directories. Each package binds
its directory name, frontmatter name and description, exact `SKILL.md` digest,
and bounded resource root.

`catalog` returns stable names and descriptions. `load` returns the exact
activated instruction file and rejects a file that changed after activation.
`resource` reads a bounded direct path below `scripts/`, `references/`, or
`assets/`. Strict UTF-8 resources return inline; binary resources become exact
content references.

Skill text enters the model only after an explicit tool call. Its package cannot
publish another tool or expand host authority.

## Local Files

The local adapter is explicitly `unconfined` at the process level and enforces
an application path authority. Every path resolves from the operation's
recorded thread working directory, remains below the configured root, avoids
configured exclusions, and satisfies link checks. The agent store is excluded
automatically.

`open` returns strict UTF-8 text inline when it fits. Binary or larger files
become digest-addressed references. Result metadata contains the resolved path,
digest, byte length, media type, and delivery form.

`search` supports path-name and strict UTF-8 text modes. It has entry, byte, hit,
preview, and page bounds. A continuation is bound to the search request and one
filesystem snapshot.

`apply_patch` accepts a bounded list of distinct creates, updates, and deletes.
Updates and deletes require the exact expected digest. Updates use ordered byte
offsets plus exact old and new UTF-8 text. The adapter validates and stages all
intended files before starting writes, then verifies each committed result.
Filesystem failure after a write starts returns `Unknown` with confirmed and
unresolved paths; Runtime does not repeat that at-most-once operation.

## MCP Discovery

Each configured mount owns one client and produces a list of registrations.
Discovery is atomic:

1. send `initialize` for MCP revision `2025-11-25`;
2. validate the negotiated revision, capabilities, and server identity;
3. send `notifications/initialized`;
4. follow every `tools/list` page when tool capability is present;
5. validate and namespace every declaration;
6. publish the complete list.

Pagination accepts at most 256 pages and 4,096 declarations. Repeated cursors,
invalid result shapes, and duplicate public names reject discovery. A discovery
deadline closes the physical client before returning failure.

For prefix `remote`, server tool `echo` is published as `remote_echo`. The
combined name matches `[a-zA-Z0-9_-]{1,64}`. Each declaration has a nonblank
name and object `inputSchema`; description defaults to the server name.

## MCP Calls

MCP handlers use `AtMostOnce` because a general server declaration does not
prove that its call is read-only or idempotent. The handler calls `tools/call`
with the original server name and exact JSON object as `arguments`.

The decoder accepts MCP text and image content. Text parts retain order. Text
that exceeds the inline bound becomes a digest-addressed reference. Images use
an image media type, valid base64, an 8 MiB decoded bound, and the configured
referenced-content bound. Object `structuredContent` is retained as exact JSON
text after ordinary content. An empty result becomes `{}`.

`isError: true` produces `Failed`. A valid ordinary result produces `Returned`.
A result shape that cannot be retained exactly produces `Unknown`. An expired
Streamable HTTP session produces `Refused` for that call and initializes a new
session before a later call.

## Stdio Transport

Stdio starts the configured executable directly and writes newline-delimited
JSON-RPC 2.0 to stdin. One reader routes response identifiers from stdout. Raw
writes are serialized, and stderr is drained independently.

Each message has a configured byte limit. A call deadline closes the transport,
releasing its reader, pending calls, and child process. Disposal terminates the
process tree and waits for the root process.

## Streamable HTTP Transport

Streamable HTTP sends one POST per JSON-RPC request. It accepts JSON and SSE
responses, sends `MCP-Protocol-Version`, and retains one validated
`Mcp-Session-Id`. Owner calls are ordered so session assignment is deterministic.

Response bodies and SSE events use the configured byte bound. Redirects and
cookies are disabled. Server `ping` requests receive a protocol response;
unsupported reverse requests receive a JSON-RPC error. Each call has its own
deadline and response disposal boundary.

## Console Replies

`Reply` resolves to the console handler with `AtMostOnce`. The handler requires
text content and writes one JSONL object containing the operation's global
position and reply text. It flushes stdout before returning `Returned None`, so
the acknowledgment settles without another model event.

## Trust Boundary

Tool inputs, declarations, results, files, process output, and peer content are
untrusted bytes. Each adapter uses strict bounded decoders and keeps source
identity in durable history. Configuration grants the adapter its effective
host authority. Deployment guidance is in
[Process and Network Boundary](sandbox.md).
