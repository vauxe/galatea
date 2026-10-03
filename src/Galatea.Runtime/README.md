# Galatea.Runtime

Runtime converts received inputs into recorded work. It schedules execution and
recovers interrupted work. It depends on [Core](../Galatea.Core/README.md).
[App](../Galatea.App/README.md) supplies model, tool, and reply adapters through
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
The result window uses the parent model Attempt's stored completion time.
Execution does not retain a separate deadline for that window.
Recovery therefore distinguishes confirmed results from unknown effects.

`Execution.Run` owns recovery, scheduling, and shutdown as one lifecycle.
If its stop token is cancelled, Run stops dispatch.
It waits for preparation and Attempt workers, then commits available results.
A scheduler failure also triggers this cleanup.
Cleanup does not remove the scheduler failure.

Before disposal of the store or adapters, the host cancels and awaits Run.
The host does not call recovery or drain separately.
Work and context queries are read-only and can run concurrently.

After a timeout, an Attempt worker can return while its underlying operation
remains active. Shutdown does not join that underlying operation.
It still waits for preparation and Attempt workers.
Synchronous file callbacks can delay those workers because cancellation cannot
forcibly stop the callbacks.

The internal `Step`, `RunUntilIdle`, `Recover`, and `Drain` methods support
controlled tests. Overlapping or reentrant drivers fail immediately.
If an Execution holds preparation tasks, Attempt results, or unfinished
underlying operations, recovery rejects it. Rejection does not cancel or drain
that work. Run must pass recovery before it schedules or drains work.

Each scheduler round performs global child reporting and completed-task cleanup
before Session dispatch. It performs this maintenance once per round.
The store selects candidate Sessions from pending work. Execution also includes its unfinished in-memory work.
Idle Sessions without pending work skip per-Session dispatch checks. Candidate selection does not replace dispatch validation.

A standalone step also performs this maintenance.
Dispatch uses queries scoped to the Session and typed failures for stale
requests or insufficient budgets. Diagnostic text does not determine scheduling.

`StoreRecords` and `GoalRecords` receive an existing transaction.
Higher-level Store operations can combine related changes in one commit.
For example, a goal revision and its replacement continuation commit together.
Context helpers use the records that these operations read.

## Files

| file | responsibility |
|---|---|
| [Store.fs](Store.fs) | Opens and owns the store. Manages transactions, locks, limits, and disposal. |
| [Schema.fs](Schema.fs) | Defines, creates, and validates SQLite tables, indexes, and the fixed record-format constraint. |
| [Serialization.fs](Serialization.fs) | Encodes and decodes stored F# values as JSON bytes. |
| [StoreRecords.fs](StoreRecords.fs) | Provides shared SQL and transactions for records, history positions, request validation, Attempts, budgets, and cancellation. |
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
| [GoalRecords.fs](GoalRecords.fs) | Reads, sets, cancels, and saves goals within transactions. Manages goal notices and continuations, with one shared continuation instruction. |
| [GoalTool.fs](GoalTool.fs) | Declares the native goal-decision tool and strictly decodes its arguments. |
| [GoalStore.fs](GoalStore.fs) | Validates and commits native goal decisions. Wakes waiting goals, schedules bounded continuations, and enforces deadlines. |
| [CheckResults.fs](CheckResults.fs) | Encodes and decodes check receipts. Parses reviewer verdicts. |
| [CheckWork.fs](CheckWork.fs) | Admits and deduplicates required check Calls for ordinary child reports. |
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
