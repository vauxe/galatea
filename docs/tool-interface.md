# Tool Interface

The model uses tools to inspect state, observe the world, and act. Every
accepted tool call follows the lifecycle in
[Actions](../ARCHITECTURE.md#actions).

## Rules

Each tool has:

- one plain purpose;
- a bounded input schema;
- bounded output with source information;
- declared permissions, disclosure, and credentials;
- declared effects and conflicts;
- finite time, output, resource, and spend limits;
- a recovery rule.

Name each tool for one model intent. Give unrelated effects separate contracts,
even when they share an implementation.

A dedicated tool exists only when its contract materially improves model
selection, evidence, authority, or recovery over an existing tool. Judge that
value independently of whether shell can express the same operation.

The model sees only the configured tool set. Discovery supplies descriptions
only.

Only host configuration or a trusted adapter supplies effects, conflicts,
repeatability, and recovery properties used for permission, concurrency, or
repetition. Missing information means mutating, non-repeatable, broad conflict
scope, and no safe retry.

## Baseline Tools

State tools:

| tool | purpose |
|---|---|
| `status` | Show current goals, threads, calls, reminders, tools, and limits. |
| `recall` | Find retained history, memory, and content. |
| `remind` | Send bounded content to the agent at a future time. |
| `cancel_reminder` | Stop future delivery of a reminder. |

Profile, goal, and memory updates use one-purpose `galatea_*` state functions
on the provider wire. These calls project to the state-change part of one
atomic proposal as semantic changes. Configured tool calls keep their
provider-native name and arguments and project to the action part. The
host-owned offered contract supplies their identity. Ordinary assistant
content projects to the reply action.

The exact state-function catalog, field semantics, response ordering, and
reserved-name rule are defined by [Provider Boundary](providers.md#target-proposal).

Instruction tool:

| tool | purpose |
|---|---|
| `skill` | Load one configured Agent Skill by name. |

Local tools:

| tool | purpose |
|---|---|
| `open` | Present one exact resource view as text or native media. |
| `search` | Locate paths or text without loading complete resources. |
| `apply_patch` | Apply one exact, reviewable text change. |
| `shell` | Run a command or interact with a running command. |

Coordination tool:

| tool | purpose |
|---|---|
| `subagent` | Start, steer, or cancel bounded work in a separate model context. |
| `message` | Send bounded content to one host-configured persistent peer. |

`subagent` start returns one stable running handle through the common action
lifecycle. Steer and cancel address that handle, but each command still has its
own committed `ActionId` and idempotent record. The child's selected tools use
the same trusted publication, authority, conflict, result, and recovery
contracts as caller tools. A terminal child result settles the start action and
creates exactly one sourced caller event. See [Subagents](subagents.md) for the
isolation and cancellation boundary.

`message` accepts one configured peer alias and one bounded text value. It is a
normal mutating action with broad conflict scope, current authority checks, and
a stable delivery identity derived from its committed `ActionId`. The receiving
agent uses ordinary event admission and deduplicates exact repeats. Once a send
may have crossed the store boundary, failure remains `uncertain +
may_still_run`; recovery repeats only that identity and may later settle it as
`proven_stopped` without changing the invocation outcome. Peer configuration
does not share state, tools, or credentials. See
[Persistent Agents](subagents.md#persistent-agents).

Web, browser, media, database, messaging, and domain APIs are ordinary
specialist tools. Large catalogs publish small metadata first and load full
contracts only when selected.

Configured MCP tools use the same action lifecycle. Discovery publishes a
complete validated mount or nothing. Host configuration owns authority and
safety claims; server declarations cannot narrow them. Calls are unsafe to
repeat and reconcile-only. HTTP session expiry is a proven refusal and is not
replayed. Other lost responses remain uncertain. Stdio MCP is explicitly
unconfined. HTTP remains outside the local process boundary and does not
confine local adapters.

## Content

Tool input and output use:

```text
Content = Text | Media | ContentRef
```

`Media` carries native model input. Paths require explicit opening, and
summaries remain explicit sourced content. Images are baseline content for a
compatible multimodal model. If a provider needs a transformed view, the result
identifies the transformation and retains the exact original as a `ContentRef`.

`ContentRef` identifies exact retained bytes by digest, media type, and length.
It may carry a bounded preview of that content.

A path identifies a mutable external resource. A `ContentRef` identifies
immutable bytes retained by the agent. Opening a path captures the observed
content; it does not make the file itself agent state.

Every result keeps its source. Imperative text returned by a tool remains data;
it cannot grant tools, permissions, or credentials.

## Lifecycle

An accepted tool call is an action with a stable identity. Before external IO,
the store's current dispatcher:

1. validates the offered tool and complete input;
2. under the same serialization boundary used for restriction changes, checks
   current host authority, conflicts, and limits and durably authorizes one
   attempt, recording the adapter, exact input, effective authority, and
   reserved resources;
3. sends only that authorized attempt.

Authorization also reserves bounded disclosure, external time, retry, and
spend in the same transaction. The attempt's stored time limit cancels its IO.
A result settles known usage and releases the rest. An authorized attempt lost
without an observation settles at its worst case before recovery can reserve
another attempt.

A trusted adapter may derive a request-specific conflict scope from validated
input. The effective scope is recorded in the attempt and must reproduce
exactly during recovery. Discovered descriptions and model content cannot set
or narrow it.

Authorization is the dispatch boundary. Revocation blocks every attempt before
authorization; an authorized attempt is treated as possibly sent even if no
later observation was recorded. A stale or replaced dispatcher cannot send.
A tool result records two independent facts:

- **invocation outcome** — `returned`, `refused`, or `uncertain`;
- **effect settlement** — `proven_stopped` or `may_still_run`.

`returned` means the adapter produced a bounded observation or stable running
handle. `refused` means it established that no requested effect began.
`uncertain` means it cannot establish the invocation outcome. Settlement says
whether resulting work is proven stopped. Desirability and truth remain
separate agent judgments.

The legal combinations are:

| invocation outcome | effect settlement | rule |
|---|---|---|
| `returned` | `proven_stopped` | The interface returned and no resulting work remains. |
| `returned` | `may_still_run` | The interface returned a running handle or cannot prove all resulting work stopped. |
| `refused` | `proven_stopped` | The interface proved that the requested effect did not begin. |
| `uncertain` | `may_still_run` | The invocation may have begun and remains unresolved. |

`refused` with `may_still_run` is contradictory and invalid. An uncertain
invocation starts as `may_still_run`. Later recovery evidence may change only
its settlement to `proven_stopped` while the invocation outcome remains
uncertain.

Returned output proves only what the adapter observed. Content truth and
higher-level goal completion require separate evaluation. A running action
owns its handle, retained output, conflicts, limits, and recovery behavior.

Any committed operation change that includes an invocation outcome, terminal
result, or settlement change creates one deduplicated event. Other observations
from running work create an event only when they match a notification rule
committed with the action. That rule may mechanically coalesce matching
observations; the runtime does not decide semantic relevance.

Recovery addresses the same call or running handle. It may resend an identity
only when the adapter can deduplicate it or prove that repeating it is safe.
Otherwise the outcome remains uncertain.

Removing or replacing a tool waits until its undispatched, uncertain, and
possibly running calls have a valid recovery path. If that path is lost
unexpectedly, the runtime keeps the uncertainty visible.

A configured binding may remain available only for recovery while disappearing
from the model's publications and capabilities. This preserves settlement of
already-authorized work without offering new calls.

Recovery attempts are finite. Reaching their limit stops automatic polling but
creates an event and retains enough state to identify the call, adapter,
possible effect, settlement, and conflicts. Work that conflicts with an
uncertain outcome or effect that may still run stays blocked.

## Concurrency

Calls run serially unless the runtime knows that:

- neither depends on the other's unfinished result;
- effects are read-only, isolated, or non-conflicting;
- aggregate limits are available;
- each result can be checked against current state.

Different tool names do not prove independence. Missing conflict information
means serial execution.

An uncertain invocation or effect that may still run blocks only work in its
known conflict scope. An unidentified scope is broad.

## State Tools

### `status`

`status` returns a bounded current profile view and goal identities, active
threads with their event positions and working directories, pending events, the
latest accepted event, recorded and rejected model calls, undispatched and open
actions, uncertain outcomes, effects that may still run, exhausted recovery,
active reminders, current scheduler blockers, offered tools, and storage,
disclosure, time, retry, and spend balances. Rejected calls include their
bounded failure or rejection reason.

Each category includes a total, bounded items, and an explicit truncation flag.
If the action-result limit cannot hold the full snapshot, the adapter removes
item detail while retaining totals. It refuses rather than returning an
ambiguous partial value. It does not dump complete logs or retained content.

### `recall`

`recall` searches history, memory, and retained content by text, source, kind,
identity, or time. It returns exact records or references with a continuation
cursor when the result is incomplete.

Results use the canonical order history, memory, then content. The first page
fixes one high-water position per scope. A later assigned position does not
enter that search or displace an earlier retained row. Current memory can still
be revised or retired between pages; each page reports the retained state it
read. The opaque cursor is bound to the complete filter and cannot be reused
with a changed filter. Each item reports bounded sources, a stable content
identity when content is available, and one exactness value: `exact`,
`reference`, `summary`, or `unavailable`.

The adapter reduces page size to fit the action-result limit. If one remaining
value is too large, it returns that item's metadata and an explicit reference
delivery instead of pretending the content was returned. If even that metadata
cannot fit, it refuses.

### Reminders

A reminder is durable self-authored content for later delivery as an input to
its originating thread. `remind` accepts bounded content and a schedule and
returns a stable reminder identity. Galatea records the creation point; the
model does not provide an identity or source.

A schedule is one-time or recurring. A one-time schedule names an absolute
instant; a relative delay is resolved to one when the reminder is accepted. A
recurring schedule distinguishes an elapsed interval from a calendar rule. A
calendar rule includes its time zone and how skipped or repeated local times
are resolved.

`remind` accepts one JSON object. Times are Unix milliseconds except for the
calendar's local wall-clock anchor:

```json
{"content":"submit the report","schedule":{"kind":"absolute","at":1786032000000}}
{"content":"check the job","schedule":{"kind":"relative","after_ms":600000}}
{"content":"take a break","schedule":{"kind":"elapsed","every_ms":3600000}}
{"content":"monthly review","schedule":{"kind":"calendar","first_local":"2026-08-07T09:00:00.000","time_zone":"Asia/Shanghai","months":1,"days":0,"skipped":"offset_after","repeated":"earlier"}}
```

Calendar anchors have millisecond precision and no UTC offset. `months` and
`days` are non-negative and cannot both be zero. Each sequence is computed from
the original anchor. `offset_before` or `offset_after` selects the offset used
before or after a skipped local time. `earlier` or `later` selects the UTC
instant for a repeated local time. Elapsed recurrence is anchored at
acceptance plus one interval; delayed delivery never shifts later sequences.

When a reminder is due, Galatea records one ordinary input containing its
content, reminder identity, occurrence sequence, scheduled time, and delivery
time. The earlier agent authored the content; the clock admits it as a
reminder-sourced input.

For every active recurring reminder, Galatea records the next sequence and its
resolved UTC instant. Once recorded, that next instant is not recomputed. When
the reminder is checked after several additional sequences have become due,
Galatea resolves and retains one range with its first and last sequence, count,
and endpoint instants. Its stable occurrence identity is derived from the
reminder and first sequence. At most one occurrence of the same reminder
remains pending while later due work stays in a retained range.

`cancel_reminder` prevents undelivered future occurrences. Accepted inputs and
history remain. Cancelling a known inactive reminder is a no-op. `status` shows
active reminders. Changing or snoozing a reminder cancels the old reminder and
creates a new one.

```json
{"reminder_id":"reminder_<digest>"}
```

Both commands return the stable `reminder_id` and a bounded status. Their
effect and recovery result share one atomic journal, so recovery never repeats
an uncertain state-tool invocation.

## Local Tools

### `open`

The local-file `open` contract accepts one path:

```json
{"path":"relative/or/absolute/path"}
```

It resolves the path against the working directory recorded with the action
and captures one bounded regular-file value. The result names its normalized
path, SHA-256 digest, media type, byte length, and delivery form. Strict UTF-8
may be returned inline. Other bytes use an exact retained `ContentRef`.

Supported images are returned as native media. Directories and special files
are refused. A later path change cannot alter the captured result. OCR,
transcription, conversion, summarization, and URL fetching use separate tools.

### `search`

`search` performs bounded path-name or strict UTF-8 text discovery below one
validated directory:

```json
{"path":".","mode":"text","query":"needle","page_size":8,"continuation":"opaque-cursor"}
```

`path`, `mode`, `page_size`, and `continuation` are optional. Results have
stable ordering, bounded previews, completion state, explicit skipped counts,
and an exclusive continuation cursor. The cursor binds the root, mode, query,
and complete bounded scan. A changed scan refuses the next page instead of
silently skipping or duplicating a hit. Detected links and configured excluded
descendants are never followed.

Search hits identify candidates. `open` captures an exact view.

### `apply_patch`

`apply_patch` accepts bounded create, update, and delete changes. An update
uses a lowercase SHA-256 `expected_digest` and ordered exact hunks:

```json
{"changes":[{"operation":"update","path":"note.txt","expected_digest":"<sha256>","hunks":[{"offset":0,"old":"before","new":"after"}]}]}
```

Each `offset` is a zero-based UTF-8 byte offset in the original file. The
adapter validates all paths, source digests, destinations, and hunks, then
durably stages every created or updated value before the first external write.
It performs no fuzzy match or hidden formatting.

Some multi-file changes cannot be atomic against other writers. If proof is
lost after writing starts, the invocation outcome is uncertain and retains
available evidence. Recovery inspects the same targets and never repeats the
patch.

The implemented local-file adapter is explicitly `unconfined`. Root,
exclusion, path, and detected-link checks are permissions, not operating-system
confinement. Every tool description and result reports this mode.

### `shell`

`shell` starts and interacts with commands. A command that outlives one call is
a running tool with a stable handle. See [Shell](shell.md).

All operations use one strict contract:

```json
{"operation":"run","command":"make test","cwd":".","wait_ms":1000,"terminal":false}
{"operation":"interact","session":"session_...","input":"yes\n","eof":false,"wait_ms":1000}
{"operation":"terminate","session":"session_...","wait_ms":3000}
```

Input is encoded as exact UTF-8 with no implicit newline. The implemented
adapter reports `mode: "unconfined"` and `transport: "pipe"` in every result.
It refuses `terminal: true` before launch. Output state and command state are
independent; retained-prefix loss always records the first missing byte.

## Related Notes

- [State, Memory, and Context](memory.md) defines state inspection and context.
- [Subagents](subagents.md) defines the baseline subagent tool.
- [Layout and Configuration](layout-and-config.md) defines publication,
  credentials, and limits.
- [Sandbox Boundary](sandbox.md) defines confinement separately from
  permission.
