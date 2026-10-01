# Galatea.Runtime

Runtime turns received inputs into recorded work, schedules execution, and
recovers interrupted work. It depends on [Core](../Galatea.Core/README.md).
[App](../Galatea.App/README.md) supplies model, tool, and reply adapters through
`ExecutionSettings`.

## Main flow

`Execution` coordinates asynchronous work. `Store` owns the database connection,
store lock, and transactions. The `*Store.fs` files extend that same `Store`
with operations for particular tasks; they do not own separate databases.

Follow an ordinary tool interaction through these methods:

```text
AdmitMessage → Execution.Run → ClaimTurn → model adapter → CommitTurn
                     ↑                                      ↓
             result becomes Input ← CompleteCall ← tool adapter ← ClaimCall
```

Runtime records an Attempt before invoking an adapter and commits its result
afterward. External execution happens outside the database transaction.
Recovery therefore distinguishes a confirmed result from an unknown effect.

`Execution.Run` owns recovery, scheduling, and shutdown as one lifecycle.
Cancellation stops dispatch; Run then waits for preparation and Attempt workers
and commits available results before returning. A scheduler failure also runs
this cleanup and remains a failure. The host cancels and awaits Run before
disposing the store or adapters; it does not call recovery or drain separately.
Work and context queries are read-only and may run concurrently.

The internal `Step`, `RunUntilIdle`, `Recover`, and `Drain` methods support
controlled tests. Overlapping or reentrant drivers fail immediately. Recovery
rejects an Execution that still holds preparation tasks, Attempt results, or
unfinished underlying operations, without cancelling or draining that work.

`StoreRecords` and `GoalRecords` take an existing transaction. Higher-level
Store operations can combine their changes in one commit, such as updating a
goal and replacing its queued continuation. Context helpers operate on the
records read by these operations.

## Files

| file | responsibility |
|---|---|
| [Store.fs](Store.fs) | Open and own the store; manage transactions, locks, limits, and disposal. |
| [Schema.fs](Schema.fs) | Define, create, and validate SQLite tables and indexes. |
| [Serialization.fs](Serialization.fs) | Encode and decode stored F# values as JSON bytes. |
| [StoreRecords.fs](StoreRecords.fs) | Shared SQL and transaction operations for records, history positions, request validation, Attempts, budgets, and cancellation. |
| [Execution.fs](Execution.fs) | Adapter interfaces and settings; request composition, scheduling, asynchronous execution, cancellation, and notifications. |
| [SessionStore.fs](SessionStore.fs) | Admit and deduplicate messages, create Sessions, and apply Session controls. |
| [CallStore.fs](CallStore.fs) | Claim Attempts, commit model output, admit tools and replies, and record results and usage. |
| [RecoveryStore.fs](RecoveryStore.fs) | Record abandoned Attempts, reconcile uncertain effects, reopen repeatable work, and resolve blocked Calls. |
| [Authority.fs](Authority.fs) | Intersect inherited tool and path scopes; validate child bindings. |
| [HistoryStore.fs](HistoryStore.fs) | Rebuild conversations; query Calls, Attempts, tool selection, budgets, and resource state. |
| [Context.fs](Context.fs) | Estimate request size, fit pending inputs, check tool/result pairing, and supply compaction instructions. |
| [CompactionStore.fs](CompactionStore.fs) | Select history to summarize; claim and complete compaction, including shrink checks and fallback. |
| [PresentationStore.fs](PresentationStore.fs) | Record model-visible goal, brief, notes, and unfinished-work inputs when needed. |
| [ContentStore.fs](ContentStore.fs) | Save and verify content files, enforce access and byte limits, and replace large inline content with references. |
| [ContentPreview.fs](ContentPreview.fs) | Make bounded text previews without splitting UTF-8 characters. |
| [RecallStore.fs](RecallStore.fs) | Search retained history and content with bounded pages and byte ranges. |
| [GoalRecords.fs](GoalRecords.fs) | Transaction helpers to read, set, cancel, and save goals and manage their notices and continuations. |
| [GoalPolicy.fs](GoalPolicy.fs) | Pure continuation instructions and no-progress rules, applied by the existing goal transactions. |
| [GoalTool.fs](GoalTool.fs) | Native goal-decision declaration and strict argument decoding. |
| [GoalStore.fs](GoalStore.fs) | Validate and commit native goal decisions; wake waiting goals, bound reminders, and enforce deadlines. |
| [CheckResults.fs](CheckResults.fs) | Encode and decode check receipts and parse reviewer verdicts. |
| [CheckStore.fs](CheckStore.fs) | Query check evidence for an adapter fingerprint and content version. |
| [CheckWork.fs](CheckWork.fs) | Admit and deduplicate required check Calls for ordinary child reports. |
| [DelegationStore.fs](DelegationStore.fs) | Start and steer child Sessions, revise briefs, and deliver progress and final reports. |
| [DeferredStore.fs](DeferredStore.fs) | Schedule, cancel, and deliver timers; query deferred results. |
| [RetentionStore.fs](RetentionStore.fs) | Remove eligible history payloads and unreferenced content while preserving active work and recovery data. |
| [Backup.fs](Backup.fs) | Create and verify backups of the store, content, and notes; restore with root Sessions paused. |

Start with `Execution.Run`, then follow its scheduling and Store operations.
[Galatea.Runtime.fsproj](Galatea.Runtime.fsproj) lists compilation order, not
runtime execution order.

Lifecycle rules belong to the [architecture](../../ARCHITECTURE.md) and
[tool contract](../../docs/tool-interface.md). Detailed context and child-task
rules live in [memory](../../docs/memory.md) and
[delegation](../../docs/subagents.md).
