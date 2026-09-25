# Implementation status

Galatea runs the native model/tool loop described in [Architecture](../ARCHITECTURE.md).
The legacy execution loop, inline terminal adapter, and old store format have
been removed. The unreleased schema is version 1; earlier development stores
are not migrated. This page records implemented scope, verification, and
remaining gaps. Subsystem documents own the behavioral contracts.

## Implemented scope

| area | behavior |
|---|---|
| execution | Session, Input, Call, and Attempt records; concurrent tools; input during execution; separate reply delivery; cancellation and recovery |
| persistence | atomic admission and commits, retained requests and results, bounded history and content, compaction, retention, and paused backup restore |
| resource control | shared root budgets, unknown-usage reservations, provider capacity, deadlines, retries, and no-progress pauses |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket transports; native replay, visible reasoning, streaming, usage, images, and context-limit recovery |
| tools | scoped files and version-checked patches, Docker Sandbox shell, Skills and supported plugin components, MCP, discovery, recall, and timers |
| delegation and goals | concurrent child Sessions, independent file copies, briefs and steering, deferred reports, goal continuation, executable checks, and evidence-bound reviews |
| clients | shared backend with automatic startup and idle exit, JSONL stdio, Unix sockets, authenticated HTTP input, and a Hex1b terminal client through Protocol |

The TUI, `open`, and `--request` connect to one backend per store. Disconnecting
leaves admitted work running. Automatically started hosts exit when no clients
or work requiring execution remain; foreground `serve` and configured HTTP
listeners persist. See [commands and configuration](layout-and-config.md).

The terminal uses one conversation area, a bottom composer and status row,
on-demand file/diff readers, fullscreen file browsers, compact pickers, and
Settings. `/` shows suggestions above the composer. Empty drafts show a hint
that disappears while typing; it never becomes message or clipboard content.
Selection and drafts survive streaming, resizing, and view changes. Mouse-wheel
scrolling preserves keyboard focus. Main surfaces inherit the terminal's
background, including transparency; foreground colors use the startup theme.
Restart after changing the terminal theme.

Sessions are named from the first nonblank user message, with a manual rename
option and no model call. Root and child Sessions are independently selectable.
Local messages retain the same `You` label when loaded from history. User shell
commands run on the client; sharing their output adds context without waking
the agent. Interactive commands receive the terminal and return it afterward.
See [client behavior](client.md) for exact interaction and protocol rules.

## Verification

The latest local checks on 2026-09-26 passed the solution graph build,
formatting, and all **356 tests: Core 13, Runtime 115, App 228**. Evaluation-runner
checks and all five scripted artifact tasks also passed. These tests use local
fixtures, not paid providers. Commands and CI gates are in [AGENTS.md](../AGENTS.md).

