# Testing

This document defines test categories, runner behavior, fixtures, and client acceptance requirements. See [AGENTS.md](../AGENTS.md#build-test-and-run) for build targets and required checks, and [Implementation status](status.md#verification) for current qualification boundaries. Automated suites verify correctness and contracts, not model task quality.

## Test kinds and execution

| kind | scope |
|---|---|
| `unit` | Fast CI-suitable tests; App unit tests may use temp files, env vars, and local process state |
| `integration` | Real filesystem, subprocesses, Unix sockets, or loopback HTTP servers |
| `e2e` | Fully wired host driven by a scripted or fake model adapter |
| `live` | Separately authorized real-provider checks (excluded from standard suites) |

Test projects live under `tests/` and are discovered from `galatea.slnx`. Terminal tests reference Client, Protocol, and Common directly. App tests exercise the executable and its libraries together. Every test must carry exactly one kind in its ancestor list labels (dedicated or slash/dot-separated, such as `workspace/integration`). The runner rejects missing kinds, conflicting kinds, empty suites, and focused tests before execution.

- **Concurrency**: Kinds run sequentially (`unit`, `integration`, `e2e`). Within a kind, up to `max(1, min(4, ProcessorCount / 2))` test projects run concurrently (with 4 Expecto workers per project; `--parallel-workers N` overrides, `--sequenced` serializes for debugging, and `DOTNET_PROCESSOR_COUNT=1` serializes projects). Keep independent tests parallel; use `testSequenced` for process-wide state (such as environment variables) and `testSequencedGroup` for named shared resources, restoring state in `finally`.
- **Async bodies**: Use native `task` or `async` test bodies for task-returning code so thread-pool workers stay available (the runner does not isolate synchronous cases on dedicated threads, and CI checks terminal lifecycle under one shared worker). Only `tests/Galatea.App.Tests/Program.fs` and `tests/Galatea.Terminal.Tests/Program.fs` bridge async subprocess probes to their integer exit codes.
- **Timeouts and logs**: Discovery times out at 30 seconds; each suite times out at 10 minutes. Each invocation writes XML reports and logs in a fresh directory under `artifacts/test-results/`. Each log streams its first 1,048,576 UTF-16 code units and retains up to 8,192 final code units of additional output. The console prints the last 32 KiB of a failed process log and its path. A requested kind must exist, and each selected suite must execute at least one case. The runner finishes the remaining suites in the target and lists every failed suite. On timeout or disposal, the runner kills the live process tree and preserves logs.
- **Property tests**: Use bounded FsCheck properties via Expecto for core invariants, preserving shrinking and replay diagnostics. Keep concrete interruption and recovery scenarios as example tests.
- **Wire tests**: Encode ordinary client requests through the production codec. Use raw frames to exercise wire syntax and decoder failures, deriving the version from the codec except when the test deliberately sends an unsupported version.
- **Fixtures and prerequisites**: Use `tests/GitFixture.fs` to isolate Git environment and config without mutating the parent process. Shared virtual terminals and Unix PTY helpers live in `tests/TerminalSupport`. Linux shell integration tests require `bubblewrap` with PID and network namespace support. App and terminal integration tests use `curl`, live Unix listeners, loopback binding, and in-repo F# subprocess probes to exercise shell isolation and PTYs.

### Frozen compatibility fixtures

Agent integration and e2e tests read a compressed SQLite v10 store (`tests/Galatea.Agent.Tests/Golden/v10.sqlite.gz`) and compare newly written JSON and Group receipts with its rows, verify that frozen v1, v2, v3, v4, v5, v6, v7, v8, and v9 stores are rejected without modification, and cover dynamic `task_stop` schema availability and frozen prefix preservation.

The host process tests exercise a read, approval, patch and shell assertion with two clients. A post-tool hook provides a deterministic crash point after file publication and before settlement. Tests also change the file during approval, repeat the answer, stop a live worker during post-tool feedback, refuse premature resumption and verify offline reconciliation against the inspected digest.

The retained result process test reads a multi-page Unicode answer after source deletion, compaction and rewind. It kills both backup and restore during staging, retries each operation, checks the new store scope and verifies that only an explicit provider selection permits a new model call. A separate socket client stops reading until the host drops its connection while another client obtains a committed answer.

Build tests enforce the [seven-project dependency graph](../ARCHITECTURE.md#responsibilities-and-dependencies), including the separation of Protocol from Common and the absence of a direct App dependency on Agent. They check that Core is NativeAOT-compatible, declares no explicit packages, and shares its sources only through project references. The Protocol assembly must declare zero native imports. App tests also inspect compiled assembly references.

App unit tests pin IPC request digests, prepared image pixels, ICC conversion, and the complete little-endian Companion cell frame; App integration and e2e tests cover real `bwrap` credential masking, `.git/config` protection, Session-scoped private temporary persistence and cleanup, `apply_patch` (including shell-free `--tools read,apply_patch`, symlink/protected-Git rejection, and concurrent writers), live `task_stop` termination, and MCP `read_only` trust boundaries. Keep the original fixtures and expected values when changing codecs or renderers. Add separate vectors for new formats.

### Reproduce CI checks locally

From the repository root, run the CI lint, unit, integration, and end-to-end checks with locked restore. The `audit` target forces that shared restore to fetch current advisories for direct and transitive packages, including those of the Build project referenced by the Build tests.

```sh
CI=true dotnet run --project tools/Build -- --target check
```

Run the terminal lifecycle tests with one thread-pool worker to expose async ordering races. Both filtered terminal targets require a nonempty JUnit report with at least one executed case. Pass multiple targets in one invocation to share restore and build, as macOS CI does with `--target unit terminal-device`.

```sh
dotnet run --project tools/Build -- --target terminal-lifecycle
```

Set `DOTNET_PROCESSOR_COUNT=1` or `DOTNET_PROCESSOR_COUNT=2` when running integration suites locally to help catch timing races before pushing to CI.

## Client acceptance

Client acceptance covers automated component/PTY regressions and human checks in real terminal windows. Use [Client protocol](client.md), [TUI architecture](tui-architecture.md), and [Terminal client](terminal-client.md) as the owning contracts.

### Automated client journeys

Exercise full journeys across compact and standard widths, combining interruptions, empty drafts, newer typing, disconnection, and Session switches over the local Unix-socket transport:

| journey | required observations |
|---|---|
| First message and guidance | Creates one Session; keeps later typing editable during streaming; delivers guidance to the intended Session. |
| Model, tools, and questions | Inspection never triggers execution; permission prompts preserve literal paths/commands and working directory; `ask_user` and approvals keep separate answer drafts, reject stale/duplicate answers, and distinguish cancellation from completed effects. |
| Stop, compact, and recovery | `Esc` dismisses overlays/filters before interrupting work without clearing drafts; Stop and Compact run directly; admission failures and unknown outcomes preserve payload/identity without auto-replay. |
| Recall, rewind, and fork | `Ctrl+R` and `Up` recall without altering history; double-`Esc` and `/rewind` restore prompts cleanly; `fork` preserves the source Session and reuses its identity on retry. |
| `@` completion and local shell | `@` lists only the conversation working directory and inserts literal `@path `; late results never clobber newer queries. `!` commands keep separate drafts/cancellation, enforce the 64 KiB share limit (with descriptive prefix), never rerun on share retry, and keep unshared output out of backend history and logs. |
| Config, model, and tools | Cyclic choices (`Left`/`Right`) apply immediately; inline text edits commit on `Enter` and preserve text on failure; global writes serialize with optimistic version checks; `/tools` inspection never invokes tools or MCP servers. |
| `/config` detail forms | Exercise all seven sections (`providers`, `model`, `classifier_model`, `permissions`, `shell`, `mcp`, and `hooks`). Check versioned writes, validation, provider reference updates, transport-specific MCP fields, and hook ordering. |
| `/profiles` | Load the profile list, save a multiline prompt, and start a draft from the saved profile. Check that selecting a working directory preserves the profile binding. |
| `/hub` & Groups | Open the unified Hub (`Alt+Left`, bare `Left` on empty composer, `/hub`, `/resume`, `/groups`), create Groups with workspace-free (`Workspace.None`) and coding/Worktree members from starter templates or saved `GroupPreset`s in the single-screen editor, verify optional `Coordinator` badges, explicit dispatch, one-shot `NoteOnly`, committed replies, and `Continue` turns, exercise `Alt+Arrow` navigation and two-level `Alt+Left`/`/back` return without losing non-empty drafts, verify 80×24 strip `+N (!K)`, and test Group-scoped multi-agent approval Dock focus and per-`(SessionId, QuestionId)` drafts submitting through Session `answer`. |
| Session deletion | Confirm `session.delete` from the Session browser. An `active_subtree` refusal requires a separate **Force delete subtree** confirmation. Verify that successful deletion removes the subtree and preserves unrelated Sessions and drafts. |
| Shared Sessions and reconnect | Multiple windows share history while keeping local drafts; reconnect repairs missing pages or reloads rewinds without replaying mutations; late replies stay scoped to their originating request. |
| Exit and restart | Guarded keyboard exit preserves unconfirmed work; `/exit` prompts when work runs (**Leave running** vs **Stop tasks & exit**); restart restores persisted facts only. |

### Contract boundaries

Cover these invariants through pure-transition unit tests, fake-protocol e2e suites, and PTY fixtures (waiting for committed layout bounds before inspecting control geometry, and waiting for expected options before sending PTY keys):

- **Protocol and admission**: Strict JSON decoding, malformed input refusal, single-flight bounded queues, and refusal at line/queue/context limits without dropping drafts.
- **Conversation and Markdown**: Independent `Reasoning`/`Tool` blocks separated by blank rows with non-selectable `┆ ` expanded body rails, 1-line collapsed high-signal headers (never auto-collapsing on completion or auto-expanding on error) with structured expanded `Arguments`/`Result`/`Failure`/`Diff` sections, hover highlighting (including code-block **Copy**), full-width prose/code/tables, expandable compacted seams excluded from copies, growing tables, open fences/links, height-only resize, and source-based selection preservation.
- **Retained content and search**: Incremental `record_text` UTF-8 boundary reads, missing/unavailable byte handling, full copy without substituting previews or disk files, search across folded content and pages, and restoring prior folds/anchors on return.
- **Input and navigation**: One action per key, fixed bindings and aliases, multiline soft wraps, CJK/combining/emoji width clipping, bracketed paste with `/`, `!`, `@`, `?`, literal `/etc/hosts` paths, covered-panel stack preservation (Sessions, Search, Config, Tools, PathPicker), and consumed outside-dismissal clicks.
- **Selection, clipboard, and themes**: Pointer and keyboard selection, right-click copy clearing only the matching selection, `/copy` (`Ctrl+P` `copy`) handling missing/unfinished replies, dark/light/unknown backgrounds, and `TrueColor`/`Palette256`/`Palette16` fallbacks.
- **Lifecycle and multi-client**: Host shutdown (`stop-host`, `galatea stop`, signals) halts new work and cleans up process trees and terminal modes. Print mode waits for its turn to settle, socket clients can disconnect without interrupting running work, and an idle background host exits once all clients leave and work drains. A second host fails on `supervisor.lock` before opening the store, slow clients are evicted without blocking others, and restart settles interrupted tasks as `Unknown` or `Cancelled` without replaying tools.

### Layout and shell fixtures

- Exercise layouts at `120×40`, `80×24`, `60×40`, `160×16`, and `40×12`, covering docked `Question` and its compact fallback, full-width transcript with and without the active subagent strip, horizon bar, supporting footer, two-column `/` and `Ctrl+P` cards, inline `Ctrl+R` history search, and focus return after `Alt+P`, `Ctrl+R`, footer directory picker, and `Shift+Tab`.
- Verify composer height stability across focus changes, identical editor width measurement between transitions and rendering, and deferred projection for hidden conversations.
- Exercise shell previews at 10, 60, and 1,000 lines plus long unbroken lines at 40/80 columns (stdout/stderr and capture caps), keeping compact previews within 6 wrapped rows without rerunning commands on expand or select.

### Real-terminal acceptance

Headless fixtures and screenshots do not replace human checks in real desktop terminals. Before claiming support for an OS, terminal, font, or screen reader, record the exact environment and verify:

- Typing, CJK/IME composition, bracketed paste, history recall, clipboard copy/paste into another app, window resize, and interruption during streaming.
- Interrupted execution recovery, reopening saved state, and rejected admission with a newer draft in the composer.
- Local `!` command output, interruption, and visible refusal above the 64 KiB sharing limit.
- For claimed screen-reader combinations: control discovery, editing, sending, reading replies/tool outputs, errors, return navigation, reading order, and streaming announcements without sight or mouse.

### Responsiveness measurements

When investigating latency or validating performance work, measure user-visible response separately from model/network latency under a named terminal, size, build, and workload:

| interaction | start | end |
|---|---|---|
| editing or selection | decoded input reaches host loop | updated text, cursor, or selection emitted |
| opening a view | navigation action dispatched | first usable frame (or loading view) emitted |
| streaming | delta reaches client | text emitted |
| resize | new dimensions reach host loop | updated layout and preserved anchor emitted |

Record sample count, median, P95, max latency, and allocations across short/long histories, large Markdown tails, and streaming + resize, separating queueing time from frame work. Note explicitly that automated timing ends at terminal write completion rather than physical screen paint. Commit or publish CI reports before citing them in shared documentation, and update [Implementation status](status.md#verification) when qualification boundaries change.
