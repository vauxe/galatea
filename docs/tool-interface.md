# Tool interface

A capability is an action that the model may request, such as calling a tool,
sending a reply, or scheduling a reminder. Galatea never performs one as an
unrecorded function call. It first commits one logical capability `Operation`,
then records each execution as an `Attempt`.

## Capability lifecycle

Every model-visible external tool uses the same path:

```text
ToolPublication
  -> CapabilityCall.Tool
  -> capability Operation
  -> running Attempt
  -> CapabilityAdapter
  -> terminal Attempt
  -> optional CapabilityResult Event
```

Built-in tools and MCP-discovered tools share this contract. Replies and
reminders are other `CapabilityCall` variants and use the same Operation and
Attempt lifecycle. Profile, goal, and memory updates are pure `StateChange`
values applied inside the Decision transaction.

## Publications and registry

App registers a tool with:

```fsharp
type ToolRegistration =
    { name: string
      description: string
      inputSchema: string
      handler: CapabilityAdapter }
```

`ToolRegistry` validates the configured count, bounded nonblank fields, JSON
object schemas, unique names, unique contracts, and adapter identity. It derives
the public contract from:

```text
name + description + input schema -> ToolContractKey
```

The provider sees these exact fields. A native tool call becomes a
`ToolRequest` carrying the same contract key and exact JSON object input.
Runtime resolves only that key. Changing any public field creates a different
contract.

The registry folds the public contract digest, adapter fingerprint, replay
policy, and result-Event rule into the final capability fingerprint. This
fingerprint is a digest used to detect changes in meaning. An Operation that is
not yet `Settled` therefore cannot silently move to a different handler. Names
beginning with `galatea_` remain reserved for Core semantic functions.

## Adapter contract

```fsharp
type CapabilityAdapter =
    { adapter: string
      fingerprint: CapabilityFingerprint
      replayPolicy: ReplayPolicy
      createsResultEvent: bool
      exclusionKey:
        OperationId -> CapabilityCall -> Result<ExclusionKey option, Problem>
      reconcile:
        (AttemptContext
          -> CapabilityCall
          -> CancellationToken
          -> Task<CallOutcome<AgentContent option>>) option
      execute:
        AttemptContext
          -> CapabilityCall
          -> CancellationToken
          -> Task<CallOutcome<AgentContent option>> }
```

App's provider decoder accepts only strict JSON-object arguments and creates a
bounded `ToolRequest`. Core validates the typed `CapabilityCall` and its
contract permission. Before committing the Operation, Runtime resolves the
adapter and calls `exclusionKey`; that function may reject input needed to
identify a shared resource. The adapter's decoder is the executable validator
for the remaining tool-specific fields. It runs in `execute` or `reconcile`
after Runtime stores a running Attempt.

The adapter receives stable Operation and Attempt identities, Attempt kind,
deadline, exact call, and cancellation. The published JSON Schema defines the
model-facing contract and contributes to the contract key.

The adapter returns one common outcome:

| outcome | meaning |
|---|---|
| `Returned` | accepted completion, optionally with content |
| `Refused` | execution did not begin |
| `Failed` | execution began and failed conclusively |
| `RetryAt` | safe to retry at or after an exact instant |
| `Indeterminate` | the boundary cannot prove the external outcome |

Runtime tries to retain returned content by digest before the terminal Attempt
commits. If retention fails, the Attempt records `RecordedOutput.NotStored`
with the computed digest and a bounded problem; the adapter outcome remains
`Returned`. When `createsResultEvent` is true, terminal completion and the
derived Event commit together, and that Event carries the returned content
when present. A conclusive `Refused` or `Failed` outcome also marks such an
Operation `Settled` and sends its bounded problem through that Event, so the
model can correct the request. A capability without a result Event is marked
`Blocked` on a conclusive problem because it has no causal feedback path.
Content-free completion can mark an Operation `Settled` without another model
turn.

`Repeatable` permits execution after an interrupted Attempt. After an
indeterminate outcome, `AtMostOnce` needs a reconciliation function; without
one, the Operation becomes `Blocked`. Reconciliation checks the original
action's external result without repeating that action. Adapter exceptions and
expired waits become indeterminate at the Runtime boundary. A late return is
accepted only while its exact Attempt remains running.

An exclusion key serializes Operations that share a stateful resource. An
adapter without a key promises that different calls may overlap safely or owns
its own internal serialization.

## Operator resolution

`AgentOperation.resolve` is a `Galatea.Runtime` host API, not a CLI command. A
host uses it only after an Operation is `Blocked` and an operator or external
reconciliation process has established new evidence.

The resolution type is:

```fsharp
type BlockedOperationResolution =
    | Retry of Problem
    | Returned of AgentContent option
    | Failed of Problem
```

The caller supplies content limits, an open store, the Operation identity, an
`EventSource` that identifies the resolver, the resolution time, and one value
above:

```fsharp
AgentOperation.resolve
    contentLimits
    store
    operationId
    source
    resolvedAt
    resolution
```

| resolution | effect |
|---|---|
| `Retry reason` | record a reconciliation Attempt and reopen the same Operation at `resolvedAt` |
| `Returned content` | settle a capability Operation with the confirmed result; a model Operation cannot use this case |
| `Failed reason` | settle the Operation with a confirmed failure |

