# Galatea.Runtime

Runtime drives Session model steps and tool invocations. It records observations and
suspends interrupted work. Its [Core modules](Core/README.md) define semantic types and pure rules.
[App](../Galatea.App/README.md) supplies model and tool adapters through
`ExecutionSettings`.

## Main flow

`Execution` coordinates asynchronous work. `Store` owns the database connection,
store lock, and transactions. The `*Store.fs` files extend the same `Store`
with operations for specific tasks. They do not own separate databases.

Follow an ordinary tool interaction through these methods:

```text
AdmitMessage → BeginModelStep → model adapter → CommitTurn
CommitTurn → tool queue → StartTool → tool adapter → CompleteTool
CompleteTool → saved result → next model step
```

A model step enters its Session's running slot directly. Only tool invocations enter the capacity queue.
Before adapter execution, Runtime records the start. It commits the observed result after the adapter returns.
External execution occurs outside the database transaction.
[ToolApprovalStore.fs](ToolApprovalStore.fs) owns shared review, linked answers, task-grant validation, and atomic permission consumption.
[ToolAuthorization.fs](ToolAuthorization.fs) represents backend-defined scopes; [HostExecutionRequest.fs](HostExecutionRequest.fs) retains shell-specific action validation.
App's authorization coordinator waits for these operations before dispatching effects.

Before normal child closure, `Execution` awaits App cleanup outside storage transactions.
It checks current guidance before committing the report.
Unconfirmed cleanup pauses the child and records the reason.
Host shutdown preserves unfinished cleanup instead of approving closure.

