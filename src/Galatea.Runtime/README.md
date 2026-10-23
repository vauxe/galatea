# Galatea.Runtime

Runtime converts received inputs into recorded work. It schedules execution and
recovers interrupted work. It depends on [Core](../Galatea.Core/README.md).
[App](../Galatea.App/README.md) supplies model and tool adapters through
`ExecutionSettings`.

## Main flow

`Execution` coordinates asynchronous work. `Store` owns the database connection,
store lock, and transactions. The `*Store.fs` files extend the same `Store`
with operations for specific tasks. They do not own separate databases.

Follow an ordinary tool interaction through these methods:

```text
AdmitMessage → Execution.Run → ClaimTurn → model adapter → CommitTurn
                     ↑                                      ↓
             result becomes Input ← CompleteCall ← tool adapter ← ClaimCall
```

Before it invokes an adapter, Runtime records an Attempt.
It commits the result after the adapter returns.
External execution occurs outside the database transaction.

The [Call lifecycle](../../ARCHITECTURE.md#calls) defines scheduler ownership, preparation, completion, and shutdown.
The [result window](../../docs/tool-interface.md#result-window) uses the model Attempt's stored completion time, without a separate Execution deadline.
Synchronous file callbacks can delay shutdown because cancellation cannot forcibly stop them.
Cleanup preserves scheduler failures.

The internal `Step`, `RunUntilIdle`, `Recover`, and `Drain` methods support controlled tests.
Overlapping or reentrant drivers fail immediately.
Recovery rejects an Execution with preparation tasks, Attempt results, or unfinished underlying operations.
Rejection does not cancel or drain that work.
`Run` must pass recovery before scheduling or draining.

Each scheduler round or standalone step performs global child reporting and completed-task cleanup once before Session dispatch.
Candidate selection includes pending database work and unfinished in-memory work.
Idle Sessions without pending work skip per-Session dispatch checks.
Read-only work queries use the same candidate filter and read committed state under one store lock.
They check in-memory work before and after that read.
Call selection, work queries, and transactional claims share the stored Call readiness rules.
These distinguish ready, running, scheduled, blocked, and settled work.
Claims also check executor capacity and budget within their transaction.
Dispatch still validates candidates through Session queries and typed failures.
Diagnostic text does not determine scheduling.
SQLite failures and malformed stored JSON raise `StoreFailure` with their original cause.
The scheduler stops dispatch and drains workers before propagating a storage failure.
Expected contract refusals remain result values.

`SessionStatus` reads the Session, goal, budget, and active Call summary in one transaction.
App converts this detached value into client snapshots.

`StoreRecords` and `WorkRecords` receive an existing transaction.
Higher-level Store operations can combine related changes in one commit.
Context helpers use the same records.

## Files

| file | responsibility |
|---|---|
| [Store.fs](Store.fs) | Opens and owns the store. Manages transactions, locks, limits, and disposal. |
| [Schema.fs](Schema.fs) | Defines, creates, and validates SQLite tables and indexes. |
| [Serialization.fs](Serialization.fs) | Encodes and decodes stored F# values as JSON bytes. |
| [StoreRecords.fs](StoreRecords.fs) | Provides shared SQL for records, context sharing, request codecs, history positions, request validation, Attempts, budgets, and cancellation. |
| [Execution.fs](Execution.fs) | Defines adapter interfaces and settings. Coordinates request composition, scheduling, asynchronous execution, cancellation, and notifications. Models and tools share deadline handling. |
| [SessionStore.fs](SessionStore.fs) | Admits and deduplicates messages. Creates Sessions and applies their controls. |
| [CallStore.fs](CallStore.fs) | Claims Attempts and commits model output. Admits tools and replies. Records results and usage. |
| [RecoveryStore.fs](RecoveryStore.fs) | Records abandoned Attempts and reconciles uncertain effects. Reopens repeatable work and resolves blocked Calls. |
| [Authority.fs](Authority.fs) | Intersects inherited tool and path scopes. Validates child bindings. |
| [HistoryStore.fs](HistoryStore.fs) | Rebuilds conversations. Queries Calls, Attempts, tool selection, budgets, and resource state. |
| [Context.fs](Context.fs) | Estimates request size and fits pending inputs. Checks tool/result pairing and supplies compaction instructions. |
| [CompactionStore.fs](CompactionStore.fs) | Selects history to summarize. Claims and completes compaction, including shrink checks and fallback. |
| [PresentationStore.fs](PresentationStore.fs) | Records goal, brief, notes, and unfinished-work inputs for the model when needed. |
| [ContentStore.fs](ContentStore.fs) | Saves and verifies content files. Enforces access and byte limits. Replaces large inline content with references. |
| [ContentPreview.fs](ContentPreview.fs) | Creates bounded text previews without splitting UTF-8 characters. |
| [RecallStore.fs](RecallStore.fs) | Searches retained record text and content metadata. Returns bounded pages and record byte ranges. |
| [WorkRecords.fs](WorkRecords.fs) | Creates and saves authorized work. Invalidates completion candidates when guidance or model dispatch resumes work. Manages child waiting notices and continuations, with one shared continuation instruction. |
| [GoalTool.fs](GoalTool.fs) | Declares the native goal-decision tool and strictly decodes its arguments. |
| [WorkStore.fs](WorkStore.fs) | Validates native goal decisions and settles completion candidates for both work policies. Schedules authorized continuations and enforces work lifetimes. |
| [CheckResults.fs](CheckResults.fs) | Renders check receipts. Parses reviewer verdicts. |
| [CheckWork.fs](CheckWork.fs) | Binds required checks and admits their Calls for goal verification and ordinary child reports. |
| [DelegationStore.fs](DelegationStore.fs) | Starts and steers child Sessions. Revises briefs and delivers progress and final reports. |
| [DeferredStore.fs](DeferredStore.fs) | Schedules, cancels, and delivers timers. Queries deferred results. |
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
