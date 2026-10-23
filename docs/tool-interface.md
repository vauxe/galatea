# Tool interface

Tools, replies, delegation, checks, and timers share the Call lifecycle.
Runtime records the request before it records each execution as an Attempt.
This document defines their adapters, authority, and results.
Model Calls use the same lifecycle with the response contract in
[Provider boundary](providers.md).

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

When Runtime commits a model response, it checks each complete tool call
separately. Rejection of one call does not reject the others.

- The Call identity derives from the turn identity and the provider's call
  identity. Repeated items with the same identity and arguments identify one
  Call. Conflicting arguments under one provider identity produce a diagnostic.
  Runtime admits neither conflicting item.
- Admission validates the requested tool against the published contracts.
  It binds the adapter fingerprint, replay policy, and exclusion key.
  A rejected tool request produces a result Input for the next turn.
- Before Runtime commits the Call, it resolves the adapter and calls `bind`.
  The [adapter contract](#adapter-contract) defines this operation.
- Independent Calls can run in parallel within exclusion-key and capacity
  limits. Calls with the same key run in `position` order.

Ordinary tool Calls do not reserve model tokens. Model Attempts reserve tokens
under the [budget rules](../ARCHITECTURE.md#budgets-and-limits).
Session pauses and resource limits can prevent tool dispatch.

A **contract key** identifies a tool name and its input schema.
App tools and Runtime's `goal_decide` derive it from those fields.
Description edits change the model request, but do not invalidate recorded execution bindings.
An adapter **fingerprint** identifies its execution contract and configuration.
Adapters derive fingerprints from their declaration, authority, and relevant configuration, without manually numbered prefixes.
Runtime uses a fixed identity for its internal reply delivery.
Recovery requires the recorded fingerprint.
Reply Calls deliver child output to a parent Session. Dispatch requires a child assignment.
Retry preserves the recorded fingerprint; it does not rebind a Call to another adapter.
Saved tool selections also use contract keys.

An **exclusion key** identifies a resource that requires serial execution.

## Result window

Each model-issued tool call produces one initial result Input before the next
turn. Runtime waits for those Calls until `tools.result_window_ms` expires or
a useful Input arrives. The first event ends the wait.
If a Call settles within the window, Runtime returns its result.
Otherwise, Runtime returns a pending result that names the Call.
Its completion arrives later as another result Input.

The model sees the same result structure for slow tools, child Sessions, and
timers. The window uses the responding model Attempt's stored completion time.
A restart preserves the remaining wait.
Completion or retry of notifications does not restart the window.

After a pending result, a slow tool's Attempt continues until the adapter
returns or its deadline expires. The `delegate` and `timer` start operations
settle without this wait. Their settled Calls still owe deferred completions:
a child report or a timer notice. Recovery delivers these completions when the
child reports or the timer becomes due.

The deferred record identifies the destination, delivery state, due time, and
content references. Each delivery commits with its local result Input.
The Call identity prevents duplicate delivery. Until delivery or explicit
cancellation, these records and references survive compaction, retention, and
backup. A settled Call does not prove that delivery completed.

Pending results alone do not make a Session runnable. Other tool results do,
including `check` results with `pass`, `fail`, or `unknown`.
Runtime-requested checks for ordinary children feed their final reports without
independently waking their models. Successful reply delivery does not wake the
sender. Delivery problems notify the origin, and child replies can wake the
parent. Results after cancellation follow the
[cancellation boundary](../ARCHITECTURE.md#session-state).

## Authority

Configuration and the Session binding define the available authority.
This authority covers tools, file scopes, execution environments, and external
services. Child briefs can only narrow it. At dispatch, Runtime enforces authority changes
since admission. Before execution, the action adapter checks its [preconditions](#checks).
Model judgment cannot grant authority or replace the
execution boundary.

Galatea does not hold Calls for human approval. If an action requires user
confirmation, the model asks in a reply. It waits for an answer with a recorded
source before it issues a new Call. The adapter must verify that confirmation
covers the exact request. It must retain the source Input.
A refusal returns a result instead of leaving permission pending.

Configuration must withhold tools that cannot run under this policy.
Commands use the configured execution adapter, which enforces its filesystem,
process, and network authority. [Durable shell](shell.md) defines the Docker
Sandbox adapter. [Process and network boundary](sandbox.md) defines its
deployment boundary.

## Adapter contract

An adapter publishes a tool declaration and binds each proposed Call before
execution. Binding is a pure operation for the exact request.
It returns the adapter fingerprint, replay policy, and optional exclusion key.
Runtime saves these values with the Call. Before execution or recovery
reconciliation, Runtime requires matching values.

A named check uses its selected checker's execution conditions. Binding can
reject invalid arguments. Before the action starts, the adapter validates
remaining arguments and execution preconditions.

`isAvailable` checks the Session's identity, assignment, and binding before offering the tool.
Publication, discovery, and dispatch use the same check.
A narrower scope withholds tools without deleting the Session's authorized
selection.

The adapter receives a `ToolRequest` with the tool name and arguments.
A model-issued Call separately retains the provider's tool-call identity for
native result pairing. Runtime-issued checks have no provider identity.
They record evidence through the same Call and Attempt records.
[`ToolAdapter`](../src/Galatea.Runtime/Execution.fs) defines the interface.

The adapter also receives Call and Attempt identifiers, attempt kind, deadline,
and cancellation token. It reports one outcome:

| outcome | meaning |
|---|---|
| `Returned` | The adapter returned ordinary content or a typed check report. |
| `Refused` | Execution did not start. |
| `Failed` | Execution started and failed conclusively. |
| `RetryAt` | The action can safely retry at or after the specified instant. |
| `Indeterminate` | The adapter cannot determine the external outcome. |

Adapters validate arguments before execution and return complete results afterward.
Runtime applies content limits to result presentation.
Ledger failures stop dispatch.
Adapters propagate `StoreFailure`; they must not convert it into an external outcome.

`ToolOutput.Content` carries optional ordinary content. `ToolOutput.Check` carries a `CheckReport` with its `checkName`, verdict, and details.
The external receipt field `requirement` identifies this configured check name.
Runtime saves the check fields independently of displayed text and applies presentation retention to the details.
Only a named check can return check evidence. Runtime validates its requirement against the admitted Call and configured checks.
Model-facing receipts add the Runtime Call identity when rendered. Adapter execution evidence never derives from those receipts.
Operator resolution accepts the same typed check evidence. Displayed receipts are not an input format.

Before the terminal Attempt commits, Runtime retains returned content by
digest. If retention fails, the outcome remains `Returned`.
The result Input carries the digest, byte length, and bounded problem instead
of the content. The action completed, but Runtime could not save its content.
All adapters, including MCP, follow this rule.

A `Refused` or `Failed` outcome settles the Call. Runtime sends its bounded
problem to the model as a result. The model can then correct the request.

`Repeatable` permits execution after an interrupted Attempt. After an
indeterminate outcome, `AtMostOnce` requires a reconciliation function.
Without that function, the Call becomes blocked. Reconciliation observes the
original action's external result without repeating the action.
Except for ledger failures, Runtime treats adapter exceptions and expired waits as indeterminate outcomes.
Runtime accepts a late return only while that exact Attempt remains running.

An exclusion key serializes Calls that share a stateful resource.
Without a key, an adapter must support safe overlap or serialize its own calls.
Local writing tools enforce the Session's write scope.
Runtime publishes them only while the binding grants write access.
[Sessions](../ARCHITECTURE.md#sessions) defines that rule.

## Operator resolution

The user resolves a blocked Call through a `resolve` control
Input. The control carries one value:

```fsharp
type BlockedCallResolution =
    | Retry of Problem
    | Returned of ToolOutput
    | Failed of Problem
```

| resolution | effect |
|---|---|
| `Retry reason` | Record a reconciliation Attempt and reopen the Call now. |
| `Returned output` | Settle the Call with ordinary content or a typed check report. A turn Call cannot use this case. |
| `Failed reason` | Settle the Call with the confirmed failure. |

The result Input reaches the model through the normal result path.
If the Call is not blocked, Runtime rejects the resolution.
The user must supply nonempty evidence for the choice.
Runtime does not infer which resolution is safe.
`Returned` must include nonempty content or check details.
A check result must identify the configured requirement requested by its Call.
A passing check must include the digest of its checked input.
A local [client](client.md) can send these controls.

## Built-in tools

| tool | purpose | replay policy |
|---|---|---|
| `status` | Show bounded Session state, Calls, capacity, budget, check evidence, and offered tools. | repeatable |
| `recall` | Search history and content with snapshot pagination. | repeatable |
| `skill` | List and load activated Skill instructions and resources. | repeatable |
| `tools` | Discover and select authorized tool contracts for subsequent turns. | repeatable |
| `open` | Read a bounded byte range from a content reference or authorized local regular file. | repeatable |
| `search` | Search bounded paths or strict UTF-8 text. | repeatable |
| `apply_patch` | Create, update, or delete files with preconditions. | at most once |
| `shell` | Run, interact with, or terminate a durable sandbox command session. | at most once with reconciliation |
| `check` | Evaluate one requirement against an identified subject. | underlying adapter policy |
| `delegate` | Start, steer, or cancel a child Session. | repeatable with stable identities |
| `timer` | Schedule or cancel a timer. | repeatable with stable identities |
| `<prefix>_<name>` | Invoke one discovered MCP tool. | at most once by default |

A timer schedule Call settles immediately. At the due instant, Runtime admits
its deferred completion. Cancellation records that completion as cancelled.
Runtime then sends no due-time notice.
Timer due times and goal deadlines use `YYYY-MM-DDTHH:mm:ssZ`, with optional fractional seconds of up to seven digits.

Ordinary Sessions receive `status` and `recall`. Sessions with content references
also receive `open` for those references. Local paths still require file
permissions. Other tools follow the binding and configuration.
Reviewers receive the subset that their brief grants.
Root assistant text publishes from the committed model result.
Child assistant text admits a delivery Call without a tool request.

## Tool discovery

Activation fixes the authorized tool registry for the process lifetime.
Each model request contains selected tool declarations within its size limits.
Small catalogs can appear in full. Larger catalogs use `tools` to search
descriptions and select contracts for the next request.
While other contracts remain hidden, Runtime still offers the discovery tool.

Selection records exact contract keys without adding authority.
The model can call only tools declared in that turn's request.
A selection contains at most 32 contracts and 64 KiB of descriptions and schemas.
Discovery validation and automatic catalog selection share the limits and byte calculation in `ToolPublicationPolicy`.
Adapter fingerprints protect recovery. Selection controls model visibility.

App supplies one publication policy for model requests and `status`.
The policy identifies the discovery adapter and the authorized tools that
remain visible after selection: `status`, `recall`, and `open`.
Runtime checks availability before it applies this policy.
For an open goal, Runtime also retains its own `goal_decide` contract.
Publication never grants tool permission.

## Replies

Root assistant text remains in the committed model Attempt.
Runtime publishes its ordered text parts after the transaction succeeds.
Ordinary text needs no separate Call, Attempt, replay policy, or delivery callback.
Cancelled turns retain their observed output but publish no reply.
After reconnecting, clients recover text from model history; live notifications are not a durable delivery queue.

Oversized-input refusals publish their retained control Input without a reply Call.

Child replies admit delivery Calls to their parent.
Local parent-child delivery commits the Input and receipt together.
Recovery uses this record to prevent duplicates.
Goal outcomes record completion, failure, or cancellation.
A reply alone does not establish goal success. Ordinary conversations need no goal.

The [client protocol](client.md#outbound-objects) exposes replies and recorded goal state.
Session snapshots carry goal state after commit and on reconnection.
Root goal updates require no delivery Call, Attempt, or callback.
Child waiting notices retain transactional delivery to their parent.

## Goal decisions

For every open goal, Runtime offers `goal_decide`, including with a reduced
tool catalog. Model requests and `status` use the same catalog rules.
Outside the stable instruction prefix, the request presents the exact recorded
goal and required checks. This presentation occurs before the first turn,
after revision, and after compaction. The tool requires no filesystem or
process grant. Its authority comes from an existing goal; it cannot create one.

Arguments contain `action` and `reason`. The actions are `wait`, `complete`,
and `fail`. Each action has these additional fields:

| action | additional fields |
|---|---|
| `wait` | `calls` lists unfinished Call IDs to wait for. An empty list waits for new input. |
| `complete` | No additional fields. Runtime then verifies the goal. |
| `fail` | No additional fields. |

The `reason` explains the decision or needed input.
The tool rejects duplicate fields and fields outside the selected action's
contract. It cannot change objectives or requirements.
There is no `continue` action. After an active goal stops without a decision,
Runtime can admit a bounded continuation under [Goals](../ARCHITECTURE.md#goals).

The decision must be the complete response's only tool request.
Before applying it, Runtime verifies the native parent, published declaration,
goal revision, and request snapshot. Successful decisions retain their native
result for replay without independently waking the model.
Revision or clearing retires queued automatic continuations.

A rejected decision returns a normal tool result for correction.
Invalid decisions from current requests consume the continuation allowance.
Obsolete or unauthorized decisions do not consume it.
Decision effects and the receipt commit in one transaction.

A valid `complete` decision starts verification under [Goals](../ARCHITECTURE.md#goals).
Runtime admits one Call for each required check, with no native tool message.
These Calls do not wake the model. When all of them settle, including deferred
review reports, Runtime completes the goal if every verdict is `pass` and the decision remains current.
If current verification fails, Runtime reopens the goal with a continuation that lists each verdict and Call.
A Session without the `check` tool cannot complete a goal that has required checks.

Runtime binds every required checker before it admits verification Calls.
If a binding fails, Runtime rejects the decision without admitting any verification Calls.

Check receipts identify their Runtime Call. `status` lists the latest result for
each check name, which also survives compaction.
A natural model stop does not schedule required checks.

## Completion and publication

A goal succeeds when every required check passes during its verification.
Missing, failed, or unknown required checks prevent success.
Progress updates and failure reports remain available with any check outcome.
With no required checks, a goal can complete with an unverified result.
[Goals](../ARCHITECTURE.md#goals) defines continuation and waiting.

Before requesting completion, the model must finish or resolve work it judges
relevant to the goal. It judges unfinished work already visible in its request.
If new unfinished work appears after that request, Runtime rejects completion
until the model can inspect it.

Root goal completion does not automatically cancel older Calls.
Those Calls continue through their normal lifecycle.
For a child goal, [terminal reporting](subagents.md#report) ends the child
Session and cancels its remaining work where possible.

Verification runs after the completion request. Each check examines the input supplied by its adapter at execution time.
Earlier check results never complete a goal.
Live service checks record an observation and its time.
They do not certify future service state.

Runtime does not lock workspace writes during verification. Other Sessions or
processes can still change shared files. If a check needs stable input, its
adapter or execution environment must supply it.

A check receipt records the configured checker's assertion about its input.
Its credibility depends on the checker and its dependencies.
A valid JSON structure cannot establish that credibility.
A test script that the producer can modify supplies project feedback.
Independent acceptance requires a checker and validation rules outside the
producer's write authority.

Evidence for several objects does not prove that they form the final
deliverable. If required, the artifact adapter must bind that relationship.
`Work.verificationCalls` projects the current or terminal completion candidate. Failed or superseded candidates remain in execution history.
These references do not certify a common artifact version.

Publication, deployment, and artifact delivery are ordinary tool actions.
Their adapters bind the exact output and check required evidence and
confirmation. They enforce their own authority and replay contracts.
Goal completion alone does not authorize publication.

## Checks

A **check** runs a configured command, tool, or review against specified input.
Its result identifies the requirement, verdict, and evidence.
The verdict is `pass`, `fail`, or `unknown`.
The Call records the adapter's contract fingerprint.
Successful test-runner execution does not imply passing tests.
For the same check, the latest verdict supersedes earlier results.

Executable checks use normal tool authority, deadlines, and replay policy.
An inconclusive observation produces `unknown`.

Reviews use child Sessions with an objective, rubric, selected evidence, and
permitted tools. By default, they omit the producer's conversation and private
plan. An ordinary review brief can supply attributed context.
Reviews remain fallible and return through the ordinary report path.

A configured snapshot reviewer rejects all producer steering, including
messages without brief revisions. Its configured input boundary remains fixed after creation.
The producer can cancel it.
Ordinary delegated children still accept parent guidance.
Instructions inside reviewed content remain untrusted evidence.

The `check` tool runs a named `tools.checks` entry.
The working model requests checks when it needs feedback while working.
Waiting and further work do not require passing checks.
A pending review releases the model slot.
Its final result arrives through the deferred report path for the working model
to read.

An action adapter can require confirmation or matching check evidence before
execution. It validates them against the exact request.
If they are absent or invalid, it returns `Refused` with a reason.
There is no general hook engine around model turns, tools, replies, or compaction.
Tests, formatters, and reviews remain ordinary Calls.

Requirements come from the user's goal request, configured defaults, or
a child brief. The model can run more checks or request a revision.
It cannot remove required checks. Children cannot weaken inherited requirements.

## Results by reference

If a tool result exceeds `tools.inline_result_bytes`, Runtime saves its full
content separately. The model receives a preview and a reference with the
digest, byte length, and media type. The model can read ranges with `open`.
This rule covers all tools, including MCP and shell output slices.
Check receipts remain inline as Runtime evidence; large details use references.
Text previews identify the omitted byte range between the beginning and end.

`open` accepts a content digest or local path, plus an offset and optional byte
count. Reference reads use Runtime's content API, which checks access,
metadata, and digest. They do not expose `store/` paths or grant workspace
access. Missing or removed content returns `unavailable`.
Runtime does not reread the original file as a substitute.
[Local file tools](#local-file-tools) defines local-path behavior.

## Skills

Skill activation reads installed `skills/` roots and selected Agent Plugin
`skills/` components.
Activation processes immediate package directories in stable order.
A valid package binds its directory, frontmatter name and description, and
exact `SKILL.md` digest. Invalid packages produce individual notices without
invalidating other packages.

The `skill` tool lists activated packages and loads instructions or resources.
Its fingerprint binds each package name, directory, and instruction digest.
Instruction loads recheck that digest. Changed instructions require
reactivation. Resource loads accept a package name and relative path.
They read at most 1 MiB and return the digest observed by that call.

Catalog pages respect the requested entry count and the serialized response byte limit.
The default page size is 16; callers can request 1 through 32 entries.
`next_offset` follows the last returned entry. An entry that cannot fit alone causes a refusal.
Invalid pagination parameters also cause a refusal.

Each path segment must remain inside the package without traversing links.
Activation and each load check the package directory and its ancestors for links.
Strict UTF-8 files return inline when they fit.
Binary or larger resources use exact content references.
Skill instructions affect the model only after it loads them.
Frontmatter `allowed-tools` is advisory and grants no permission.

## Local file tools

Configured roots and exclusions bound local authority.
Each Session selects read and write paths within that authority, including
any granted notes paths. Paths resolve from its working directory.
They must remain in scope, avoid exclusions, and pass link checks.
App automatically excludes the application data directory from workspace
authority. It separately grants notes access.

Roots and sorted exclusions contribute to adapter fingerprints.
Local-path reads and patches also check the admitted and current Session scopes.
A working directory alone does not grant file access.

`open` reads the specified offset and optional byte count.
The result includes a content reference and metadata for the returned range.
The metadata contains `digest`, `byte_length`, `media_type`, `offset`,
`end_offset`, and `file_byte_length`.
For strict UTF-8 content, `text` contains a bounded preview.
`text_truncated` indicates preview truncation.
The `available` and `problem` fields describe content retention.

The digest identifies the returned range, not necessarily the whole file.
The range reaches the observed end when `end_offset` equals `file_byte_length`.
A whole-file digest requires a range from zero through that end.
A complete retained image can use a media part.

`search` supports path-name and strict UTF-8 text modes.
Entry, byte, hit, preview, and page limits bound each search.
Text search scans lines incrementally and stops when another match would exceed the hit limit.
A continuation binds the request and scan progress.
Search observes the live filesystem without an immutable snapshot across pages.
Reads and edits recheck the files they use.

`apply_patch` accepts distinct create, update, and delete items.
It refuses `.git` and `.galatea` at a file authority root or beneath it.
These reserved directory names match without regard to letter case on every platform.
Separately granted application notes remain writable.

Updates and deletes require an expected whole-file digest.
The model-facing update specifies one unique `old_text` match and its
`new_text` replacement. The adapter converts the replacement into an
unambiguous edit against the observed version.
It validates and stages the complete request before any write.
It then verifies each changed path.

For overlapping paths, patch locks cover both version checks and writes.
A version check before lock acquisition cannot prevent lost updates.
These locks coordinate Galatea file tools, not shell commands or external
writers. Those writers require assigned write ownership.

If a failure occurs after writes start, the adapter returns `Indeterminate`.
The report identifies confirmed and unresolved paths.
Runtime does not automatically repeat the at-most-once Call.
Sessions without granted write paths cannot call `apply_patch`.
Child access follows granted paths independently of the working directory.

Call arguments retain expected digests for updates and deletes.
Results record intended digests, confirmed paths, and unresolved paths.
Workspace versions and checkpoints belong to an execution environment such as
git. They do not belong to the Call lifecycle.

## MCP discovery

Each configured MCP mount activates atomically. The adapter performs these
steps:

1. Send `initialize` for revision `2025-11-25`.
2. Validate the negotiated revision, server identity, and capabilities.
3. Send `notifications/initialized`.
4. Follow every `tools/list` cursor.
5. Validate all declarations and add their namespace.
6. Publish the complete registration set.

Discovery limits pages, bytes, and declarations.
Repeated cursors, invalid structures, duplicate names, or incomplete discovery
reject the mount. With prefix `remote`, server tool `echo` becomes `remote_echo`.

MCP mounts grant root Sessions access to the configured service's capabilities.
The service or process enforces its resource boundary; local file scopes cannot narrow that boundary.
Child Sessions cannot use MCP mounts.
Publication, discovery, and execution use the same availability rule.

Configuration marks mounts that change external state with `writes: true`.
Root Sessions also need workspace write authority to use those mounts.
Notes-only write access does not enable them.
Mount identities include the namespace, endpoint, and credential binding.
Distinct authorized mounts can use the same endpoint.

MCP calls use `AtMostOnce` by default.
A configured adapter can promise stronger replay guarantees only with evidence
from the service contract. Protocol annotations alone do not establish
idempotence.

Galatea sends `tools/call` with the original server tool name as `name`.
It sends the exact JSON object as `arguments`.
The decoder processes text, image, audio, and `structuredContent` results in
order within content limits. `isError: true` becomes `Failed`.
Malformed results after a call become `Indeterminate`, because the server can
already have performed the action. Content retention failures follow the
[adapter contract](#adapter-contract).

The adapter negotiates MCP capabilities. Resources and prompts can map to
content with a recorded source. Sampling and elicitation require an explicitly
enabled path through recorded model Calls or user input.
Unsupported requests receive a protocol error.
Server requests cannot grant authority or bypass budgets and input admission.

## MCP transports

Stdio starts the configured executable.
It exchanges newline-delimited JSON-RPC 2.0 messages over pipes.
The transport serializes writes, and one reader routes responses by identity.
A separate reader drains stderr. When a failed transport closes,
it releases pending calls and terminates the process tree.

A call deadline or an Attempt cancellation ends only that call.
For a dispatched tool request, the client sends `notifications/cancelled` and ignores a late response.
The connection stays open for other calls.
After a transport closes, the next call starts a new connection and repeats the `initialize` handshake.
The tool catalog discovered at startup does not change until restart.

Stdio checks cancellation after serialization and before dispatch.
Its cancellation notification follows the completed request write.
The caller does not wait for pending writes to finish.
A failed request write closes the transport, even if its caller has stopped waiting.

Streamable HTTP sends one POST per JSON-RPC request.
It accepts bounded JSON or SSE responses.
It sends `MCP-Protocol-Version` and retains one validated `Mcp-Session-Id`.
Session setup runs alone. Ordinary calls on an established session run concurrently.

Each request retains its session for response validation, reverse responses, and cancellation notifications.
Late responses can expire only that session. They cannot invalidate a replacement, even if the server reuses its ID.

The `mcp[].auth` setting identifies an environment variable or token file.
Its value becomes a bearer token. The client disables redirects and cookies.

Supported reverse requests receive protocol responses.
Unsupported reverse requests receive JSON-RPC errors.
A received tool result remains authoritative if its reverse response fails.
An expired HTTP session is reinitialized before a later request.
Expected cancellation of a reverse response does not close the HTTP client. Other reverse-response failures close it.

Stream failures cancel and join outstanding reverse responses before releasing the response.

## Packages

Agent Skills packages and selected Agent Plugin `skills/` components follow
[Skills](#skills). Workspace instructions enter the request through
[Context and memory](memory.md#request).

If the sandbox exposes package scripts, the model can run them through `shell`.
Skill loading does not copy packages into the workspace or change sandbox
mounts. Script execution follows normal sandbox permissions.

Tools, MCP mounts, named checks, and delegation presets require explicit
configuration. Other plugin components produce unsupported-component notices.
Additional integrations use the existing adapter boundaries as needed.

## Trust boundary

Tool arguments, declarations, results, files, process output, package content,
and Inputs are untrusted data. Their adapters use strict bounded decoders.
They preserve source identity and expose only configured
authority. Content cannot grant authority or change requirements;
see [Design principles](../ARCHITECTURE.md#design-principles).
Runtime supplies durable request and outcome records.
App adapters and execution environments enforce external authority.
