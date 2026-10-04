# Delegation

An agent can delegate work to a child Session.
The child uses its parent's model loop and recovery rules.
A task brief defines the objective and permitted parent resources.
A review is a child task with evaluation criteria and selected evidence.
[Checks](tool-interface.md#checks) defines reviews.

## Starting a child

The `delegate` tool supports `start`, `steer`, and `cancel`.
The `start` operation accepts a **delegation brief**:

| field | meaning |
|---|---|
| `objective` | The information or result that the child must produce. |
| `inputs` | Selected context and references to paths, content, or history. |
| `tools` | An optional tool subset. The default uses preset or parent tools within granted access. |
| `workdir` | An optional working directory. The default uses the preset or parent directory. |
| `read_scope` | Optional readable paths within inherited authority. The default uses the preset or parent scope. |
| `write_scope` | Optional writable paths within inherited authority. The default uses the preset or parent scope. |
| `preset` | Configured defaults for the model, reasoning effort, tools, directory, scopes, and workspace-copy isolation. |
| `requirements` | Optional checks for returned work. Their verdicts accompany the report. |
| `goal` | `true` enables continued work under [Goals](../ARCHITECTURE.md#goals). The default is `false`. |
| `deadline` | An optional deadline no later than the parent's deadline. |

The `start` Call identity is the child's handle. It determines the child
Session identity and first Input. A retry of that Call finds the existing
child. The operation returns the handle before the child finishes.
The final report arrives as that Call's deferred completion.
Waiting for the report does not occupy an execution slot.

## Scope

The child inherits the root principal. Parent messages retain the parent's
Session identity. A child report never becomes a human instruction.
The brief can narrow tools, data access, deadlines, and execution authority.
It cannot widen them. Further delegation remains within those limits.

Working directory, read visibility, and write permission are separate.
Local file tools enforce allowed paths and exclusions.
An execution adapter must enforce the granted boundary or refuse the binding.
A shell working directory does not restrict filesystem access.
Read-only children receive no writing tools.
MCP mounts remain [root-only service capabilities](tool-interface.md#mcp-discovery).
Explicit [plan-file access](memory.md#notes) remains a separate exception.

A preset can select a shared workspace or isolated file copy within authorized
parent resources. The copy captures readable files when delegation starts.
It maps their scopes to the new directory.
After interruption, the same start Call reuses its completed copy.
Another Call gets a separate copy. The copy grants no new source access and
never merges edits automatically.

An independent directory is not a security boundary.
Tool and process adapters must still enforce the child's scope.
If a whole-workspace shell cannot enforce the narrower copy, that shell remains
unavailable. [Delegation configuration](layout-and-config.md#delegation)
defines copy paths, bounds, and cleanup.

For shared work, the parent assigns write ownership to prevent overlapping
edits. This coordination does not create a directory lease.
For isolated work, the child returns patches or artifact references for parent
integration. Integration is a separate action that can require new validation.
The parent can read returned content references.
A path inside the child's copy does not itself transfer content.

Notes follow inherited scope and any narrowing in the brief.
An ordinary reviewer can use a read-only or isolated preset.
A [configured snapshot review](layout-and-config.md#named-checks) reads saved
content without live filesystem access. It rejects workspace isolation settings.
After creation, its producer cannot add steering messages or revise the brief.
The producer can still cancel it.

Both review types use the same child Session lifecycle.

## Running

Parent and child share the scheduler. Model usage from both counts toward the
root Session's budget.

For ordinary children, `steer` admits a message with the parent's recorded source.
An optional revised brief updates the assignment and any active goal.
The revision preserves inherited requirements and authority.
Runtime presents the revised brief on the next request.
A retry of an earlier steer cannot overwrite a later revision.
Compatible work continues after the revision.

Child replies deliver progress, questions, findings, or blockers as parent
message Inputs. They do not finish the assignment or replace its final report.
Reply Call identities prevent duplicate delivery.
Normal Input limits bound these messages.
The model reports useful changes instead of every observation.

Waiting occupies no execution slot. A child with a goal can explain what it
needs and wait for a parent answer. The next `steer` wakes an ordinary delegated
child. A child without a goal can return a question or partial result for the
parent to handle.

A parent pause applies to descendants. Resume removes inherited pauses but
preserves independent child pauses and exhausted limits.
Parent cancellation cancels descendant goals under the
[cancellation boundary](../ARCHITECTURE.md#session-state).
Runtime retains late replies and results without restarting cancelled work.

## Report

An ordinary child needs a final model response before it can report.
It must have no unread useful Input or owed deferred completion.
A response with tool requests or an output-limit stop does not end the
assignment. The child does not need a goal decision.

If the child's binding grants `check`, Runtime automatically admits the brief's required
checks as ordinary Calls. Session or budget pauses delay admission of new checks.
The report waits for check Calls and their deferred results.
A blocked required check can contribute an unknown verdict.
Before normal reporting, all other Calls must settle.
The child cannot ignore unfinished work merely by calling it irrelevant.

If `check` authority becomes unavailable, the report uses available verdicts
and marks missing evidence as unknown. Cancellation, deadline exhaustion, or
execution failure can produce a report before checks finish.

A child with a goal returns when that goal ends.
Its working model requests required checks through `check` before it decides
to complete the goal. [Goals](../ARCHITECTURE.md#goals) defines automatic
continuation after a model stop. This continuation does not replace the
model's check requests.

The report completes the parent's deferred `delegate` Call.
It identifies the start Call and child Session.
Large reports use exact content references that the parent can read with `open`.
The inline limit does not prevent terminal report delivery.

The `returned` status means that the child supplied a result.
It does not prove that the objective succeeded.
The report includes any goal outcome, check verdicts, and artifact references.
If the child already delivered its final text as a reply, the report references
that reply instead of repeating it.

The `failed` status identifies execution failure, deadline exhaustion, or a
failed goal. The `cancelled` status identifies cancellation.
Missing evidence never prevents a failure or partial report.
The parent decides how to use the work.
Only satisfied requirements support a verified-success claim.

For ordinary children, a blocked model Call with a definitive failure or refusal
ends the assignment. The report includes its failure reason.
Retryable outcomes, unknown results, and context-repair refusals remain available
for recovery. An Attempt limit does not convert them into known failures.

In one transaction, Runtime records the terminal outcome, ends the assignment, and admits the parent report.
Runtime refuses unstarted Calls.
It cancels active unrelated work where possible and reconciles it otherwise.
Runtime permits no later turn to commit on the ended child.
Reports identify unresolved effects.

Durable shell workers independently observe that end and request [command termination](shell.md#session-lifetime).
The report does not wait for worker cleanup or prove that sandbox commands stopped.

A new brief can reference the child's retained history and artifacts for
follow-up work.

## Recovery

Startup reconstructs children and pending reports from recorded Calls,
terminal turns, and goal outcomes. Stable identities prevent duplicate children,
progress messages, and terminal reports for the same operation.
Pending children run under `max_subagents`.

Retention protects assignment and goal sources until the child ends.
It protects undelivered reports until delivery or explicit cancellation.
[Result window](tool-interface.md#result-window) defines deferred-result retention.

## When to delegate

Delegate when a separate investigation, implementation, or review justifies
its coordination cost. Supply enough context and a clear expected result.
Explain how to integrate the work.
For independent tool operations, use parallel tool calls.
The model chooses roles, team size, and task division.
[Evaluation](evaluation.md) tests those choices.
