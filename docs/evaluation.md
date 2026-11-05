# Evaluation

Evaluate the model and runtime together. Measure task completion, elapsed time,
and cost. Require passing ordinary tests for permissions, recovery, cancellation, and protocols alongside task evaluations.
[Implementation status](status.md) records the evaluation work that remains.

The repository's ordinary checks run the versioned unit, integration, and e2e
tests. See the [build and test workflow](../AGENTS.md#build-test-and-run).
[Client testing and acceptance](client-acceptance.md) defines the required
interaction cases. It distinguishes automated measurements from checks in a
real terminal.

Tools under `eval/` are optional local tools. These include task runners,
usage-summary checks, terminal probes, simulators, and live scenario drivers.
The repository does not track them or include them in the solution or CI.
If these tools are available, read the local `eval/README.md` for commands and result files.

## Task set

Maintain a small regression set from actual failures. Add harder tasks to
measure capability. For each task, specify its objective, budget, environment,
and grading method. Grade the resulting work.
Use counts of messages, commits, tool calls, and agents only for diagnosis.

| kind | example | evidence |
|---|---|---|
| code change | fix a failing test in a repository | behavioral tests, regression checks, and review of unrelated changes |
| research | answer a question with cited sources | source support, factual correctness, and coverage of the question |
| file transformation | convert a data set to a schema | schema and semantic checks |
| multi-step operation | configure and start a service | observed service behavior and recorded external outcomes |
| long horizon | continue through compaction, interruption, and restart | preservation of the original objective and a final outcome that meets it |
| collaboration | delegate changes across source and tests | integrated result, conflict cost, useful feedback, and cancellation behavior |

Use fake external services in local regression fixtures to make runs
repeatable. Use separately authorized live runs for behavior that fixtures
cannot represent. When executable graders can establish the result, use them.
For open-ended quality, use a rubric with human review. Alternatively, use a
model grader calibrated against human judgment.
For cited claims, verify that the source supports the claim.

Local task directories can contain `task.json`, workspace fixtures, and executable checks or a grading rubric.
Record source snapshots and rubric versions to distinguish task changes from agent changes.

Local scripted fixtures and simulators use authored responses. They verify
only the runtime, wire, and UI paths that they exercise. They do not measure
model capability, provider latency, or real token usage. Obtain separate
authorization for live-provider runs. Keep those runs outside the ordinary
test suite.

## Runs

Compare the candidate and baseline on the same tasks, model, and budget.
For each run:

- Record the runtime revision, model, and reasoning settings.
- Record hashes of the configuration and prompt.
- Record the task, fixture, grader, and strategy versions.
- Record outcomes and evidence, including partial results and unresolved
  external effects.
- Record input, cached input, and output tokens.
- Record elapsed time and known external costs.
- Record turns, tool calls, compactions, delegations, and human interventions
  for diagnosis.

Use repeated trials. Report counts with rates. Five trials per task is a
screening default, not a statistical guarantee. Report missing costs as
unknown.

Compare parallel strategies by task quality under equal budgets, or by cost to reach the same quality.

## Strategy comparisons

Compare alternatives for completion policy, context selection, tool
presentation, delegation, and review. Where possible, keep unrelated variables
fixed. If an experiment changes multiple variables, report them together.
A model change can make a previously useful strategy unnecessary.

Experiments can use alternative configurations or temporary switches to test a prompt or strategy.
After the decision, retain only settings needed by the selected strategy.

If a strategy does not improve the measured results, reconsider its use for the tested conditions.

## Gate

For changes to model-facing tools, instructions, context, completion, or
scheduling, run the relevant repository tests. Use task evaluations to assess
the effect on task results. Include the capability cases that motivated the
change. When the shared loop or context contract changes, compare the full
task set. These evaluations require separate arrangements. They are not
dependencies of the repository build or CI.

Before merge, investigate unexplained regressions in success, time, or cost.
If sampling variation can change the conclusion, run more trials on both
versions. When expected behavior changes, update the task and baseline.
Record the reason for that change.

Repository tests must check the following contracts without a real provider:

- Acknowledged input survives reopening. Identical redelivery returns its receipt; conflicting reuse is rejected.
- Multiple clients submit to the same Session. Runtime preserves committed order and starts no duplicate execution loop.
- Subscribed clients receive committed updates without losing local drafts. Reconnect repairs gaps without duplicate messages or replayed actions.
- Snapshot capture and subscription registration leave no update gap; queue overflow forces a fresh subscription without blocking execution.
- Messages before cancellation remain pending without restarting work; new messages afterward follow the fresh-run rule.
- Explicit pause and restart suspension require Session resume; that control never reactivates a terminal Goal.
- Goal reactivation advances its revision and preserves earlier decisions without bypassing resource blocks.
- Eligible Sessions share available slots in round-robin order. Long operations retain occupied slots; controls remain responsive.
- Cancellation from one client affects the selected shared Session. Conflicting Goal edits preserve the losing client's draft.
- Closing an attached client leaves shared execution running. Standalone exit and Quit agent stop their Runtime and owned children.
- A competing Runtime host cannot open the same writable store. Additional clients can connect to the explicit shared host.

- Restart suspends interrupted Sessions and preserves their Goals. Explicit resume does not replay unfinished external actions.
- Cancellation rejects stale dispatch and Goal decisions while retaining observed outcomes and usage.
- Concurrent children share their parent's resource ceiling. Unknown usage remains accounted for.
- Retained content is readable without substituting current workspace files.
- File tools report observed conflicts. External-writer tests document the limits of local locking.
- Changing a source file preserves retained observations. A later read records the new content separately.
- A rejected edit does not retry with an updated digest automatically.
- Goal decisions reject stale revisions and unread guidance. Completion does not claim independent semantic verification.
- Ordinary continuation appends new entries without replacing earlier conversation content.
- Queued guidance joins the next request without breaking native tool-result pairing.
- Invalid tool arguments and denied authority prevent external dispatch and produce an attributed refusal.
- Shared UI and model controls enforce the same owning rules while preserving their distinct allowed capabilities.
- A partial failure or unknown tool outcome does not become task success or an automatic retry.
- Short operations need no handle; long-operation inspection and cancellation enforce handle scope and lifetime.
- Independent tool calls overlap within capacity. Calls that finish out of order retain their matching results.
- A slow or failed call does not block independent calls when capacity is available.
- Cancellation prevents waiting calls from starting. Running calls retain their observed outcomes and resource accounting.
- Users can submit messages during model generation and tool execution. Accepted messages enter the next request once.
- Model continuation waits for all initial tool results to be saved. Message submission alone does not cancel execution.
- Compaction preserves protocol pairing, current objectives, unconsumed guidance, and live operation references.
- Messages arriving during compaction remain after its cutoff and enter the next eligible request once.
- Failed summary validation or persistence preserves the previous context selection. Cancellation rejects a late summary.
- Oversized summary inputs or task requests suspend explicitly without silently deleting history from the request.
- Default and configured compaction thresholds reserve output space; unconsumed observations stay outside the summarized prefix.
- Summary text and its header must fit content limits without truncation.
- Actual summary size determines original-message retention; optional originals cannot refill the request above the trigger threshold.
- Required context can exceed that soft threshold; replacement still reduces the request and reserves output within the hard window.
- Absence of an eligible prefix permits unchanged dispatch only within the hard context limit.
- Tool truncation identifies unavailable output. Retained source references read saved bytes rather than changed workspace files.
- Child insertion is transactional and deduplicated. A pending report survives restart without requiring another tool execution.
- Long-operation handles report tool-specific status. Unknown outcomes remain unknown until a new attributed observation arrives.
- Storage failure prevents new dispatch. Queue and content limits produce explicit refusals or suspension.

Evaluate compaction on tasks that require an early constraint, a precise error, or an unresolved external outcome.
Include large repetitive tool results and instructions arriving during summarization.
Measure continued task success, source rereads, token cost, and delay; summary length alone does not establish quality.
Query diagnostics with the compaction Call ID.
Collect estimated sizes, retained user counts, reported usage, and elapsed milliseconds.
Record installation failures and cancellations separately from successful compactions.
Keep those records with the task outcome before history retention removes request payloads.
These semantic checks use task evaluations, not structural validation of summary text.

Compare a simpler harness against the existing implementation before replacing its execution path.
Measure task outcome, elapsed time, token cost, human intervention, and recovery behavior.
Include tasks that need no Goal, continued Goals, shared-file conflicts, and interrupted external actions.
For model upgrades, repeat the comparison with optional strategies removed.
Retain a strategy only when its benefit justifies its maintenance and execution cost.

Evaluation results apply to the tested tasks and model/runtime versions.
They do not rank models generally or certify safety. They do not replace the
repository's unit, integration, and e2e tests.
