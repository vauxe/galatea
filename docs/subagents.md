# Delegation

An agent can delegate part of its work to a child Session. The child uses the
same model loop and recovery rules as its parent. A task brief tells it what
to do and which of the parent's resources it may use. A review is a child
task with evaluation criteria and selected evidence; see [Checks](tool-interface.md#checks).

## Starting a child

The `delegate` tool has three operations: `start`, `steer`, and `cancel`.
`start` accepts a **delegation brief**:

| field | meaning |
|---|---|
| `objective` | what to find out or produce |
| `inputs` | context and references to paths, content, or history selected for the assignment |
| `tools` | optional subset; defaults to the preset or parent tools, filtered by granted access |
| `workdir` | optional working directory in the selected environment; defaults to the parent's |
| `read_scope` | optional readable paths within inherited authority; defaults to the parent's |
| `write_scope` | optional writable paths within inherited authority; defaults to the preset or parent's |
| `preset` | optional configured defaults, including model and execution environment |
| `requirements` | optional checks for the returned work; verdicts accompany the report |
| `goal` | `true` enables continued pursuit of the objective under [Goals](../ARCHITECTURE.md#goals); defaults to `false` |
| `deadline` | optional earlier deadline within the parent's deadline |

The `start` Call identity is the child's handle. It determines the child Session
identity and first Input. Retrying that Call finds the existing child. `start`
returns the handle immediately. The final report arrives later as that Call's
deferred completion, so waiting for the child does not occupy an execution slot.

## Scope

The child inherits the root principal. Parent messages retain the parent's
Session identity; a child report never becomes a human instruction. The brief
can narrow tools, data access, deadlines, and execution authority, never widen
them. A child can delegate again only within those limits.

Working directory, read visibility, and write permission are separate. Local
file tools enforce allowed paths and exclusions. An execution adapter must
enforce the granted boundary or refuse the binding: setting a shell's working
directory does not restrict its filesystem access. Read-only children receive
no writing tools or MCP mounts marked `writes`, except the explicitly granted
plan-file access under [Notes](memory.md#notes).

A preset can select a shared workspace or an isolated file copy within the
parent's authorized resources. The copy captures readable files at delegation
and maps their scopes to the new directory. The same start Call reuses its
completed copy after interruption; another Call gets a separate copy. It does
not grant access to new source resources or automatically merge edits.

An independent directory is not a security boundary. Tool and process adapters
must still enforce the child's scope; a whole-workspace shell is unavailable
when it cannot enforce the narrower copy. See [Delegation configuration](layout-and-config.md#delegation)
for paths, bounds, and cleanup.

For shared work, the parent assigns write ownership and avoids overlapping
edits. This is coordination, not a directory lease. For isolated work, the
child returns a patch or artifact references and the parent integrates them.
Integration is a separate action and may need new validation. Returned content
references are readable by the parent; a child-local path alone is not a
transfer mechanism. Notes follow the inherited scope and any narrowing in the
brief. An ordinary delegated reviewer can use a read-only or isolated preset.
A [configured snapshot review](layout-and-config.md#named-checks) reads saved content
without live filesystem access and rejects workspace isolation settings. Both
use the same child Session lifecycle.

## Running

Parent and child share the scheduler. Their model usage counts toward the root
Session's budget.

- `steer` admits a sourced message on the child. An optional revised brief
  updates the assignment and any active goal, preserving inherited requirements
  and authority. Runtime records a revision and presents the updated brief on
  the next request; retrying the same steer cannot overwrite a later revision.
  Compatible work continues; irrelevant results do not invalidate
  an outstanding goal decision.
- Child replies deliver progress, questions, findings, or blockers to the
  parent as message Inputs. They do not finish the assignment or replace its
  final report.
  Delivery deduplicates by reply Call identity and uses normal Input bounds.
  The model reports useful changes rather than streaming every observation.
- Waiting occupies no execution slot. A child pursuing a goal may wait for a
  parent answer and report what it needs. The next `steer` wakes it. An ordinary
  child may return a question or partial result for the parent to act on.
- Parent pause applies to descendants; resume removes that inherited pause
  but preserves independent child pauses and exhausted limits. Parent cancel
  cancels descendant goals and follows the
  [cancellation boundary](../ARCHITECTURE.md#session-state). Late replies and
  results remain recorded but cannot restart cancelled work.

## Report

An ordinary child finishes when the model gives a final response and has no new
tool requests, unread guidance, or relevant work still pending. A response that
requests tools or reaches its output limit does not end the assignment.
Returning needs no goal decision. Configured checks use ordinary Calls.
Their verdicts accompany the result, including missing or failed
evidence. A child pursuing a goal returns when that goal ends.

The report is the deferred completion of the parent's `delegate` Call. It
identifies the start Call and child Session. Large reports are saved as exact
content references that the parent can read with `open`; exceeding the inline
limit does not prevent terminal delivery.

`returned` means the child supplied a result, not that its objective was proven.
The report includes any goal outcome, check verdicts, and artifact references.
If its final text was already delivered as a reply, it references that reply
instead of repeating the text.
`failed` reports an execution failure, an exhausted deadline, or a failed
continued goal; `cancelled` reports cancellation. Missing evidence never blocks
reporting a failure or partial result. The parent decides how to use the work;
only satisfied requirements support a verified-success claim.

For an ordinary child, a blocked model Call with a definitive failure or refusal
ends the assignment and reports the failure reason. Retryable outcomes, unknown
results, and refusals that need context repair remain available for recovery;
reaching an Attempt limit does not turn them into a known failure.

Runtime records the terminal outcome, ends the assignment, and admits the
report on the parent atomically. Unstarted Calls are refused; active unrelated
work is cancelled where possible and reconciles otherwise. No later turn
commits on the ended child. Reports name any unresolved effects. Follow-up
work can reference the child's retained history and artifacts in a new brief.

## Recovery

Startup reconstructs children and pending reports from recorded Calls, terminal
turns, and any goal outcomes. Stable identities prevent duplicate children,
progress messages, and terminal reports for the same operation. Pending children
run under `max_subagents`. Retention protects the assignment and goal sources
until the child ends, and protects any undelivered report until delivery or
explicit cancellation under [Result window](tool-interface.md#result-window).

## When to delegate

Delegate when a separate investigation, implementation, or review is worth the
coordination it requires. Give the child enough context, a clear expected
result, and instructions on how its work will be integrated. Use parallel tool
calls when the work only needs independent tools. The model chooses roles,
team size, and task division; [Evaluation](evaluation.md) tests those choices.
