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

Profile, goal, and memory updates use the state-change part of the model
proposal. The transition validates and commits them. Tool requests use the
action part of the proposal.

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

Optional tools:

| tool | purpose |
|---|---|
| `tools` | Find configured specialist tool descriptions on demand. |

Web, browser, media, database, messaging, and domain APIs are ordinary
specialist tools. Large catalogs publish small metadata first and load full
contracts only when selected.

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
latest accepted event, undispatched calls, uncertain outcomes, effects that may
still run, exhausted recovery, active reminders, offered tools, and limits near
exhaustion.

It does not dump complete logs or retained content.

### `recall`

`recall` searches history, memory, and retained content by text, source, kind,
identity, or time. It returns exact records or references with a continuation
cursor when the result is incomplete.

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

When a reminder is due, Galatea records one ordinary input containing its
content, reminder identity, occurrence sequence, scheduled time, and delivery
time. The earlier agent authored the content; the clock admits it as a
reminder-sourced input.

Before a recurring occurrence can become due, Galatea records its sequence and
resolved UTC instant. Its stable identity is derived from the reminder and that
sequence. Once recorded, an occurrence keeps its resolved instant. The accepted
schedule and sequence determine the next occurrence. At most one occurrence of
the same reminder remains pending. If more occurrences become due, Galatea
retains their sequence range and count while keeping that single pending input.

`cancel_reminder` prevents undelivered future occurrences. Accepted inputs and
history remain. Cancelling a known inactive reminder is a no-op. `status` shows
active reminders. Changing or snoozing a reminder cancels the old reminder and
creates a new one.

## Local Tools

### `open`

`open` accepts a permitted regular path or exact content reference and returns
one bounded view. It captures the selected content before returning it so a
later path change does not alter that result.

Supported images are returned as native media. Directories and special files
are refused. OCR, transcription, conversion, summarization, and URL fetching
use separate tools.

### `search`

`search` performs bounded path or text discovery under a configured root.
Results have stable ordering within one query, previews, completion state, and
a continuation cursor.

Search hits identify candidates. `open` captures an exact view.

### `apply_patch`

`apply_patch` applies an exact patch to permitted regular UTF-8 files. It
validates all paths, expected source content, destinations, and hunks before
the first write. It performs no fuzzy match or hidden formatting.

Some multi-file changes cannot be atomic against other writers. If proof is
lost after writing starts, the invocation outcome is uncertain and retains
available evidence.

### `shell`

`shell` starts and interacts with commands. A command that outlives one call is
a running tool with a stable handle. See [Shell](shell.md).

## Related Notes

- [State, Memory, and Context](memory.md) defines state inspection and context.
- [Subagents](subagents.md) defines the baseline subagent tool.
- [Layout and Configuration](layout-and-config.md) defines publication,
  credentials, and limits.
- [Sandbox Boundary](sandbox.md) defines confinement separately from
  permission.