The retained `CallObservation` record holds observations and usage, with at most one record per invocation.
Its optional completion holds the completion time and outcome together.
It has no retry sequence or dispatch lifecycle.
`startedAt` records the Runtime operation start. Cancellation while a tool is queued leaves it empty.
The [implementation status](../../docs/status.md#runtime-and-storage) records Runtime and storage limits.

Runtime saves each tool result when it arrives.
The next model request waits for all initial tool results from the previous response.
The admission transaction enforces this boundary too.
New guidance remains saved until that request can start.

Session controls commit structured history and owning state together, outside the model inbox.
Cancel preserves pending guidance behind the stopped state.
New authorized guidance or explicit resume can start a fresh run without replaying old tools.
Runtime does not create waiting-window acknowledgements.

At shutdown, Runtime pauses unfinished roots and invalidates running invocations before collecting results.
Queued tools receive refusals. Goals, unread guidance, and pending reports remain available for explicit resume.
Task waits share a five-second interval, including asynchronous cancellation callbacks and request preparation.
After timeout, Runtime records unknown results and reports incomplete cleanup.
Storage failures preserve their original cause; they do not become tool results.

Late stream and usage callbacks cannot access closed execution.
A stopped Execution cannot restart.
Task wait limits cannot force a blocked filesystem call or external operation to stop.
App owns process-tree cleanup and transport shutdown.

The internal `Step`, `RunUntilIdle`, `Recover`, and `Drain` methods support controlled tests.
Overlapping or reentrant drivers fail immediately.
Recovery rejects an Execution with preparation tasks, invocation results, or unfinished underlying operations.
Rejection does not cancel or drain that work.
`Run` must pass recovery before scheduling or draining.

Each scheduler round or standalone step performs global child reporting and completed-task cleanup once before Session dispatch.
Candidate selection includes pending database work and unfinished in-memory work.

The shared operation pool visits Sessions in round-robin order, starting at most one operation per visit.
It makes further rounds to fill available capacity and preserves the provider concurrency ceiling.
Store admission counts the union of running model Calls and unfinished provider tasks, including reviewer calls.
Both invocation paths retain their provider occupancy until the actual task ends, even after logical timeout or cancellation.
Blocked operations consume no slot; running operations retain their existing release rules.

Idle Sessions without pending work skip per-Session dispatch checks.
Scheduler visits and work queries share the same candidate filter.
Dispatch snapshots and work queries read committed execution facts in one transaction, without deriving display labels.
Work queries check in-memory work before and after the storage read.

Tool selection and transactional start use the same readiness rules.
These distinguish ready, running, blocked, and settled tool invocations.

Request preparation owns instruction reads, preparation keys, and cached estimates.
It reads pending inputs, active history, and Goal availability in one transaction.
Dispatch still validates the composed request inside its admission transaction.
Owned operations share worker launch, cancellation, wakeup, and resource-release handling.
Their physical tasks remain tracked after logical completion when necessary.

Runtime coalesces Session notifications at each scheduler boundary.
Unchanged visits skip snapshot construction using a process-local Store change version.
Call and text events remain immediate; App publishes Session snapshots from the coalesced notifications.

Model start checks the Session slot, operation capacity, provider capacity, and budget.
Tool start checks current authority, operation capacity, and its resource key.
Dispatch reports contract refusals through typed failures.
Diagnostic text does not determine scheduling.
SQLite failures and malformed stored JSON raise `StoreFailure` with their original cause.
The scheduler stops dispatch and attempts bounded cleanup before propagating a storage failure.

Expected contract refusals remain result values.
Outside transactions, message admission prepares content and binding changes validate external paths.
Their commits compare the original binding before accepting prepared state.
Store owns capture tokens, content protection, and aggregate content capacity.
Refusals retain their original diagnostic text across these boundaries.
Goal decision authority checks use pure Core rules on facts read within the same transaction.

`SessionStatus` reads the Session, goal, budget, and active Call summary in one transaction.
App converts this detached value into client snapshots.

`StoreRecords` and `GoalRecords` receive an existing transaction.
Higher-level Store operations can combine related changes in one commit.
Context helpers use the same records.

## Files

| file | responsibility |
|---|---|
| [Store.fs](Store.fs) | Opens and owns the store. Manages transactions, locks, limits, and disposal. |
| [ContentState.fs](ContentState.fs) | Owns pending capture bounds and tokens, the verified read cache, and the incremental content-file enumerator under Store's existing locks. |
| [Schema.fs](Schema.fs) | Defines, creates, and validates SQLite tables and indexes. |
| [Serialization.fs](Serialization.fs) | Encodes and decodes stored F# values as JSON bytes. |
| [StoreMetadata.fs](StoreMetadata.fs) | Defines the typed record metadata and `StorePath`, the SQL JSON paths that `nameof` ties to those records. |
| [StoreRecords.fs](StoreRecords.fs) | Provides shared SQL for records, history positions, request validation, invocation observations, budgets, and cancellation. |
| [Execution.fs](Execution.fs) | Defines adapter interfaces and settings. Coordinates request composition, scheduling, asynchronous execution, cancellation, and notifications. Models and tools share deadline handling. |
| [SchedulingStore.fs](SchedulingStore.fs) | Reads dispatch snapshots and pending execution facts in single transactions. Keeps scheduling independent of display state. |
| [SessionStore.fs](SessionStore.fs) | Admits and deduplicates messages. Creates Sessions and applies their controls. |
| [CallStore.fs](CallStore.fs) | Starts model steps and queued tools through separate operations. Commits model output, tool results, replies, and usage. |
| [RecoveryStore.fs](RecoveryStore.fs) | Saves interrupted outcomes and suspends unfinished Sessions. Requires explicit resume without external replay. |
| [ChildBinding.fs](ChildBinding.fs) | Intersects inherited tool selections. Validates child bindings. |
| [ConversationPath.fs](ConversationPath.fs) | Tracks user-turn boundaries and switches Session path pointers for rewind and fork. |
| [SessionContext.fs](SessionContext.fs) | Builds, installs, and validates working context and native replay spans. Selects safe prefixes and replaces covered references during compaction. |
| [HistoryStore.fs](HistoryStore.fs) | Reads the current conversation. Queries Calls, invocation observations, budgets, and resource state. |
| [Context.fs](Context.fs) | Estimates request size and fits pending inputs. Checks tool/result pairing and supplies compaction instructions. |
| [CompactionStore.fs](CompactionStore.fs) | Selects history to summarize. Starts and completes compaction, including shrink checks, fit checks, and failure suspension. |
| [PresentationStore.fs](PresentationStore.fs) | Records Goal, brief, and unfinished-operation inputs for the model when needed. |
| [ContentStore.fs](ContentStore.fs) | Saves and verifies content files. Enforces integrity and byte limits. Replaces large inline content with references. |
| [ContentPreview.fs](ContentPreview.fs) | Creates bounded text previews without splitting UTF-8 characters. |
| [ChildMessages.fs](ChildMessages.fs) | Inserts sourced messages directly, checks inbox capacity, and reserves final-notification slots. |
| [GoalRecords.fs](GoalRecords.fs) | Saves optional Goals, child waiting notices, and continuation instructions. |
| [GoalTool.fs](GoalTool.fs) | Declares the native goal-decision tool and strictly decodes its arguments. |
| [UserQuestions.fs](UserQuestions.fs) | Owns the question declaration and argument decoder shared by tool admission and retained question reads. |
| [GoalStore.fs](GoalStore.fs) | Validates native Goal decisions, revisions, and observation references. Schedules authorized continuation. |
| [DelegationStore.fs](DelegationStore.fs) | Creates and reuses child Sessions, applies Goal changes, waits for messages, and saves final notifications. |
| [RetentionStore.fs](RetentionStore.fs) | Removes eligible history payloads and unreferenced content. Preserves active work and recovery data. |
| [Backup.fs](Backup.fs) | Creates and verifies backups of the store, content, and notes. Restores with root Sessions paused. |

Start with `Execution.Run`.
Then follow its scheduling and Store operations.
[Galatea.Runtime.fsproj](Galatea.Runtime.fsproj) lists compilation order, not
runtime execution order.

The [architecture](../../ARCHITECTURE.md) and
[tool contract](../../docs/tool-interface.md) define lifecycle rules.
[Memory](../../docs/memory.md) defines context rules.
[Delegation](../../docs/subagents.md) defines child-task rules.
