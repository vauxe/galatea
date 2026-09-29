# Evaluation

Evaluate the model and runtime together: does the agent complete the task,
how long does it take, and what does it cost? Use ordinary tests to verify
permissions, recovery, cancellation, and protocols. Better task scores do not
excuse failures in those tests. [Implementation status](status.md) records
the evaluation work that remains.

## Task set

Maintain a small versioned regression set drawn from actual failures, plus
harder tasks that measure capability. Each task states its objective, budget,
environment, and grading method. Grade the resulting work, not the number of
messages, commits, tool calls, or agents.

| kind | example | evidence |
|---|---|---|
| code change | fix a failing test in a repository | behavioral tests, regression checks, and review of unrelated changes |
| research | answer a question with cited sources | source support, factual correctness, and coverage of the question |
| file transformation | convert a data set to a schema | schema and semantic checks |
| multi-step operation | configure and start a service | observed service behavior and recorded external outcomes |
| long horizon | continue through compaction, interruption, and restart | the original objective remains intact and the final outcome meets it |
| collaboration | delegate changes across source and tests | integrated result, conflict cost, useful feedback, and cancellation behavior |

Local regression fixtures use fake external services for repeatability.
Separately authorized live runs test behavior that fixtures cannot represent.
Use executable graders where they establish the result. Open-ended quality
uses a rubric with human review or a model grader calibrated against human
judgment. A resolvable citation does not prove that a source supports a claim.

A task directory under `eval/` contains `task.json`, any workspace fixtures,
and its executable checks or grading rubric. Record source snapshots and
rubric versions so changes in the task are distinguishable from changes in
the agent. Live-provider runs stay outside the ordinary test suite.

Commands and result files for the runner are in [Run task evaluations](../eval/README.md).
That guide also has a manual local Responses stream simulator for inspecting
reasoning summaries, tool calls, result replay, and final text in the terminal.
The simulator retains its workspace and conversations across launches, while
keeping each launch's wire artifacts separate. This permits testing Session
recovery as well as one uninterrupted conversation.
The application produces the requests and executes the local tool; the simulator
supplies authored Responses SSE output under the `gpt-6-luna` identifier. The
fixture checks `reasoning.effort = medium` and `reasoning.summary = auto`, then
streams correlated item, part, text, and function-argument events with sequence
numbers and a consistent completed response. Its event shapes follow the
[official Responses streaming reference](https://developers.openai.com/api/reference/resources/responses/streaming-events).
The text and usage counts are synthetic. This checks the wire and UI path;
it does not measure model capability, provider latency, or real token usage.

## Runs

Compare candidate and baseline on the same tasks, model, and budget. Record:

- runtime revision, model and reasoning settings, configuration and prompt digests;
- task, fixture, grader, and strategy versions;
- outcomes and evidence, including partial results and unresolved effects;
- input, cached input, and output tokens, wall time, and known external costs;
- turns, tool calls, compactions, delegations, and human interventions as diagnostics.

Use repeated trials and report counts alongside rates. Five trials per task
is a screening default, not a statistical guarantee. Report missing costs as
unknown. Compare parallelism under equal budgets or the cost to reach the
same quality; more workers and more activity are not evidence of efficiency.

## Strategy comparisons

Compare alternatives for choices that affect results: completion policy,
context selection, tool presentation, delegation, and review. Hold unrelated
variables fixed where possible and report bundled changes as such. A changed
model may justify removing a strategy that previously helped.

An experiment can use alternate configurations or temporary switches to test
whether a prompt or strategy helps. Remove unused switches after the decision
instead of keeping a permanent setting for every variation. If a strategy does
not improve the measured results, reconsider it; that experiment alone cannot
show it will never help.

## Gate

Changes to model-facing tools, instructions, context, completion, or scheduling
run the relevant regression tasks and the capability cases that motivated the
change. Run the full regression set when the shared loop or context contract
changes. Review unexplained regressions in success, time, or cost before merge;
when sampling variation remains material, run more trials on both versions.
Changing expected behavior also changes the task and baseline with a reason.

Runtime tests also verify the following behavior with deterministic adapters,
without calling a real provider:

- Goals continue after restart, and revisions preserve work that still applies.
- Cancellation suppresses new work without falsifying execution outcomes or
  usage. A restart does not retry cancelled model Calls.
- Concurrent children cannot reserve the same remaining tokens; retries keep
  separate charges and unknown usage retains its reservation.
- Content-reference reads work without workspace access, and overlapping
  patches cannot both pass a stale version check and overwrite each other.
- Changes to relevant evidence invalidate an assessment; unrelated results do
  not force it to start over. Evidence for an older output cannot verify a new one.
- Undelivered timer notices and child reports survive compaction, retention,
  backup, and restart, and are delivered once or explicitly cancelled.
- Ordinary children report without another model assessment, and failed checks
  do not prevent truthful reports.
- Child feedback and results are delivered without duplicates, writes stay
  within their authorized scope, and uncertain actions are not blindly repeated.

Evaluation results apply to the tested tasks and model/runtime versions. They
do not rank models generally, certify safety, or replace the repository's
unit, integration, and e2e tests.
