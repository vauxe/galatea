# Run task evaluations

The F# runner copies each task and its fixtures to a new trial directory,
runs an executor there, and grades the resulting files. It requires the
repository's .NET SDK and no additional packages.

Build the application, then run the Linux stub baseline:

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

This Linux executor needs Python 3 and local HTTP access. It drives tool
discovery, reads, version-checked edits, pending results, and artifact rereads
through the real application. The fixture computes answers from tool results;
only Galatea's tools write task files. Passing these tasks verifies the harness,
not model reasoning quality. No real provider or credential is used.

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
