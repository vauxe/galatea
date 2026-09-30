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

## Manual Responses stream simulator

Build the solution, then launch the real terminal client against a local
Responses server with an isolated store and workspace:

```sh
dotnet run --project eval/Galatea.Eval --no-build -- simulator
```

The simulator reuses `galatea-simulator-<user>` in the system temporary directory.
To choose another persistent root, add `--output /tmp/galatea-sim`. It stores the
workspace in `workspace/` and conversations and interface preferences in `data/`.
After quitting and restarting with the same root, use `/sessions` to reopen a
saved conversation. In its empty composer, Up and Down recall its loaded inputs.
Use another output root when you want a fresh environment; `/clear` starts a new
conversation while retaining the others.

Each launch writes requests, responses, and logs to a new
`run-<UTC timestamp>-<random ID>` subdirectory. Startup prints both the data and
artifact directories; completion and failures report the artifact directory.
Failures retain their artifacts and write `error.log`. Existing run directories
and other files remain intact. Earlier simulator versions stored data inside
each run: pass that old run directory as `--output` to reuse it.

Only one simulator may use a root at a time. A second invocation reports that
the directory is in use; different roots can run concurrently. The operating
system releases the lock after exit, including a crash. Restart restores the
fixture backend configuration with its new local endpoint; it preserves the
store, interface preferences, and workspace files. `sample.txt` is created only
when missing. Keep its original fixture content to run the scripted scenario.
The launcher removes its temporary socket-path link after stopping the backend.
Data remains until you remove it or the system cleans temporary storage; choose
an output root outside the temporary directory for longer-lived test data.

At the prompt, send any message, for example:

```text
Inspect sample.txt and report the blue stars in Markdown.
```

Every message triggers the same two-request scenario. After it finishes, send
another message in the current conversation, or use `/clear` and send a message
in the new one, to run it again without restarting the simulator. The fixture streams a displayable
reasoning summary and an assistant preamble, emits a native `open` function call,
checks the real tool result in Galatea's next Responses request, and streams a
Markdown answer. The launcher starts the backend and TUI with `gpt-6-luna` and `medium` reasoning in
an isolated XDG data directory. Its only provider endpoint is a loopback HTTP
listener; the credential is a dummy environment value. The fixture cannot
answer other objectives or produce arbitrary tool calls.
Close the client with `/quit` when finished.

`request-001.json`, `request-002.json`, and the matching `response-*.sse` files
show the actual request bodies and scripted wire responses. Numbering continues
across scenarios in one launch; a new launch starts numbering in its own artifact
directory without overwriting earlier requests. `backend.log`
records backend diagnostics. HTTP headers and credentials are not saved. For a
headless check of the same real adapter and runtime path, run:

```sh
dotnet run --project eval/Galatea.Eval --no-build -- simulator --verify
```

This also saves `client-events.jsonl` and fails unless the client receives the
reasoning and preamble deltas, Galatea replays the opened file, and a final
Markdown reply arrives in each of three scenarios: arbitrary input, another
message in the same Session, and another Session. Repeated verification runs reuse their
saved Sessions while assigning new request IDs. The reasoning text and answer
are synthetic, authored by this fixture; they are neither an actual Luna run nor
private model reasoning. The check does not establish human visual acceptance
of terminal rendering.

After building the solution, run `dotnet fsi --warnaserror+ eval/simulator-tests.fsx`
to check retained sessions and context after restart, same-root lock exclusion,
concurrent independent roots, default output allocation, long paths, failure
logs, and existing file preservation. These tests use local
listeners and may need to run outside a sandbox that blocks local sockets.

## Terminal host acceptance probe

After building the solution, run on a Unix host:

```sh
dotnet fsi --warnaserror+ eval/tui-acceptance.fsx
```

The probe starts the real client against an isolated local protocol fixture and
replays its output through `TestTerminalDevice`. It checks a Unicode draft at
120×40, 80×24, 60×40, 160×16, and 40×12 cells, return from Settings, and Color Off.
It checks symmetric composer spacing and the blank row below the footer, plus
default-visible reasoning previews and explicit expansion beyond the preview limit.
It records input, stream, resize, and Status-opening latency with 1,000 loaded
replies and a large Markdown table, including input during concurrent deltas.
The printed artifact directory contains text and HTML frames, sample counts,
median/P95/maximum delays, process-wide allocation totals, and build fingerprints.
An optional argument selects a new or empty artifact directory.

Use the same probe for controlled stress workloads:

```sh
dotnet fsi --warnaserror+ eval/tui-acceptance.fsx /tmp/tui-stress-1000 --messages 1000 --message-chars 512 --tail-rows 400 --samples 20
```

`--messages` controls the loaded reply count. `--message-chars` pads each reply
to at least that many UTF-16 code units; the result records actual UTF-8 bytes.
`--tail-rows` controls a separately streamed Markdown table, and `--samples`
caps the number of observations per operation. The probe also measures wheel
scrolling and repeated reasoning disclosure. It preloads live reply notifications
through the local socket, rather than timing database paging or a model request.
Each case should run in its own process without concurrent benchmark workloads.
Partial measurements are written after each stage so an interrupted case retains
its completed observations. Results include cumulative allocations, managed
memory observed without forcing collection, resident/peak resident memory, and
GC collection counts; these quantities are not interchangeable.
Resident memory includes the F# interactive worker, JIT, fixture, and terminal
replay as well as the client; it is not standalone TUI memory usage.

Measurements end at observed output replay and include probe polling; they do
not measure terminal pixels, independent font widths, IME, or a desktop clipboard.
Allocation totals include the fixture and preparation. There is no automatic
performance pass threshold. [Implementation status](../docs/status.md) records
current performance limits and outstanding acceptance criteria.
Keep generated timing records, text/HTML frames, and diagnostic run logs in
`artifacts/eval/` or a temporary directory. They describe a particular run and
are not source files. Preserve reusable checks here and current implementation
limits in [Status](../docs/status.md), rather than accumulating development
review dumps and successive before/after reports.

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

## Usage summary checks

After building `eval/Galatea.Eval`, run
`dotnet fsi --warnaserror+ eval/usage-tests.fsx` to verify usage aggregation with
local SQLite fixtures; it does not call a provider. Live scenario summaries
count durable model request Attempts, response/assessment/compaction Attempts,
and check Calls/Attempts. An Attempt does not prove an HTTP request was sent.
Known input, output, and cache counts remain separate. Missing usage is counted;
`actual_tokens` is null when the total cannot be established. `tokens_charged`
is the current ledger charge, including unresolved reservations. The original
reservation has been overwritten when actual usage is known, so
`initial_reserved_tokens` and unpriced cost remain null. The script's native
SQLite asset loading has been verified on Linux only.
