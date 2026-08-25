# Tool Interface

## One Capability Path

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

## Publications and Registry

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
policy, and result-Event rule into the final capability fingerprint. Pending
work therefore cannot silently move to a handler with different meaning.
Names beginning with `galatea_` remain reserved for Core semantic functions.

## Adapter Contract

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

A returned content value is persisted by digest before the terminal Attempt
commits. When `createsResultEvent` is true, terminal completion and the derived
Event commit together. A conclusive `Refused` or `Failed` outcome also settles
such an Operation and sends its bounded problem through that Event, so the
model can correct the request. A capability without a result Event blocks on a
conclusive problem because it has no causal feedback path. Content-free
completion can settle without another model turn.

`Repeatable` permits execution after an interrupted Attempt. `AtMostOnce`
requires a reconciliation function or blocks after an indeterminate outcome.
Adapter exceptions and expired waits become indeterminate at the Runtime
boundary. A late return is accepted only while its exact Attempt remains
running.

An exclusion key serializes Operations that share a stateful resource. An
adapter without a key promises that different calls may overlap safely or owns
its own internal serialization.

## Built-in Surface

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
| `message` | deliver bounded text to a configured peer | repeatable with Event deduplication |
| `<prefix>_<name>` | invoke one discovered MCP tool | at most once |

`status` and `recall` are always published. Other entries follow host
configuration and activation. Console reply is a capability adapter but is
published through the semantic reply permission rather than the external tool
catalog.

## Skills

Skill activation accepts roots from `<agent>/skills/` and selected Agent Plugin
`skills/` components. Each immediate package directory is processed in stable
order. A valid package binds its directory, frontmatter name and description,
and exact `SKILL.md` digest. Invalid individual packages produce notices and do
not invalidate other packages.

The `skill` tool supports catalog, instruction load, and resource load. The
activated adapter fingerprint binds each instruction digest. Instruction loads
recheck that digest. Resource loads accept a package name and relative path;
their result carries the resource digest observed by that call. The path must
remain inside the package through every segment and cannot traverse links.

Strict UTF-8 files return inline when they fit. Binary or larger resource bytes
become exact content references. Skill instructions influence the model only
after the model loads them; package content does not expand host authority.

## Local Files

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

## MCP Discovery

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

MCP calls use `AtMostOnce` because the protocol declaration does not establish
idempotence. Galatea sends the original server name and exact JSON object as
`arguments`. Text, image, audio, and `structuredContent` results are decoded in
order under content bounds. `isError: true` becomes `Failed`. A malformed or
unretainable post-call result becomes `Indeterminate` because the server may
already have performed the call.

## MCP Transports

Stdio starts the configured executable and exchanges newline-delimited JSON-RPC
2.0 over pipes. Writes are serialized; one reader routes response identities;
stderr is drained separately. Closing a failed or expired transport releases
pending calls and terminates its process tree.

Streamable HTTP sends one POST per JSON-RPC request. It accepts bounded JSON or
SSE responses, sends `MCP-Protocol-Version`, and retains one validated
`Mcp-Session-Id`. Owner calls are ordered for deterministic session assignment.
Redirects and cookies are disabled. Supported reverse requests receive a
protocol response; unsupported requests receive a JSON-RPC error.

## Console Reply

The reply adapter uses `AtMostOnce`. It accepts text content, reads the
Operation's global position, writes one JSONL object to stdout, and flushes
before returning content-free success:

```json
{"sequence":12,"text":"reply text"}
```

## Trust Boundary

Tool arguments, declarations, results, files, process output, package content,
and peer messages are untrusted input. Their owning adapters use strict bounded
decoders, preserve source identity, and expose only explicitly configured
authority. Runtime supplies durable intent and outcome; the App adapter and its
execution environment supply external authority.