| boundary | evidence |
|---|---|
| Runtime and storage | Tests cover admission rollback and redelivery, concurrent work, cancellation, shared budgets, unknown effects, retries, compaction, retention, checks, reviews, and backup with deferred reports or timers. |
| Model adapters | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs) cover native pairing, prefix changes, replay after compaction, malformed output, and usage. [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover HTTP/WebSocket replay and bounded credential-refresh recovery. |
| Backend processes | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs) cover separate client directories, exit during work, startup and idle races, delayed timers, duplicate receipts, and persistent hosting. |
| Terminal interaction | [Interaction tests](../tests/Galatea.App.Tests/TerminalInteractionTests.fs) inspect rendered cells, input and clipboard bytes. Coverage includes Unicode, multiline paste, placeholder visibility, undo, exact selection, wheel focus, command completion, retained drafts, and dialog dismissal. |
| Layout and multiple clients | [Layout tests](../tests/Galatea.App.Tests/TerminalLayoutInteractionTests.fs) cover split, stacked, fullscreen and small-screen behavior. [Multi-client tests](../tests/Galatea.App.Tests/MultiClientInteractionTests.fs) cover independent drafts, peer exit and uncertain admission without automatic replay. |
| Real terminal process | [Linux PTY tests](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drive a real TUI against a fake backend: streaming, resize, cancellation, model/directory selection, references, history, copy, file/diff review, child history, Settings, terminal handoff, and exit. |
| Artifact tasks | [The evaluation runner](evaluation.md) verifies repository repair, CSV conversion, independent totals, interruption/restart, and delegated totals using actual tools and independent artifact graders. |

A separate 2026-09-26 PTY check connected the real TUI to an automatically
started backend with a fresh store and the local echo model. It sent two
messages, including Chinese text, confirmed backend shutdown after exit,
reopened the saved Session after restart, and sent a third message. All inputs
and replies were preserved. Recorded model requests contained the earlier
input/reply pairs in order. SQLite integrity and foreign-key checks passed;
no Attempts remained incomplete.

The [integrated Runtime test](../tests/Galatea.Runtime.Tests/IntegratedTests.fs)
combines a retained large result, concurrent artifact-producing children,
interrupted compaction, reopening, report delivery, and a required final check.
It retains content references and child identities in the fixture; it does not
prove that a resumed model can recover all work from its request alone. The
scripted interruption task separately resumes from recorded model context,
without reinjecting the objective, but does not force compaction.

### Live-provider evidence

Earlier authorized runs used `gpt-6-luna` with low reasoning through the
Responses adapter. Basic authentication, text replies, usage, multi-round file
edits, restart, and recall were exercised. These runs qualify those bounded
paths, not broad task reliability or every provider.

The [live scenario results](../eval/baselines/2026-09-23-live-luna.json) and
[provider-fix regression](../eval/baselines/2026-09-23-provider-fixes.json) preserve
initial failures: incorrect order totals, a budget pause, and an F# repair that
did not compile. Continued sessions passed later checks after additional budget
or explicit compiler feedback. Those continuations do not turn initial failures
into passes. A later three-message file-edit/restart workflow passed, but did
not establish autonomous performance across the evaluation suite.

A 2026-09-25 live PTY run completed two dialogue rounds and recovered their
replies and visible reasoning after reopening. A separate file request read
its fixture correctly but paused at the budget limit before a final reply;
it is not a completed file-task pass. Combined charged usage was 11,223 tokens
under a 20,000-token aggregate limit.

The WSL clipboard path was exercised through `wl-copy` and the Windows
clipboard API, with original clipboard contents restored. Echo PTY checks also
exercised Vim handoff, shell interruption, and context-only sharing. These do
not qualify input-method composition or human usability in a graphical terminal.

### Performance evidence

A 2026-09-25 headless 120×32 test with a fake backend and 20 samples per operation
measured input P95 at 16.8/14.7 ms and streaming P95 at 23.9/24.2 ms for
100/1,000 retained messages. History loading took 31/66 ms. Process-wide
allocations for 20 stream updates, 20 inputs and 20 clears were 130.8/259.9 MiB,
including fixtures and screen snapshots. These are local measurements of an
earlier build, not current graphical-terminal latency or renderer-only profiling.

## Outstanding acceptance

- Command suggestions do not explain unavailable actions. Long notices have no
  full-text view, and conversation file links require the item actions menu
  instead of opening directly on click.
- Startup, selection, scrolling, resizing during streaming, focus, IME input,
  and clipboard usability still need real-window qualification in Windows
  Terminal and other supported terminals. Headless and PTY tests establish
  behavior, not human visual acceptance.
- Goal continuation and review strategies have not been compared through the
  evaluation runner. A passing deterministic fixture is not a model-capability
  benchmark. Preserve failed and unsupported outcomes in future comparisons.
- Broad live-provider compatibility, task reliability, cost, and latency remain
  unqualified, including the ChatGPT Lite endpoint. Further paid runs require
  separate authorization and a concrete budget.
- Docker deployment and HTTP operation behind a TLS proxy remain unqualified.
  Shell fixtures use real local processes with a test Docker CLI.
- Automatic backend detachment and full integration checks were exercised on
  Linux. macOS and Windows have CI unit jobs but no equivalent recorded process
  qualification here.

## Deployment limits

Isolated delegation copies files; it is not a process sandbox and does not merge
changes back automatically. It withholds the whole-workspace Docker shell
because that adapter cannot enforce the copy's narrower scope. Media adapters
send native images; audio remains a retained reference. Web and desktop clients
are not implemented.
