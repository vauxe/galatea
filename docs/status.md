# Implementation status

This page records current implementation, verification evidence, and remaining gaps.
[Architecture](../ARCHITECTURE.md) and the subsystem documents define the contracts.
Git history records earlier changes.

## Implemented scope

| area | current implementation | contract |
|---|---|---|
| execution | Session, Input, Call, and Attempt records; concurrent tools; cancellation, recovery, and separate reply delivery | [Architecture](../ARCHITECTURE.md) |
| persistence | SQLite admission and result transactions, retained requests and content, bounded history, and paused backup restore | [Storage and backup](layout-and-config.md#store-and-backup) |
| scheduling | One owner coordinates recovery, dispatch, result commits, and shutdown; independent Sessions prepare instruction and notes files asynchronously | [Calls](../ARCHITECTURE.md#calls) |
| resource control | Root budgets shared with children, unknown-usage reservations, model and tool capacity, deadlines, retry limits, and bounded goal continuation allowances | [Budgets and limits](../ARCHITECTURE.md#budgets-and-limits) |
| context | Native history, recorded goal and notes presentations, compaction, recall, retention, and conservative token estimates | [Context and memory](memory.md) |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket adapters; native replay, visible reasoning, streaming, usage, images, and context-limit recovery | [Provider boundary](providers.md) |
| tools | Scoped files, version-checked patches, Docker Sandbox shell, installed Skills and supported plugin components, MCP, discovery, recall, timers, and configured checks | [Tool interface](tool-interface.md) |
| delegation and goals | Child Sessions, shared or copied workspaces, steering, deferred reports, native goal decisions, bounded continuation, and evidence-bound reviews | [Delegation](subagents.md) |
| clients | One shared backend per store, automatic startup and idle exit, JSONL stdio, Unix sockets, authenticated HTTP, and the Protocol/Terminal-based TUI | [Protocol](client.md), [terminal interactions](terminal-client.md) |
| configuration | User configuration and data in the selected application directory; workspace model and reasoning defaults for new local Sessions | [Layout and configuration](layout-and-config.md) |

The store uses record format 2.
A fixed constraint in the metadata table and an exact schema comparison enforce this format.
Runtime rejects older formats before reading records or writing application data.
It does not migrate or reset them. Restart and backup recovery require the current format.

The scheduler retains returned results after commit failures, without repeating adapter I/O.
Queries include newly admitted database work and do not require scheduler ownership.
The context display reuses a prepared estimate.
It does not read instruction files or estimate newly pending input for each query.

Shutdown waits for preparation and Attempt workers before it releases adapters and the store.
An underlying operation can continue after its Attempt times out.
Runtime tracks its uncertain effect and occupied capacity separately.
The host cannot forcibly cancel synchronous file callbacks.

Durable shell requests cleanup when the [owning Session ends](shell.md#session-lifetime), independently of backend lifetime.
Real Docker termination remains unqualified, and ended Sessions cannot collect remaining output through model tools.

Startup loads configuration and acquires the store before it records abandoned Attempts.
It then activates providers and tools.
If configuration loading fails, startup does not reach the step that records abandoned Attempts.

The working model uses `goal_decide` to wait, complete, or fail a goal.
A natural response stop can trigger an automatic goal continuation.
It does not start an independent assessment or automatically run required checks.
Ordinary children follow separate [reporting rules](subagents.md#report), which can schedule checks before reporting.

Deterministic tests cover revisions, evidence checks, atomic decisions and continuations, waiting, cancellation, restart, and ordinary child reports.
These tests do not establish an improvement in task quality.

## Client architecture

[ClientTransition](../src/Galatea.Tui/ClientTransition.fs) combines pure state, navigation, and presentation changes.
Effects control connections, processes, clipboard operations, and preference writes.
Terminal input and backend notifications enter one serialized host update path.
Rendering does not change the client snapshot.
[Galatea.Terminal](../src/Galatea.Terminal/README.md) supplies terminal primitives. The project does not depend on Hex1b.

The client retains drafts for each Session and supports admission recovery, conversation search, and file and diff browsers.
It also includes capability inspection, goal and budget controls, Settings, native clipboard helpers, and selectable transcript text.
Streaming, retained history, and confirmed content share stable entry identities.
Before it updates a view, the client checks each query or late effect against its request, Session, binding, or draft.

User `!` commands run as noninteractive local processes, separately from model-selected Docker shell calls.
Their standard input reaches EOF. They receive no PTY or controlling console.
Output is bounded. Sharing adds context without waking the model.

Process tests and client tests hosted in a PTY cover Linux glibc behavior.
The Windows detached-process path compiles, but has not passed acceptance on a Windows host.
The user-command path does not support macOS.

### Shared interaction implementation and gaps

The [terminal client contract](terminal-client.md) defines intended interactions.
The following gaps remain. Existing evidence does not establish acceptance of the entire interface.

| area | implementation boundary or remaining work |
|---|---|
| recovery feedback | Unresolved conditions retain operation and source identity, survive dismissal, and reject stale resolutions. Contextual recovery actions and consistent local/global error ownership are incomplete across surfaces. |
| selection and copying | Transcript bodies, summaries, and diagnostic values have source-aware selection. Generic browser labels use control selection; arbitrary browser text copying and consistent active/retained selection across all surfaces remain incomplete. |
| input hints | Composer and major actions use effective key bindings. Complete contextual hints and waiting feedback across every surface remain unqualified. |
| paste | Bracketed paste remains literal and size-bounded. There is no timing-based paste fallback; folded-paste editing and target-terminal fallback behavior are not implemented or qualified. |
| user shell sharing | Capture retains up to 128 KiB per stream, but sharing currently sends one text message. If its output and descriptive prefix exceed the 64 KiB message limit, the result remains local with a notice. The content-reference path required for larger shared output is not implemented. |
| content inspection | Text reads retain exact source and completeness. Binary or undecoded attachment inspection shows the latest loaded byte slice, not an assembled attachment. This is not a model-request viewer. Completeness feedback across every surface remains unqualified. |
| search | Backend recall matches decoded string values in retained history and surviving metadata. Search of external content bodies and precise UI match locations for metadata or transformed tool payloads are outside the verified path. |
| symbols and colors | Unicode/Simple symbols and color fallback are implemented. Some generated labels and notices still contain Unicode punctuation; custom palettes, compositing, glyph widths, and font fallback need real-terminal acceptance. |
| clipboard | Native clipboard helpers and operation ownership are implemented. OSC 52 delivery is not implemented. |
| accessibility | No operating-system, terminal, and screen-reader combination has recorded acceptance. Keyboard and PTY tests do not establish reading order or usable status announcements. |
| complete journeys | Deterministic tests cover drafts, source inspection, browser return state, explicit settings application, interruption, and multiple clients. Real-window setup, large Session families, IME, and cross-client recovery still need acceptance. |

### Terminal rendering

Completed entries reuse layout.
Safe streaming appends retain completed Markdown layout and reparse the changing tail.
Width changes still reflow loaded history.
Row aggregation grows with loaded content. Large tables can take time to prepare.
Unsafe Markdown appends can require the parser to process an entire entry again.

Selection traverses the selected range.
The glyph-cache budget does not limit loaded source text or all layout data.

The host queries terminal modes and restores their reported original values.
If reports are unavailable, it uses private mode save and restore.
If neither method is available, cleanup uses conventional defaults.
Preservation of earlier modes has not passed acceptance in that case.

Terminals that support color-change notifications can update their colors.
Other terminals retain startup colors.
Actual IME composition has not passed acceptance.

### Terminal performance limits

Deterministic tests cover input batching, bounded dispatcher work, combined output writes, and layout reuse.
The optional local acceptance probe measures selected workloads. It does not enforce a fixed latency budget.
Older measurements without a terminal window apply only to their recorded build and environment.
They do not establish current end-to-end latency. Responsiveness across different terminals still needs acceptance.

## Verification

The latest full `check` passed on 2026-10-03 for the working tree based on `e9ebd40`.
**862 cases passed: Core 16, Runtime 173, App 570, and Terminal 103.**
This run covers shell lifecycle behavior after termination-state consolidation and shared UTF-8 prefix handling.
The solution graph build had no warnings or errors.
Formatting, locked restore, dependency audit, and configured analyzer error gates passed.
Advisory analyzer warnings remained.

These tests use local fixtures.
They do not establish real-provider or Docker acceptance, or an improvement in task quality.

The documentation review on 2026-10-03 covered 27 English Markdown files and 24 local Chinese files.
It checked contracts against source and tests, and corrected differences in both languages.
Static checks covered local links, anchors, JSON examples, sentence length, and paragraph length.
These checks do not establish full STE dictionary compliance or product acceptance.

[AGENTS.md](../AGENTS.md) defines commands and CI checks.
`unit` runs unit lists. `full` runs integration and e2e lists.
`check` combines them with lint and the solution build.
Optional tools and records under ignored `eval/` are absent from a fresh checkout.
They are not solution or CI dependencies.

### Regression coverage

Goal regressions cover bounded automatic continuation, waiting, wake-up, and completion evidence.
They check that goal presentation supplies the objective without repeating it in continuation messages.
Result-window tests cover store reopening, deadline expiry, early delivery after new guidance, and duplicate prevention.
Model and tool Attempts share deadline handling. Evidence tests use the production goal-decision query.

Completion tests cover valid evidence outside the status display limit and rejection after applicable failures, unknown results, or evidence changes.
Scheduler tests cover idle Session filtering, new input, cancellation, future timers and retries, goal continuation, and child-report maintenance.

Review tests cover rejection of guidance from the producing Session.
Recall tests search decoded text across pages and retention changes.
Compaction tests retain native envelopes across compaction, fallback, and restart.
They also check that an independent summary model does not change the size-comparison model or prevent ordinary work from resuming.

Persistence tests check that the new metadata survives serialization and reject records with missing fields.
Store-opening tests reject the previous record format without rewriting its data.

| boundary | evidence |
|---|---|
| Runtime and storage | [Runtime tests](../tests/Galatea.Runtime.Tests) cover admission, redelivery, concurrency, cancellation, budgets, recovery, compaction, retention, goals, checks, reviews, and backup. |
| Model protocols | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs) and [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover native pairing, replay, malformed output, usage, transport failures, and bounded credential refresh. |
| Backend lifecycle | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs), [native tests](../tests/Galatea.App.Tests/NativeTests.fs), and [transport tests](../tests/Galatea.App.Tests/ClientTransportTests.fs) cover startup, multiple clients, disconnection, idle exit, failure, and shutdown. |
| Client state and effects | [State tests](../tests/Galatea.App.Tests/ClientArchitectureStateTests.fs), [admission tests](../tests/Galatea.App.Tests/ClientAdmissionTests.fs), and [effect tests](../tests/Galatea.App.Tests/ClientEffectsTests.fs) cover ownership, interleavings, draft recovery, limits, and late results. |
| Terminal behavior | [Interaction tests](../tests/Galatea.App.Tests/TerminalInteractionTests.fs), [multiple-client tests](../tests/Galatea.App.Tests/MultiClientInteractionTests.fs), and [Terminal tests](../tests/Galatea.Terminal.Tests) exercise text, selection, layout, protocol events, and incremental frames. |
| Real client process | [Linux PTY tests](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drive the actual TUI with fixtures. They establish exercised process and interaction behavior, not human visual acceptance. |

The [integrated Runtime test](../tests/Galatea.Runtime.Tests/IntegratedTests.fs) combines a retained large result, concurrent children, interrupted compaction, reopening, deferred reports, and a required final check.
The fixture retains content references and child identities.
It does not prove that a real model can rediscover all work from its request after recovery.

Optional local simulator and artifact runs use real adapters and tools with scripted model responses and independent artifact graders.
The simulator covers repeated messages, multiple Sessions, persistence, and native tool-result replay.
These runs verify the exercised execution path. They do not measure model capability.

### Live-provider evidence

Earlier authorized Responses runs used `gpt-6-luna` with low reasoning.
They exercised authentication, replies, usage, file edits, restart, and recall.
Local records are `eval/baselines/2026-09-23-live-luna.json` and `eval/baselines/2026-09-23-provider-fixes.json`.
They retain the initial failures: incorrect totals, budget exhaustion, and a code repair that did not compile.
Later success after added budget or compiler feedback does not turn those failures into passes.
A subsequent workflow with three messages, an edit, and a restart passed.

A live PTY run on 2026-09-25 completed two dialogue rounds and recovered replies and visible reasoning.
A separate file request paused at its budget limit before a final reply.
It was not a completed task pass.
These runs predate the current code. They do not establish reliability of all providers or of the current task loop.

## Outstanding acceptance

- Broad live-provider compatibility, reliability, cost, and latency, including
  the ChatGPT Lite endpoint, remain unqualified. Further paid runs require
  separate authorization and a concrete budget.
- Goal continuation and review strategies have not had a comparative task
  evaluation. Deterministic fixtures do not establish success-rate or cost gains.
- Docker deployment and HTTP behind a TLS proxy remain unqualified. Shell
  fixtures use real local processes with a test Docker CLI.
- Backend detachment and full integration checks were exercised on Linux.
  macOS and Windows have CI unit jobs but lack equivalent recorded process
  qualification.
- Startup, focus, selection, scrolling, resize during streaming, IME,
  clipboard, colors, and accessibility need human acceptance in real terminal
  windows. Synthetic renderings, frame replay, and PTY tests are separate evidence.

## Deployment limits

Project configuration accepts only `model` and `reasoning_effort` in the selected workspace.
The implementation does not search parent directories or provide project trust registries and hooks.
Projects cannot activate their own providers or tools.
Skills load from installed directories.
Plugin support covers only the components in the [tool contract](tool-interface.md).

Isolated delegation copies authorized files.
It is not a process sandbox and does not merge changes back automatically.
Galatea withholds the whole-workspace Docker shell because that adapter cannot enforce the copy's narrower scope.
Independent command execution needs a suitable execution boundary.

Media adapters send native images. Audio remains a retained reference.
Web and desktop clients are not implemented.
The store is one trust domain. It does not isolate mutually untrusted tenants.
[Process and network boundary](sandbox.md) defines the deployment boundary.
