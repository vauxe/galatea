# Delegation

Delegation creates another Session running the same model loop.
The parent supplies a task description, selected context, and selected tools.
Agents communicate through sourced messages; each retains its own context and execution state.
[Architecture](../ARCHITECTURE.md#sessions) defines Session behavior.
[Implementation status](status.md#runtime-and-storage) records the implementation gaps.

## Starting a child

Use one `delegate` interface for child creation, communication, inspection, waiting, and cancellation.
These operations express different effects without requiring separate tool frameworks:

| operation | effect |
|---|---|
| `start` | Create a child Session and submit its initial task. Return the child Session ID. |
| `send` | Queue a message for the parent or a direct child. Do not start an idle recipient. |
| `followup` | Submit another task to a direct child. Permit new execution when that child is idle and current controls allow it. |
| `status` | Read child controls, Goal revision, final-notification identity, and bounded active invocation IDs. |
| `wait` | Wait for child messages or state changes, user input, cancellation, or a bounded timeout. |
| `cancel` | Cancel a direct child's current execution and its owned descendants under Session cancellation rules. |

`send` and `followup` require `target` and `message`; `status` and `cancel` require `target`.
`wait` accepts an optional child `target` and a timeout within host limits; omission observes all direct children.
Existing unread child messages make `wait` return immediately.
Reject unknown targets, unauthorized relationships, invalid timeouts, and oversized messages before acceptance.

Use the child Session ID as the target for later operations.
The host supplies the parent Session ID to the child.
Creation records the parent relation and initial message together.
The initiating invocation identity deduplicates creation within the store; repeated accepted requests return the existing child.
Messages retain their own identities and actual senders.

Children execute in their parent's foreground host.
The same Runtime owns each child under [Session ownership](../ARCHITECTURE.md#session-ownership).
Clients inspect and control children through that Runtime under the existing authority rules.
Explicit Session close rejects later tasks; ordinary task completion leaves the child available.

| field | purpose |
|---|---|
| objective | State the result or information requested from the child. |
| inputs | Supply selected context and shared retained content references. |
| model or preset | Select configured model settings within the parent's authority. |
| workdir | Select an accessible directory; this grants no additional permissions. |
| tools | Select a subset of the parent's current tools. |
| goal | Optionally authorize continued iteration for the assigned objective. |

An ordinary child needs no Goal or separate Work record.
The initial request describes its task; follow-up requests enter the same conversation.
Conversation inheritance is explicit; selected context is sufficient for an independent task.
Selected context controls relevance and request cost, not access to the user's other history.
Children can read shared retained evidence without receiving content grants from their parent.
Tests and reviews use ordinary child Sessions with appropriate instructions, evidence, and access.

## Scope

A child cannot gain authority, credentials, or resource allowance through its own text.
The host checks inherited and current tool selections at dispatch.
An assignment stores its originating Call, parent, objective, and selected context.
The child Session owns its execution settings; the assignment needs no second binding snapshot.
User binding changes can select any tools currently available to the parent.
Existing Calls retain their admitted settings and cannot gain tools through later changes.
Every delegation operation requires a running, uncancelled tool Call.
Its captured binding and current effective binding must grant both the original tool and `delegate`.
Parent guidance retains its parent identity; child reports remain attributed evidence.
A message cannot impersonate user input or grant permissions.
The baseline permits parent-child communication; sibling routing and a separate agent directory are unnecessary.

Directories can be shared with parents, siblings, users, and unrelated processes.
Delegation does not create a worktree, filesystem lock, or private snapshot.
The model can assign editing responsibilities and inspect conflicts.
Those arrangements do not constrain external writers.

A snapshot review reads retained bytes supplied in its context and identifies that snapshot in its report.
It does not certify a workspace that subsequently changes.
Tool and service access follows [Authority](tool-interface.md#authority).

## Running

The host applies provider and tool capacity across Sessions.
Children share their configured parent budget ceiling.
Child capacity counts executions that still owe a final notification; completed idle Sessions do not consume it.
Waiting uses a bounded Session subscription and holds neither provider nor tool execution capacity.
`wait` observes notifications without polling; its timeout does not cancel the child.
Waiting reports availability or the reason it ended; messages enter context through the normal input path without duplicate insertion.

Messages are saved before receipt confirmation.
Receipt means acceptance, not model consumption, agreement, or completion.
During execution, eligible messages join the next model request after current tool results are available.
Receiving a message does not change a model request already sent.
Ordinary messages to idle Sessions remain pending until authorized execution starts.

`followup` permits a fresh execution in an idle child, or joins the next request when it is already running.
Independent pause, restart suspension, resource limits, and parent cancellation still apply.
After cancellation and final notification, an authorized follow-up can start fresh work under the ordinary new-input rule.
Without a Goal change, a follow-up leaves the existing Goal definition and terminal status unchanged.

An optional `goal_change` carries `set`, `clear`, or `reactivate` and the reviewed `expected_revision`.
`set` supplies the complete objective; `reactivate` retains the objective.
An absent Goal uses revision zero until first assignment; clearing retains a revision marker for conflict checks.
The parent must have authority to assign that direct child.

Apply the Goal change and admit the follow-up message in one transaction using the existing Goal control rules.
A revision conflict rejects both changes and reports the current revision.
`set` and `reactivate` authorize continuation; `clear` permits only ordinary execution.
These changes cannot clear independent pause, restart suspension, or resource limits.
Closed Sessions reject messages and follow-ups; start a new child when needed.

Parent cancellation requests cancellation of owned descendants and prevents old work from continuing.
Late results retain their source but cannot restart cancelled work.
Physical termination remains tool-specific.
A parent Goal completing does not silently cancel unrelated child operations.
The parent must handle outstanding children explicitly.

## Report

A child uses `send` for a progress update, question, or other message to its parent.
Ordinary commentary stays in the child's history unless explicitly sent.
The host automatically sends the child's final result or terminal status to the parent.
Clients can inspect retained child history; `status` reads current state without starting the model.

An ordinary execution finishes at a natural model stop with no unread guidance or unfinished in-loop tool requests.
An active or waiting child Goal follows the same continuation rules as a root Goal.
Before accepting a final result, recheck the originating execution and unread guidance.
Guidance accepted first prevents an outdated response from ending that execution.
A follow-up accepted after completion starts a new execution in the same open Session.

Completion records a final report for that execution and makes the child idle when no Goal requires continuation.
It does not close the child Session or authorize another model request by itself.
Each execution has its own final-report identity; a reused child can produce several reports over time.
Cancellation, suspension, and failure report their actual statuses.

Owned local processes need cleanup or an explicit tool-supported handoff before normal completion.
If cleanup cannot be confirmed, suspend with the handle and observed reason instead of claiming successful cleanup.
Cleanup I/O occurs outside storage transactions; eligible messages and controls remain acceptable while cleanup waits.
Before further dispatch, recheck pending guidance and resource ownership.
Retained handles remain relevant after restart or tool configuration changes.

Final reports identify the child, execution boundary, source invocation, source response, outcome, and message identity.
The execution boundary is the saved position of the task's admission; it is not a separate task record.
Final reports include at most 32 unresolved tool handles and an `unresolved_more` flag.
Other handles remain in child history; sampling does not settle or discard them.
The parent model remains responsible for integration and task-level judgment.

A report can satisfy an active `wait` and join the parent's next model request.
Eligible child questions, progress messages, and final reports can continue an existing waiting Goal under [Goal policy](../ARCHITECTURE.md#goals).
This resumes authorized waiting work; it does not authorize an otherwise idle Session.
The wait check includes unread messages already committed before the waiting decision.
Ordinary messages and reports do not start a new execution in an otherwise idle parent.
They never clear cancellation, explicit pause, restart suspension, or resource limits.

For local delivery, one transaction inserts the recipient message and records its identity.
There is no intermediate outbox or separate message dispatcher.
A stable message identity prevents duplicate insertion.
Preserve source order for each sender and recipient pair.
Concurrent senders follow recipient commit order; no global order across Sessions is required.
The [whole-response limits](providers.md) bound output before local insertion.

Explicit sends rejected for capacity return an error instead of claiming acceptance.
Before admitting child execution, reserve capacity for one bounded final notification in the parent inbox.
Save the reservation with its originating execution so restart preserves pending delivery capacity.
Ordinary sends cannot consume that reservation.
If capacity is unavailable, reject creation or follow-up before starting new child execution.

The notification references retained child output instead of copying an unbounded final response.
Publish report text as shared saved content before committing its notification.

Admission during an existing execution reuses its reservation.

An automatic report uses that reservation, even when ordinary message capacity is full.
Completion and local report insertion share one transaction before another child execution can start.
Delivery converts the reservation to a queued notification; consumption or explicit retirement releases its capacity.
Closed or cancelled parents retire the reservation under the same delivery rules.
This preserves bounded storage without another task lifecycle or message broker.

Parent closure or cancellation can retire pending delivery without erasing retained child output.
After restart, unfinished local insertion can resume under current controls.
The guarantee covers database insertion and deduplication, not eventual model consumption or correct interpretation.

## Recovery

History preserves child identity, parent relations, accepted messages, and per-execution reports.
Interrupted execution becomes suspended with unknown operations identified.
Explicit resume starts fresh observation under current authority; uncertain tool actions are not replayed automatically.
Stored ordinary messages do not authorize automatic execution after restart.

Completed output and pending local delivery remain inspectable under retention rules.
Users can recover useful results even when the parent never resumes.
[Context and memory](memory.md#retention) defines retention dependencies.

## When to delegate

Use delegation when independent work justifies coordination and integration cost.
The model chooses decomposition, team size, and review strategy.
The harness supplies bounded creation, communication, inspection, waiting, and cancellation.
Reuse Session controls and message admission; do not add a parallel task lifecycle for each assignment.