When the capability creates a result Event, `Returned` or `Failed` commits that
Event with the resolution Attempt. The function returns the optional stored
Event. It rejects a non-blocked Operation and never infers which resolution is
safe; that evidence belongs to the host boundary.

## Built-in tools

The host composes one registry:

| tool | purpose | replay policy |
|---|---|---|
| `status` | bounded current state, work, capacity, and offered tools | repeatable |
| `recall` | snapshot-paged history, memory, and content search | repeatable |
| `skill` | list and load activated Skill instructions and resources | repeatable |
| `open` | read an exact byte range from a local regular file | repeatable |
| `search` | bounded path or strict UTF-8 text search | repeatable |
| `apply_patch` | preconditioned file create, update, and delete | at most once |
| `shell` | run, interact with, or terminate a durable sandbox command session | at most once with reconciliation |
| `subagent` | start, steer, or cancel a scratch context | repeatable with stable identities |
| `<prefix>_<name>` | invoke one discovered MCP tool | at most once |

`status` and `recall` are always published. Other entries follow host
configuration and activation. Console reply is a capability adapter but is
published through the semantic reply permission rather than the external tool
list.

## Skills

Skill activation accepts roots from `<agent>/skills/` and selected Agent Plugin
`skills/` components. Each immediate package directory is processed in stable
order. A valid package binds its directory, frontmatter name and description,
and exact `SKILL.md` digest. Invalid individual packages produce notices and do
not invalidate other packages.

The `skill` tool lists activated packages and loads instructions or resources.
The activated adapter fingerprint binds each instruction digest. Instruction
loads recheck that digest. Resource loads accept a package name and relative
path; their result carries the resource digest observed by that call. The path
must remain inside the package through every segment and cannot traverse links.

Strict UTF-8 files return inline when they fit. Binary or larger resource bytes
become exact content references. Skill instructions influence the model only
after the model loads them; package content does not expand host authority.

## Local file tools

The local authority is one root plus explicit exclusions. Every selected path
resolves from the Operation's recorded thread working directory, remains below
the root, avoids exclusions, and satisfies link checks. The agent store is an
automatic exclusion. The root and sorted exclusions contribute to adapter
fingerprints.

`open` reads an offset and optional byte count. It returns strict UTF-8 inline
when possible and otherwise returns a digest-addressed reference. Result
metadata contains the resolved path, selected-range digest, whole-file length,
range bounds, completion flag, media type, and delivery form.

`search` supports path-name and strict UTF-8 text modes. Entry, byte, hit,
preview, and page limits bound each search. A continuation binds the exact
request to one observed filesystem snapshot.

`apply_patch` accepts distinct create, update, and delete items. Updates and
deletes require the exact current digest. Updates carry ordered byte offsets
with exact old and new UTF-8 text. The adapter validates and stages the complete
request before writing, then verifies each changed path. A failure after writes
begin returns `Indeterminate` with confirmed and unresolved path states; its
at-most-once Operation is not executed again automatically.

## MCP discovery

Each configured MCP mount activates atomically:

1. send `initialize` for revision `2025-11-25`;
2. validate the negotiated revision, server identity, and capabilities;
3. send `notifications/initialized`;
4. follow every `tools/list` cursor;
5. validate and namespace all declarations;
6. publish the complete registration set.

Discovery accepts at most 256 pages and 4,096 declarations. Repeated cursors,
invalid shapes, duplicate names, or incomplete discovery reject the mount.
For prefix `remote`, server tool `echo` becomes `remote_echo`.
This client consumes server-published tools as model-facing capabilities. MCP
does not provide Galatea with agent identity, delegation, mailboxes, or an
Agent-to-Agent lifecycle.

MCP calls use `AtMostOnce` because the protocol declaration does not establish
idempotence. Galatea sends the original server name and exact JSON object as
`arguments`. Text, image, audio, and `structuredContent` results are decoded in
order under content bounds. `isError: true` becomes `Failed`. A malformed or
unretainable post-call result becomes `Indeterminate` because the server may
already have performed the call.

## MCP transports

Stdio starts the configured executable and exchanges newline-delimited JSON-RPC
2.0 over pipes. Writes are serialized; one reader routes response identities;
stderr is drained separately. Closing a failed or expired transport releases
pending calls and terminates its process tree.

Streamable HTTP sends one POST per JSON-RPC request. It accepts bounded JSON or
SSE responses, sends `MCP-Protocol-Version`, and retains one validated
`Mcp-Session-Id`. Owner calls are ordered for deterministic session assignment.
Redirects and cookies are disabled. Supported reverse requests receive a
protocol response; unsupported requests receive a JSON-RPC error.

## Console reply

The reply adapter uses `AtMostOnce`. It accepts text content, reads the
Operation's global position, writes one JSONL object to stdout, and flushes
before returning content-free success. For example:

```json
{"sequence":12,"text":"reply text"}
```

## Trust boundary

Tool arguments, declarations, results, files, process output, and package
content are untrusted input. Their owning adapters use strict bounded decoders,
preserve source identity, and expose only explicitly configured authority.
Runtime supplies durable request and outcome records; the App adapter and its
execution environment supply external authority.

## Related documents

| subject | document |
|---|---|
| tool configuration | [Layout and configuration](layout-and-config.md) |
| durable shell details | [Durable shell](shell.md) |
| process and network authority | [Process and network boundary](sandbox.md) |
