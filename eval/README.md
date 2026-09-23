# Run task evaluations

The F# runner copies each task and its fixtures to a new trial directory,
runs an executor there, and grades the resulting files. It requires the
repository's .NET SDK and no additional packages.

Build the solution, then run the Linux stub baseline:

```sh
dotnet fsi eval/run.fsx -- --executor eval/executors/stub.json --output artifacts/eval/stub --trials 5
```

Use a new output directory for every run. The stub only echoes input, so the
artifact tasks fail; this verifies the runner, not model capability. The
executor's platform list prevents this example from using another platform's
real application data directory. Runner checks work across platforms:

```sh
dotnet fsi --warnaserror+ eval/tests.fsx
```

Run the native loop with a scripted local provider and independent artifact
graders:

```sh
dotnet fsi eval/run.fsx -- --executor eval/executors/scripted.json --output artifacts/eval/scripted --trials 5
```

The Linux executor is part of the F# `Galatea.Eval` project built by the
solution. It needs local HTTP access and drives tool discovery, reads,
version-checked edits, pending results, and artifact rereads
through the real application. It starts a foreground backend with
`dotnet src/Galatea.App/bin/Debug/net10.0/Galatea.App.dll serve --idle-exit`,
waits for its socket readiness handshake, then sends the objective through
`open` as JSON Lines. EOF waits for the admission receipt and disconnects the
client; it does not wait for the task or stop the backend. The driver keeps a
ready connection open until the `open` receipt arrives, then waits for the
backend's one-second idle exit before it runs the grader. Normal TUI and `open`
clients start `serve --idle-exit --detach` automatically; the driver starts its
own foreground process so it can observe task completion.

The interruption task kills the backend during a model request after a file
read commits and other Calls settle, then starts a new backend on the same
store without resending the objective. The restarted backend recovers its own
transcript and issues the request again. The grader and its artifact checks are
unchanged. Existing baseline JSON files are frozen records of earlier runner
versions; create a new output directory for this lifecycle change instead of
rewriting those baselines.
The collaboration task starts two child Sessions that write separate artifacts;
the parent reads both before writing the combined result. The fixture computes
answers from tool results; only Galatea's tools write task files. Passing these
tasks verifies the exercised runtime paths and graders, not model reasoning
quality. No real provider or credential is used.

## Live user scenarios

After authorizing real API usage, build the solution and run the Linux
scenario driver with `OPENAI_API_KEY` in its environment:

```sh
dotnet run --project eval/Galatea.Eval --no-build -- live --output /tmp/galatea-live-scenarios --model gpt-6-luna
```

For a development `.env`, run from the repository root:

```sh
uv run --no-project --env-file .env -- dotnet run --project eval/Galatea.Eval --no-build -- live --output /tmp/galatea-live-scenarios --model gpt-6-luna
```

Use a new output directory. The driver uses isolated application data and
workspaces, real model-selected file tools, and independent JSON and F# checks.
It tests an order report with changing requirements and restart, then a code
repair with a follow-up feature. Only fixtures are written by the driver;
the agent must make the task edits. F# checks run outside the agent and do not
qualify its shell tool. No Docker Sandbox is configured.

Each root Session receives a 60,000-token budget after admission; conservative
reservations can pause it before that many tokens are consumed. Requests have
a 2,048-token output cap, one Attempt, and a 60-second timeout; each user step
has a 180-second deadline. Failures are recorded, independent scenarios continue,
and any later manual feedback or budget increase must be reported separately.
Logs, artifacts, usage, and `summary.json` stay in the output directory. This
driver is outside the ordinary suite and does not enable live calls in CI.

Each scenario instance owns a foreground `serve --idle-exit` backend and an
`open` JSONL client. The client stays connected while the driver waits for
replies and settled Calls. Closing it only disconnects; the driver then waits
for the idle-exit backend to stop. The order scenario starts a fresh backend on
the same store before continuing the existing Session, so its restart check
covers a real executor process restart. Failure cleanup stops every backend
started by the driver.

## Tasks and executors

Each directory in `eval/tasks/` contains `task.json`, an optional `workspace/`,
and a grader. The task states its objective, time limit, requested token
budget, required capabilities, and grader command. The executor receives the
objective on stdin and EOF; its current directory is the copied workspace.
Graders run from the saved task definition outside that workspace. Exit 0
means the artifacts pass, 1 means a failed check, and any other code means a
grader error. Executors and graders are trusted programs, not a sandbox.

An executor JSON file identifies the model, reasoning setting, measurement
kind (`harness` or `capability`), capabilities, supported platforms, command,
and environment overrides. Command arguments use an array, never shell
interpolation. `{repo}`, `{run}`, `{task}`, `{workspace}`, and `{budget}` are
expanded in arguments and environment values. Empty platforms means all
platforms. Keep credential values out of executor files; inherit named
environment variables where a separately authorized provider run needs them.
Capability runs also require `--live`.

## Results

`run.json` records the Git revision, source and runner digests, executor
configuration digest, model, platform, and trial count. Each trial keeps its
task snapshot, edited workspace, process logs, and `result.json`.
`results.json` collects those results. Output capture is capped at 1 MiB per
stream while excess output is drained. A timeout terminates the child process
tree and records the deadline rather than inferring completion.

Outcomes distinguish `passed`, `failed`, `timeout`, `unsupported`, and `error`.
The runner exits 0 only when all trials pass, 1 for non-passing trial outcomes,
and 2 for a runner or configuration failure. It currently records unreported
token usage and cost as null and does not enforce token budgets itself;
`budgetEnforcedByRunner` is false. Do not use these runs for claims about
equal-budget efficiency without measured runtime enforcement and usage.

The independent-totals task checks the integrated artifact, not whether calls
actually overlapped. Scheduler tests establish concurrency. See
[Evaluation](../docs/evaluation.md) for task selection and comparison rules,
and [Implementation status](../docs/status.md) for measured progress.
