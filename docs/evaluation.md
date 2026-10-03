# Evaluation

Evaluate the model and runtime together. Measure task completion, elapsed time,
and cost. Use ordinary tests to verify permissions, recovery, cancellation, and
protocols. Better task scores do not excuse failures in those tests.
[Implementation status](status.md) records the evaluation work that remains.

The repository's ordinary checks run the versioned unit, integration, and e2e
tests. See the [build and test workflow](../AGENTS.md#build-test-and-run).
[Client testing and acceptance](client-acceptance.md) defines the required
interaction cases. It distinguishes automated measurements from checks in a
real terminal.

Tools under `eval/` are optional local tools. These include task runners,
usage-summary checks, terminal probes, simulators, and live scenario drivers.
The repository does not track them or include them in the solution or CI.
A fresh checkout does not contain them. If these tools are available, read the
local `eval/README.md` for commands and result files.

## Task set

Maintain a small regression set from actual failures. Add harder tasks to
measure capability. For each task, specify its objective, budget, environment,
and grading method. Grade the resulting work. Do not use counts of messages,
commits, tool calls, or agents as quality scores.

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
model grader calibrated against human judgment. A resolvable citation does not
prove that its source supports a claim.

Local task directories can contain `task.json`, workspace fixtures, and
executable checks or a grading rubric. Record source snapshots and rubric
versions. These records distinguish task changes from agent changes.

Local scripted fixtures and simulators use authored responses. They verify
only the runtime, wire, and UI paths that they exercise. They do not measure
model capability, provider latency, or real token usage. Obtain separate
authorization for live-provider runs. Keep those runs outside the ordinary
test suite.

## Runs

Compare the candidate and baseline on the same tasks, model, and budget.
Record the following information for each run:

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

Compare parallel strategies under equal budgets. Alternatively, compare their
costs to reach the same quality. More workers and more activity do not prove
efficiency.

## Strategy comparisons

Compare alternatives for completion policy, context selection, tool
presentation, delegation, and review. Where possible, keep unrelated variables
fixed. If an experiment changes multiple variables, report them together.
A model change can make a previously useful strategy unnecessary.

An experiment can use alternative configurations or temporary switches to test
a prompt or strategy. After the decision, remove unused switches. Do not keep
a permanent setting for every experimental variation.

If a strategy does not improve the measured results, reconsider it. That
experiment alone cannot show that the strategy will never help.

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

Repository tests also check the following behavior without a real provider:

- Goals continue after restart. Goal revisions retain work that still applies.
- Cancellation suppresses new work and retains execution outcomes and usage.
  Restart does not retry cancelled model Calls.
- Concurrent children cannot reserve the same remaining tokens. Retries have
  separate charges. Unknown usage retains its reservation.
- Content-reference reads work without workspace access. Concurrent patches
  cannot both pass a stale version check and overwrite each other.
- Changes to cited evidence invalidate a goal decision. Unrelated settled
  results do not invalidate it. Evidence for an older output cannot verify a
  new output.
- Pending timer notices survive compaction, retention, backup, and restart in
  the tested cases. Delivery occurs once, unless cancellation removes the
  obligation.
- Child reports survive restart without duplicate delivery. Ordinary children
  report without a goal decision. Failed checks do not prevent truthful
  reports.
- Child feedback and results do not produce duplicate deliveries. Writes stay
  within their authorized scope. Recovery does not repeat uncertain actions
  without an adapter contract that permits repetition.

Evaluation results apply to the tested tasks and model/runtime versions.
They do not rank models generally or certify safety. They do not replace the
repository's unit, integration, and e2e tests.
