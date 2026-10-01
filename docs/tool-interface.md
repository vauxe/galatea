# Tool interface

Tools, replies, delegation, checks, and timers share the Call lifecycle:
record the request, then record each execution as an Attempt. This document
defines their adapters, authority, and results. Model Calls use the same
lifecycle with the response contract in [Provider boundary](providers.md).

## Call lifecycle

```text
turn commit
  -> Call admitted
  -> running Attempt
  -> adapter
  -> terminal Attempt
  -> recorded outcome and any model-facing result
```

The result window below applies to model-issued tool calls.

## Per-call admission

When committing a model response, Runtime checks each complete tool call
separately before accepting it. Rejecting one does not reject the others:

- The Call identity derives from the turn identity and the provider's call
  identity. A repeated provider item with the same arguments finds the same
  Call. Two items in one turn with the same identity and different arguments
  are malformed and both are refused.
- Admission checks contract permission, adapter fingerprint, exclusion key,
  and budget. A rejected Call produces a result Input for the next turn. It is
  never a silent drop.
- Before committing the Call, Runtime resolves the adapter and calls `bind`
  to establish its execution conditions. The adapter validates execution
  preconditions when it runs.
- Independent Calls may run in parallel under the exclusion-key and capacity
  rules. Calls that share a key run in `position` order.

A **contract key** identifies a tool declaration by the digest of its name,
description, and input schema. An adapter **fingerprint** is the digest of its
identity and configuration; recovery requires the recorded fingerprint.

## Result window

Every model-issued tool call produces one initial result Input before the next
turn. Runtime waits up to `tools.result_window_ms` for those Calls, or until a
useful Input arrives, whichever is first. A Call that settles inside the
window returns its result. A Call that has not settled returns a pending result
naming the Call; its completion arrives later as another result Input. The
model sees the same shape for a slow tool, a child Session, and a timer.

The window starts at the responding model Attempt's committed completion time.
Finishing or retrying its notifications does not start a new window.

After a pending result, completion depends on the tool. A slow tool's Attempt keeps
running past the window and completes when the adapter returns, within its deadline.
`delegate` and `timer` settle at once: the child's report and Runtime's
due-time notice are deferred completions owed by a settled Call, so no Attempt
runs for hours. Recovery delivers them when the child reports or the timer
comes due. The Call records that delivery is still owed, its destination, and
any due time and content references. Each deferred delivery commits with its
local result Input, using the Call identity for deduplication. Until delivery or explicit
cancellation, these records and referenced content survive compaction,
retention, and backup. A settled Call alone is not proof that delivery is done.

Pending results alone do not make the Session runnable. A non-pending tool
result does, including a `check` result with `pass`, `fail`, or `unknown`.
Checks requested by Runtime for ordinary children feed their final report,
without independently waking the model. Successful reply delivery does not wake
its sender;
delivery problems notify the origin. Child replies can wake the parent. Results
after cancellation follow the [cancellation
boundary](../ARCHITECTURE.md#session-state).

## Authority

Configuration and the Session binding define available authority: tools,
read and write scopes, execution environments, and external services. Child
briefs can only narrow it. Dispatch enforces authority changes since admission.
The action adapter checks its preconditions before execution; see
[Checks](#checks). A model judgment cannot grant authority or replace the
execution boundary.

Galatea does not hold a Call for human approval. When an action needs the
principal's confirmation, the model asks in a reply and waits for a sourced
answer, then issues a new Call. The adapter checks that the
confirmation covers the exact request and retains its source Input. A refusal is a result, not a pending
permission. Tools that must never run under this policy are not published.

Commands execute through the configured execution adapter, which enforces
its granted filesystem, process, and network authority. The Docker Sandbox
adapter is described in [Durable shell](shell.md); its deployment boundary is
defined in [Process and network boundary](sandbox.md).

## Adapter contract

A tool adapter publishes its declaration and binds each proposed Call before
execution. Binding is a pure operation: it validates arguments and returns the
contract fingerprint, replay policy, and optional exclusion key for that exact
request. Runtime saves those values with the Call and requires them to match
before execution or reconciliation after restart. A named check can therefore
use its selected checker's execution conditions.

`isAvailable` checks whether the current Session binding permits the tool.
Publication, discovery, and dispatch use the same check. Narrowing scope
withholds tools without deleting the Session's authorized tool selection.

The adapter receives a `ToolRequest` containing the name and arguments. A
model-issued Call separately retains the provider's tool-call identity for
native result pairing. Runtime-issued checks have no provider identity and
record their evidence through the same Call and Attempt records.

The implementation is [`ToolAdapter`](../src/Galatea.Runtime/Execution.fs).

The adapter receives the Call and Attempt identifiers, attempt kind, deadline,
arguments, and cancellation token. It reports one of these outcomes:

| outcome | meaning |
|---|---|
| `Returned` | the adapter returned a result, optionally with content |
| `Refused` | execution did not begin |
| `Failed` | execution began and failed conclusively |
| `RetryAt` | safe to retry at or after an exact instant |
| `Indeterminate` | the adapter cannot determine the external outcome |

Runtime retains returned content by digest before the terminal Attempt
commits. If retention fails, the outcome remains `Returned`, and the result
Input carries the digest, the byte length, and a bounded problem instead of
the content. The action completed, but its returned content could not be saved.
Every adapter, including MCP, follows this rule. A `Refused` or `Failed` outcome
settles the Call and sends its bounded problem to the model as the result, so
the model can correct the request.

`Repeatable` permits execution after an interrupted Attempt. After an
indeterminate outcome, `AtMostOnce` needs a reconciliation function; without
one, the Call becomes blocked. Reconciliation checks the original action's
external result without repeating that action. Adapter exceptions and expired
waits become indeterminate at the Runtime boundary. A late return is accepted
only while its exact Attempt remains running.

An exclusion key serializes Calls that share a stateful resource. An adapter
without a key promises that different calls may overlap safely or owns its own
internal serialization. A writing tool enforces the Session's granted write
scope and is published only while its binding grants write access;
[Sessions](../ARCHITECTURE.md#sessions) owns that rule.

## Operator resolution

A blocked Call is resolved by a `resolve` control Input from an authorized
principal. The control carries one value:

```fsharp
type BlockedCallResolution =
    | Retry of Problem
    | Returned of AgentContent option
    | Failed of Problem
```

| resolution | effect |
|---|---|
| `Retry reason` | record a reconciliation Attempt and reopen the Call now |
| `Returned content` | settle the Call with the confirmed result; a turn Call cannot use this case |
| `Failed reason` | settle the Call with a confirmed failure |

The result Input reaches the model like any other. Runtime rejects a
resolution for a Call that is not blocked. It never infers which resolution is
safe; the principal must supply evidence for that choice. A local client
on the [client protocol](client.md) is one source of such controls.

## Built-in tools

| tool | purpose | replay policy |
|---|---|---|
| `status` | bounded Session state, Calls, capacity, budget, and offered tools | repeatable |
| `recall` | snapshot-paged history and content search | repeatable |
| `skill` | list and load activated Skill instructions and resources | repeatable |
| `tools` | discover and select authorized tool contracts for following turns | repeatable |
| `open` | read a bounded byte range from a content reference or an authorized local regular file | repeatable |
| `search` | bounded path or strict UTF-8 text search | repeatable |
| `apply_patch` | preconditioned file create, update, and delete | at most once |
| `shell` | run, interact with, or terminate a durable sandbox command session | at most once with reconciliation |
| `check` | evaluate one requirement against an identified subject | underlying adapter policy |
| `delegate` | start, steer, or cancel a child Session | repeatable with stable identities |
| `timer` | schedule or cancel a timer; schedule settles at once and Runtime admits its completion at the due instant; cancel records the owed completion as cancelled, and no due-time notice follows | repeatable with stable identities |
| `<prefix>_<name>` | invoke one discovered MCP tool | at most once by default |

Ordinary Sessions receive `status` and `recall`. A Session receiving content
references also receives `open` for those references; local-path access still
requires its file permissions. Other tools follow the binding and configuration;
reviewers receive the subset their brief grants. Assistant text is a reply Call
and needs no tool.

## Tool discovery

Activation fixes the authorized tool registry for the process lifetime. Each model request
includes a selection of tool declarations within its size limits. Small tool
sets can be offered in full; larger catalogs use `tools` to search descriptions
and select contracts for the next request. When contracts are hidden, the
discovery tool remains offered. Selection records exact contract keys and cannot
add authority. A model may call a tool only after its declaration appeared in
that turn's request. Adapter fingerprints protect recovery; selection controls what the model sees.

App supplies one publication policy for model requests and `status`. It names
the discovery adapter and the authorized tools that remain visible after
selection: `status`, `recall`, and `open`. Runtime applies availability checks
before this policy and always retains its own `goal_decide` contract for an
open goal. Publication never grants permission to a tool.

## Replies

Assistant text becomes a reply Call: progress, a question, a result, or a
failure report. Root replies go to their origin channel; child replies go to
their parent. Replies communicate with the recipient; goal outcomes record
whether an objective completed, failed, or was cancelled. A reply alone does
not establish goal success. Ordinary conversations need no goal.

External reply delivery is at most once: record the Attempt before writing, then
retain the receipt or unknown outcome. Unknown delivery is not resent
automatically. Parent-child delivery is local and commits its Input with the
receipt, so recovery deduplicates it. Replies and goal outcomes appear through
the [client protocol](client.md#outbound-objects). Runtime records a root goal
outcome and a reply Call to its origin in one transaction; the callback receives
its structured goal state. Delivery failure does not undo the goal outcome.

## Goal decisions

Runtime offers `goal_decide` whenever the Session has an open goal, including
when tool discovery has selected a smaller catalog. Model requests and `status`
use the same tool catalog rules. The request presents the exact recorded goal
and required checks before the first turn, after revision, and after compaction,
outside the stable instruction prefix. This runtime tool needs no filesystem
or process grant. Its decision authority
comes from the goal; ordinary Sessions cannot use it to create one.

Arguments contain `action`, `reason`, `progress`, and `relevant`. `progress`
names recorded result Call IDs; `relevant` names unfinished Calls that still
matter. `continue` and `wait` also require `next`. `complete` requires
`versions`, mapping required check names to exact input digests, and `evidence`,
listing the corresponding check Call IDs. `fail` needs no passing evidence.
The tool rejects additional fields, including objective or requirement changes.

The decision must be the response's only tool request. Runtime verifies its
native parent, published declaration, goal revision, and request snapshot
before applying it. Successful decisions retain their native result for future
replay without independently waking the model. A `continue` decision schedules
work through its tracked continuation, which revision or clearing can retire.
A rejected decision returns a normal tool result for correction. Invalid decisions from a current
request count toward the no-progress limit; obsolete or unauthorized decisions
do not. Decision effects and their receipt commit in one transaction.

Check receipts identify their Runtime Call so the model can cite them directly.
`status` also lists current check evidence and recent result Call IDs, including
after context has been compacted. Required checks are obtained through ordinary
`check` calls; a natural model stop does not schedule them automatically.

## Completion and publication

A goal succeeds when the working model submits a valid completion decision and all
required checks pass for the reported outputs. Relevant unfinished work must
be resolved first. Missing, failed, or unknown checks prevent success, but
never prevent progress updates or failure reports. [Goals](../ARCHITECTURE.md#goals)
defines continuation and waiting.

Evidence identifies what was checked: exact artifact digests or a snapshot
supplied by the execution environment. Checks run against that version, and
the completion record names it. If the work changes, evidence for an older
version cannot verify the new output. An artifact check that cannot establish which
version it examined returns `unknown`. Live service checks record what was
observed and when; they do not certify future service state.

Runtime validates the recorded requirement, input version, and verdict. It
does not track arbitrary external changes or lock all workspace writes around
completion. The check adapter or execution environment supplies a stable input
when the check needs one.

Publishing, deploying, or sending an artifact is an ordinary tool action. Its
adapter binds the exact output, checks any required evidence and confirmation,
and enforces its own authority and replay contract. Goal completion alone does
not authorize publication.

## Checks

A **check** runs a configured command, tool, or review against specified input.
Its result names the requirement, checked input, verdict (`pass`, `fail`, or
`unknown`), and evidence. The Call already records the adapter's contract
fingerprint. A successfully executed test runner may still report failing tests.
For the same check and input version, the latest verdict supersedes earlier
results; an old pass cannot hide a newer failure or unknown result.

- Executable checks use normal tool authority, deadlines, and replay policy.
  An inconclusive observation produces `unknown`.
- Reviews use ordinary child Sessions with the objective, rubric, selected
  evidence, and permitted tools. They omit the producer's conversation and
  private plan by default; the brief may provide attributed context. A review
  is fallible and returns through the ordinary report path.

The `check` tool runs a named `tools.checks` entry. The working model requests
checks when it needs evidence and can reuse available passing evidence for the
reported version. Waiting or continuing does not require those checks. A
pending review releases the model slot; its final result arrives through the
ordinary deferred report path. The working model reads it before deciding
whether to complete or continue.

An action adapter may require confirmation or matching check evidence before
execution. It validates these against the exact request and returns `Refused`
with a reason when they are absent or invalid. There is no general hook engine
around model turns, tools, replies, or compaction. Tests, formatters, and reviews
remain ordinary Calls.

Requirements come from the principal's goal request, configured defaults, or
a child brief. The model may add evidence or ask for a revision, but cannot
remove required checks. Children cannot weaken inherited requirements.

## Results by reference

When a tool result exceeds `tools.inline_result_bytes`, Runtime saves its full
content separately. The model receives a preview and a reference containing
the digest, byte length, and media type; `open` can read the needed range.
This limit applies to all tools, including MCP results and shell output slices.
Check receipts remain inline as Runtime evidence; their large details use references.
Text previews show the beginning and end, with the omitted byte range stated.

`open` accepts either a content reference or a local path, plus an offset and
optional byte count. Reference reads go through Runtime's content API, which
checks access, metadata, and digest; they do not expose paths under `store/`
or grant workspace access. Missing or removed content returns `unavailable`,
not a replacement read from the original file. Local-path behavior follows
[Local file tools](#local-file-tools).

## Skills

Skill activation reads installed roots from `skills/` and selected Agent Plugin
`skills/` components without creating workspace copies. Each immediate package
directory is processed in stable order. A valid package binds its directory,
frontmatter name and description,
and exact `SKILL.md` digest. Invalid individual packages produce notices and do
not invalidate other packages.

The `skill` tool lists activated packages and loads instructions or resources.
The activated adapter fingerprint binds each package name, directory, and
instruction digest. Instruction loads recheck that digest; changed instructions
require reactivation. Resource loads accept a package name and relative path,
read at most 1 MiB, and return the digest observed by that call. The path
must remain inside the package through every segment and cannot traverse links.

Strict UTF-8 files return inline when they fit. Binary or larger resource bytes
become exact content references. Skill instructions influence the model only
after the model loads them. `allowed-tools` in Skill frontmatter is advisory
and maps to no permission.

## Local file tools

Configured roots and exclusions bound local authority. Each Session selects
read and write paths within them, plus any granted notes paths. Paths resolve
from its working directory, remain within the relevant scope, avoid exclusions,
and satisfy link checks. The `store/` directory is
automatically excluded. The roots and sorted exclusions contribute to adapter
fingerprints.

`open` reads an offset and optional byte count. It returns strict UTF-8 inline
when possible and otherwise returns a digest-addressed reference. Result
metadata contains the resolved path, selected-range digest, whole-file length,
range bounds, completion flag, media type, and delivery form.

`search` supports path-name and strict UTF-8 text modes. Entry, byte, hit,
preview, and page limits bound each search. A continuation binds the request
and scan progress. Search observes a live filesystem; pages do not promise an
immutable snapshot. Reads and edits recheck the files they use.

`apply_patch` accepts distinct create, update, and delete items. Updates and
deletes require a version precondition. The model-facing adapter may accept
patches or exact text replacements; it resolves them against the observed
version into unambiguous edits. Byte offsets are not a universal model
interface. The adapter validates and stages the
complete request before writing, then verifies each changed path. Concurrent
patches to overlapping paths serialize the version check and writes together;
checking the version before waiting for a lock is insufficient. This coordinates
Galatea file-tool writes, not arbitrary shell or external writers; those require
shared write ownership or an isolated workspace. A failure
after writes begin returns `Indeterminate` with confirmed and unresolved path
states; its at-most-once Call is not executed again automatically. A
Session without any granted write paths cannot call it. Child access follows its granted
paths, independently of its working directory. The ledger records each patched
path's old and new digest. Workspace versioning and checkpoints belong to the
execution environment, such as git, rather than the Call lifecycle.

## MCP discovery

Each configured MCP mount activates atomically:

1. send `initialize` for revision `2025-11-25`;
2. validate the negotiated revision, server identity, and capabilities;
3. send `notifications/initialized`;
4. follow every `tools/list` cursor;
5. validate and namespace all declarations;
6. publish the complete registration set.

Discovery bounds pages, bytes, and declarations. Repeated cursors,
invalid shapes, duplicate names, or incomplete discovery reject the mount.
For prefix `remote`, server tool `echo` becomes `remote_echo`.

A mount marked `writes: true` in configuration changes external state and is
withheld where the binding has no write authority. Mount identities include
namespace, endpoint, and credential binding; distinct authorized mounts may
use the same endpoint. MCP calls default to `AtMostOnce`; a configured adapter
may declare stronger replay guarantees when the service contract establishes
them. Protocol annotations alone do not establish idempotence. Galatea sends the original server name and exact JSON object as
`arguments`. Text, image, audio, and `structuredContent` results are decoded in
order under content bounds. `isError: true` becomes `Failed`. A malformed
post-call result becomes `Indeterminate` because the server may already have
performed the call. An unretainable result follows the
[adapter contract](#adapter-contract): `Returned` with digest and problem.

MCP capabilities are negotiated by the adapter. Resources and prompts can map
to sourced content; sampling and elicitation require an explicitly enabled
path through recorded model Calls or principal input. Unsupported requests
receive a protocol error. A server request cannot grant itself execution
authority or bypass budgets and input admission.

## MCP transports

Stdio starts the configured executable and exchanges newline-delimited JSON-RPC
2.0 over pipes. Writes are serialized; one reader routes response identities;
stderr is drained separately. Closing a failed or expired transport releases
pending calls and terminates its process tree.

Streamable HTTP sends one POST per JSON-RPC request. It accepts bounded JSON or
SSE responses, sends `MCP-Protocol-Version`, and retains one validated
`Mcp-Session-Id`. `mcp[].auth` names an environment variable or token
file whose value is sent as a bearer token. Redirects and cookies are disabled.
Supported reverse requests receive a protocol response; unsupported requests
receive a JSON-RPC error.

## Packages

Load Agent Skills packages and the `skills/` component of selected Agent Plugins
under [Skills](#skills). Loading reads instructions and resources; it does not
execute code or grant authority. Workspace instructions enter the request
under [Context and memory](memory.md#request).

The model may run bundled scripts through `shell` when the configured sandbox
exposes those files. Galatea does not copy packages into the workspace or change
sandbox mounts when loading a Skill. Script execution follows the sandbox's
normal permissions.

Tools and MCP mounts, named checks, and delegation presets use explicit
configuration. Other plugin components produce an unsupported-component notice.
Additional integrations use the existing adapter boundaries when needed.

## Trust boundary

Tool arguments, declarations, results, files, process output, package content,
and Inputs are untrusted data. Their owning adapters use strict bounded
decoders, preserve principal and source identity, and expose only explicitly
configured authority. Content cannot grant authority or change requirements; see
[Design principles](../ARCHITECTURE.md#design-principles). Runtime supplies
durable request and outcome records; the App adapter and its execution
environment supply external authority.
