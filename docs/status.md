# Implementation status

Galatea runs the native model/tool loop described in [Architecture](../ARCHITECTURE.md).
The legacy execution loop, inline terminal adapter, and old store format have
been removed. The store has no version marker or format compatibility guarantee
between builds; incompatible development stores are not migrated.
This page records implemented scope, verification, and remaining gaps.
Subsystem documents own the behavioral contracts.

## Implemented scope

| area | behavior |
|---|---|
| execution | Session, Input, Call, and Attempt records; concurrent tools; input during execution; separate reply delivery; cancellation and recovery |
| persistence | atomic admission and commits, retained requests and results, bounded history and content, compaction, retention, and paused backup restore |
| resource control | shared root budgets, unknown-usage reservations, provider capacity, deadlines, retries, and no-progress pauses |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket transports; native replay, visible reasoning, streaming, usage, images, and context-limit recovery |
| tools | scoped files and version-checked patches, Docker Sandbox shell, Skills and supported plugin components, MCP, discovery, recall, and timers |
| delegation and goals | concurrent child Sessions, independent file copies, briefs and steering, deferred reports, native goal decisions, bounded continuation, executable checks, and evidence-bound reviews |
| clients | shared backend with automatic startup and idle exit, JSONL stdio, Unix sockets, authenticated HTTP input, and a terminal client built on Protocol and Galatea.Terminal |
| configuration | user configuration and state under `~/.galatea` or absolute `GALATEA_HOME`; workspace model and reasoning defaults for new local Sessions, without changing shared provider authority |

Project configuration currently supports only `model` and `reasoning_effort`
in the selected working directory. Parent-directory discovery, trust registries,
project hooks, and project-specific provider or tool activation are not
implemented. File patches protect project `.galatea`; shell policy remains
the deployment's responsibility. Isolated child workspace copies use
`artifacts/`; Skills load from their installed directories without workspace
copies. Script visibility depends on the configured sandbox. See
[configuration](layout-and-config.md).

Settings updates use one request shape for single and related field edits.
The terminal keeps each draft choice's source and value together, so refreshed
defaults preserve explicit selections. See the [client contract](client.md).

Default instructions are bundled with App. The optional user-level `AGENTS.md`
adds preferences and fictional role-play without replacing those instructions.
Existing workspace instructions keep their authorized scope. The backend
rereads user instructions for each model request; it neither installs nor
loads `seed.md`. See [user instructions](layout-and-config.md#user-instructions).

The TUI, `open`, and `--request` connect to one backend per store. Disconnecting
leaves admitted work running. Automatically started hosts exit when no clients
or work requiring execution remain; foreground `serve` and configured HTTP
listeners persist. See [commands and configuration](layout-and-config.md).

The terminal uses one conversation area, a bottom composer and status row,
on-demand file/diff readers, fullscreen Sessions/search/file browsers, anchored
short choices, and work-area readers and Settings. `/` shows suggestions above the composer. Empty drafts show a hint
that disappears while typing; it never becomes message or clipboard content.
Selection and drafts survive streaming, resizing, and view changes. Mouse-wheel
scrolling preserves keyboard focus. Auto appearance inherits the terminal's background, including transparency.
When the background is unknown, Auto keeps terminal-default text and surfaces,
uses named ANSI colors for semantic accents, and retains reverse selection.
High contrast dark and light appearances paint an explicit canvas; changing
appearance refreshes the running client while preserving its draft.
Transcript rendering applies inline Markdown styles and token colors for known
code languages and diffs. Unknown languages remain readable plain text. Terminals
supporting color-scheme notifications refresh colors while running; other
terminals keep their startup colors until restart.

Sessions are named from the first nonblank user message, with a manual rename
option and no model call. Root and child Sessions are independently selectable.
Local messages retain the same `You` label when loaded from history. User shell
commands run on the client; sharing their output adds context without waking
the agent. All `!` commands run as noninteractive local processes. Standard
input reaches EOF, and the child has no PTY or controlling console. The TUI
stays active while separate standard-output and standard-error pipes are
drained. Each sanitized stream retains at most 131,072 UTF-8 bytes; live
previews update at most ten times per second, with a final update on completion.
Alternate-screen content is omitted, non-linear screen rewrites are marked
partial, and truncation or incomplete output is labelled. The sharing choice
and originating Session are captured when the command starts;
the completion remains a context-only message and does not wake the model.
Ctrl+C cancels the owned process in Shell mode. Shell mode exposes a Message
button with the configured dismissal key. Backspace on its empty composer
returns to message mode; nonempty input retains ordinary deletion, and each
mode keeps its draft.

The Linux glibc process path is implemented. The Windows detached-process
backend compiles but has no Windows-host verification. macOS is explicitly
unsupported. Shell commands are not classified or rerun automatically as
interactive programs. A process that needs terminal input cannot use this path.
Linux PTY-hosted TUI tests verify the client's command workflow without
giving the child a PTY; they do not establish human visual acceptance.
See [client behavior](client.md) for exact interaction and protocol rules.

Direct commands include `/clear`, `/status`, `/warnings`, `/diff`, `/compact`,
and `/goal`. They share the existing new-conversation and panel actions;
status and unresolved notices remain inspectable after disconnection. Help
lists direct commands from the same registry used for parsing and completion.
`/clear` is the sole new-conversation command and explains that history and
running work are retained. Status and notice details each have one menu entry.
Reconnect appears only while disconnected, and mode switches omit
the current mode. Ended-Session controls and Resume without a paused or blocked
snapshot explain why they are unavailable.

The implementation now shares reconciliation eligibility between scheduling
and work detection, terminal child outcomes between reporting and work detection,
Codex credential refresh between response and compaction, and path-link checks
between authority creation and file operations. The client derives pending
cancellation from its request state. Regression coverage also includes message
redelivery after closure, explicit model selections, shell startup and stdin
backpressure, worker loss, provider stream errors, complete reasoning summaries,
and grapheme editing. Unicode output rewrites that cannot be reconstructed are
marked partial. Malformed reasoning metadata stays within the provider's item
error boundary, preserving valid text and tool calls. Child-report scans advance
through bounded batches and revisit earlier work even while new children arrive;
the scan cursor is an in-memory hint, not persistent execution state.

Dispatch now counts each scheduled or physically unfinished Call once, including
work that outlives an Attempt timeout. Budget settlement uses merged observed
and final usage. Codex handshake failures share HTTP classification, delayed
credential rejections preserve the current refresh fence, and Responses
content-filter stops retain valid output and usage.

Workspace Git queries use controlled temporary metadata and cannot activate
repository-configured executables; submodule working-tree inspection is omitted.
Directory creation validates every missing ancestor before writing. Shell
termination can close full output capture without waiting for consumption,
preserving captured bytes and recording an incomplete tail. Terminal pointer
gestures preserve edits newer than the displayed frame; Tab capture preserves
existing cells, and word navigation classifies graphemes consistently in both
directions.

Explicit model selections now participate in message request identity. Old
receipts that omitted these selections are not migrated; new strict redelivery
checks cannot recover the missing original selections.

Runtime dispatch distinguishes stale requests and insufficient budgets with
typed failures. Global scheduler maintenance runs once per round, and Session
dispatch queries only its own active and reconcilable Calls. App owns one tool
publication policy and one provider-kind classification. Protocol owns stable
Session-query and history-item contracts; the terminal host and interaction
scenarios share a complete pure transition. Goal continuation instructions and
no-progress rules share one policy helper without moving transaction boundaries.
These changes consolidate existing behavior; they do not establish improved
task outcomes for goal continuation or model review.

Instruction and notes preparation now runs separately for each Session, so a
slow file read does not stop other Sessions from dispatching. Completed
preparation is checked against its binding, presentation epoch, and cancellation
boundary before current records are composed into a request. Context display
reuses the latest prepared estimate;
Session publication deduplicates the complete visible snapshot.

Execution now has a single scheduler owner for dispatch and completion, with no
cross-Session transition lock. Background Attempts return results for the owner
to commit. Completed results remain tracked until committed, and pending child
report scans keep execution busy; transaction failures can retry the commit
without repeating the adapter. Concurrent or reentrant drivers fail immediately,
while read-only work queries continue to include newly admitted database work.
SQLite transactions and physical-work capacity checks remain in place. Shutdown
joins preparation and Attempt workers and records their available results before
closing the store, including after a cancellation or scheduler failure. The
synchronous file callbacks still cannot be forcibly cancelled.

`Execution.Run` now owns recovery, scheduling, and drain under one owner for
its whole lifetime. Low-level drivers are internal test entry points. The host
cancels and awaits Run instead of arranging separate recovery and drain calls.
It also stops and joins the client transport if execution exits, including
stdio reads, so a failed scheduler cannot leave a listener admitting new work.
Startup still records interrupted Attempts before adapter activation, preserving
their unknown outcomes even when configuration or activation fails.

Result-window deadlines derive from the committed Attempt rather than a second
completion field. Window and dispatch-error caches are owned solely by the
scheduler and use ordinary dictionaries; concurrently queried work collections
retain synchronized access.

## Verification

Ordinary checks use the tracked test projects: `unit` runs their unit lists,
including Core properties, and `full` runs integration and e2e lists. `check`
combines those suites with lint and the solution build. The tools and records
under `eval/` are optional local material, excluded from version control, the
solution, and CI. A fresh checkout does not include them. Earlier evaluation
results below describe completed runs under the checks available at that time.

On 2026-10-02, the full `check` target passed. The solution graph build had no
warnings or errors, and all **840 regression cases passed: Core 16, Runtime 158,
App 563, Terminal 103**. Formatting, locked restore, dependency audit, and the
configured analyzer error rules passed; advisory analyzer warnings remain.
These checks used local fixtures, without real-provider or Docker qualification.
Commands and CI gates are in [AGENTS.md](../AGENTS.md).

The App suite includes two real Linux PTY workflows. The local Responses
simulator verifies reasoning, a preamble, a real file-tool round, a final
Markdown answer, and return to idle across an initial request, another request
in the same Session, and a different Session. A separate Linux PTY run connects
the actual terminal client, backend, and simulator through one complete file
read and exits cleanly. These checks use local fixtures, not a real model.

The optional local terminal acceptance probe (`eval/tui-acceptance.fsx`)
checks 1,000 loaded replies, concurrent streaming and editing, reasoning
previews and explicit expansion, Settings return, and Color Off. It retains a
Chinese, combining-character, and emoji draft across 120×40, 80×24, 60×40,
160×16, and 40×12 cells, including composer spacing and the blank footer row.
Cell assertions also cover readable tool output, full model names, status
colors without bold, and omission of duplicate read attachments and generated
streaming badges. Frame replay and PTY checks do not establish human visual,
IME, system-clipboard, or screen-reader acceptance.

### Terminal performance limits

The terminal batches ordinary input, bounds dispatcher work between frames,
coalesces pending output, and reuses safe transcript geometry. Tests cover
Unicode editing, queue progress, append/source-copy correctness, and cache
ownership. The acceptance probe records input, stream, scroll, resize, and
reasoning-disclosure timings; it does not enforce a fixed latency budget.

Width changes still reflow loaded history. Row aggregation and affected-history
indexes scale with loaded content, and large tables can incur cold preparation
costs. Syntax-sensitive or unsafe Markdown appends may require full parsing;
selection across entries traverses the selected range. The glyph-cache budget
does not bound loaded source text or compact geometry. These remain limits to
qualify on supported workloads and real terminals.

### Regression coverage

| boundary | evidence |
|---|---|
| Runtime and storage | Tests cover admission rollback and redelivery, concurrent work, cancellation, shared budgets, unknown effects, retries, compaction, retention, checks, reviews, and backup with deferred reports or timers. |
| Model adapters | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs) cover native pairing, prefix changes, replay after compaction, malformed output, and usage. [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover HTTP/WebSocket replay and bounded credential-refresh recovery. |
| Backend processes | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs) cover separate client directories, exit during work, startup and idle races, delayed timers, duplicate receipts, and persistent hosting. |
| Terminal interaction | [Interaction tests](../tests/Galatea.App.Tests/TerminalInteractionTests.fs) inspect rendered cells, input and clipboard bytes. Coverage includes Unicode, multiline paste, placeholder visibility, undo, exact selection, wheel focus, command completion, retained drafts, and dialog dismissal. |
| Terminal primitives | [Galatea.Terminal tests](../tests/Galatea.Terminal.Tests) exercise grapheme widths, text editing, input decoding, UI events, and incremental frame output against an in-memory terminal model. |
| Layout and multiple clients | [Layout tests](../tests/Galatea.App.Tests/TerminalLayoutInteractionTests.fs) cover split, stacked, fullscreen and small-screen behavior. [Multi-client tests](../tests/Galatea.App.Tests/MultiClientInteractionTests.fs) cover independent drafts, peer exit and uncertain admission without automatic replay. |
| Real terminal process | [Linux PTY tests](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drive a real TUI against a fake backend: streaming, resize, cancellation, model/directory selection, references, history, copy, file/diff review, child history, Settings, local command execution, and exit. |
| Local artifact tasks | The optional local evaluation runner has verified repository repair, CSV conversion, independent totals, interruption/restart, and delegated totals using actual tools and independent artifact graders. These runs are separate from ordinary checks; see [Evaluation](evaluation.md). |

A separately recorded 2026-09-26 PTY check connected the prior TUI build to an
automatically started backend with a fresh store and the local echo model. It
sent two messages, including Chinese text, confirmed backend shutdown after
exit, reopened the saved Session after restart, and sent a third message. All
inputs and replies were preserved. Recorded model requests contained the
earlier input/reply pairs in order. SQLite integrity and foreign-key checks
passed; no Attempts remained incomplete. This predates the current terminal
renderer integration and does not qualify its real-window behavior.

A 118×38 synthetic render through the in-memory terminal was captured to HTML
and visually inspected. It checks the composed screen in that model; it is not
a real terminal window or human usability acceptance.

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

The local records `eval/baselines/2026-09-23-live-luna.json` and
`eval/baselines/2026-09-23-provider-fixes.json` preserve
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

### Goal decisions

On 2026-10-01, the solution graph build passed with no warnings or errors.
All **752 regression cases passed: Core 13, Runtime 132, App 511, Terminal 96**.
Formatting, all production analyzer error rules, evaluation-runner and usage
checks, and five scripted artifact scenarios passed. Advisory type-annotation
warnings remain. These checks used local fixtures and no real provider.

The working model now uses Runtime's native `goal_decide` tool. Required checks
run only through ordinary `check` calls, and natural stops no longer start an
independent assessment. Successful receipts retain provider pairing
without triggering another model request. Decision effects, completion,
continuation, and notices commit together. Each model Attempt keeps a request
position so retries can use evidence included in their fresh request.

Goal text now uses the existing recorded presentation instead of a second copy
in the instruction prefix. Model requests and `status` share tool publication
rules. Normal completion and operator resolution share native result delivery,
including check Call identifiers and deferred acknowledgements. Only the tracked
continuation wakes further goal work; clearing it preserves native pairing.
Unused Skills interfaces and duplicate activation fields have been removed.
Snapshot review presets now refuse `isolated: true` rather than silently ignoring it.

Deterministic tests cover model-driven checks, exact and superseded evidence,
native caller and revision validation, new guidance, waiting, restart, missing
decision bounds, and ordinary child reports. This establishes runtime behavior;
real-model success, cost, and latency compared with the earlier policy remain
unqualified. The optional local live evaluation summary records
request/compaction/check counts and known usage; missing original reservations
and prices remain null.

## Outstanding acceptance

- Startup, selection, scrolling, resizing during streaming, focus, IME
  composition, and clipboard usability still need real-window qualification in
  Windows Terminal and other supported terminals. Headless, synthetic, and PTY
  checks establish behavior, not human visual acceptance.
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

## Client architecture

The [client architecture](client.md#state-and-module-responsibilities) is split
between `ClientState`, `ClientNavigation`, `ClientPresentation`, and
`ClientEffects`. `ClientTransition` composes the complete pure update used by
the host and interaction scenarios. Navigation transitions depend only on the before/after snapshots and event;
the terminal resolves their focus intent against rendered controls. Terminal
input and backend notifications commit through one serialized host entry point. The host reads the next notification only after
applying the previous one; it no longer accumulates an unbounded client-event
queue. Typing reuses unchanged conversation projections.

Submission captures the target, editor revision, text and references. Local
refusal keeps the draft; acceptance clears only the captured editor revision
and moves references into pending ownership. Rejection or uncertain admission
restores captured content without deleting later input or references. Draft
recovery, rename cleanup and reference-picker completion are pure transitions.
An in-flight reference capture blocks message submission for its originating
draft even after its picker closes. The draft and ready references remain intact;
capture completion makes the reference available to that same unsent draft.

An ordered sender allows 128 waiting writes plus the active write. A full queue
refuses a request before transmission; a ten-second write deadline cancels the
actual I/O token. The host ignores results from replaced connections. Clipboard
execution admits one copy at a time, returns its operation and owner identity,
and suppresses late feedback after shutdown; closing the client does not wait
for an uninterruptible clipboard helper.
Interface preference changes apply locally in a pure transition and save outside
the UI dispatcher. One write runs at a time and at most one newer snapshot waits;
new changes replace that waiting snapshot. Results identify their operation,
so an obsolete save cannot clear a current pending or failed save. A failed
write keeps the runtime preference and reports that it was not saved. Shutdown
retires queued saves and ignores late results without waiting for stalled disk I/O.

Normal exit waits up to ten seconds for pending message admission and drains
accepted connection writes. Rejection, disconnection or expiry postpones exit
and keeps recovered drafts available; it does not wait for an agent reply.
Separately, the client accepts at most 128 messages awaiting admission across
all Sessions, including deferred first-Session messages and shell shares. A
receipt or rejection releases capacity; waiting for a model reply does not use
it. At capacity the composer stays intact, and completed shell output remains
local with a `not shared` label.

Command suggestions show local unavailability reasons without removing the
command or deleting its draft on Enter. Exact command matches precede description
matches. Notices open a scrollable full-text view with exact copying and retain
the original draft. The notice row is clickable without adding a Tab stop.
Stationary link clicks open HTTP(S) externally or request an authorized workspace
preview for file locations; dragging continues to select text. Pointer actions
resolve text and link targets from the presented transcript, and reject actions
whose source has changed before dispatch.

The regression suites include [state interleavings](../tests/Galatea.App.Tests/ClientArchitectureStateTests.fs),
[message admission limits](../tests/Galatea.App.Tests/ClientAdmissionTests.fs),
[effect ordering and shutdown](../tests/Galatea.App.Tests/ClientEffectsTests.fs),
[a blocked transport in the real client](../tests/Galatea.App.Tests/ClientHostTests.fs),
and [complete UI workflows](../tests/Galatea.App.Tests/ClientUxCompletionTests.fs).
These deterministic checks do not replace the real-window acceptance above.

### Shared interaction implementation and gaps

The [visual roles](client.md#visual-roles-and-shared-components) and
[status and recovery rules](client.md#status-and-recovery-feedback) now define
shared presentation and behavior across client surfaces. The first implementation
batch adds shared context, stable picker identities, retained browser state,
useful folded tool summaries, and explicit appearance preferences. The table
separates these changes from remaining implementation and acceptance work.

| area | current implementation and remaining gap |
|---|---|
| composer focus and footer density | [TerminalTheme](../src/Galatea.Tui/TerminalTheme.fs), [TerminalLayout](../src/Galatea.Tui/TerminalLayout.fs), and [TerminalClient](../src/Galatea.Tui/TerminalClient.fs) implement a borderless composer with a bold prompt and insertion cursor as focus cues. The footer allocates one context row and at most one supporting row, prioritizing recovery and essential overflow before hints. Focus does not change editor geometry; optional telemetry cannot displace essential directory information into another row. Narrow Shell layouts retain directory, sharing, and Message controls. Real-window focus and readability acceptance remains open. |
| main conversation density | [ClientPresentation](../src/Galatea.Tui/ClientPresentation.fs) removes ordinary role headings, marks user input on its first line, and projects structured parts into readable text or attachment descriptions. [TerminalPanels](../src/Galatea.Tui/TerminalPanels.fs) separates item source from explicit Diagnostics. MIME types, byte counts, digests, and raw part inventories stay in Diagnostics; literal source text and distinct identical parts remain intact. |
| selectable summaries and headings | [Transcript](../src/Galatea.Tui/Transcript.fs) assigns generated summaries their own selectable region under the item identity. Body and summary ranges remain separate across copying, reflow, and updates: a changed selected summary invalidates its selection while an unchanged body selection survives summary changes. Only the disclosure control toggles expansion; summary text supports selection. Diagnostic values use selectable readers. Generic browser labels still use control selection rather than arbitrary text selection. |
| compact target identity | [ClientChrome](../src/Galatea.Tui/ClientChrome.fs) reserves status space for the selected target, disambiguates duplicate titles, and shares that identity with fullscreen browsers. Status details expose the complete Session ID. Width and Unicode regressions cover compact layouts; real-window readability remains unqualified. |
| connection and execution feedback | Connection state is separate from execution. A disconnected status retains the target and adds last-known execution when space permits; the reachable status details render from the current snapshot, including while they remain open, and label execution as last known while disconnected. |
| stable list selection | Generic [picker rows](../src/Galatea.Tui/TerminalPanels.fs) now store object IDs rather than displayed labels. Reordering duplicate reference labels preserves the selected object and activation target. The Session list retains its existing identity-based path. |
| return from file inspection | [ClientState](../src/Galatea.Tui/ClientState.fs) retains Files and Changes query fields, selected object, expanded directories, cached results, control focus, and scroll per Session. Reopening restores that state while refreshing data. Retained search results identify the original query and distinguish a pending or failed refresh. Workdir changes invalidate browser data; late responses do not reopen a browser in another Session. |
| visible activity and bounded details | [Transcript](../src/Galatea.Tui/Transcript.fs) derives action, subject, and outcome labels from recorded data and shows tool and reasoning bodies by default. Up to 20 rendered body rows appear before a clickable expansion notice. Short results have no disclosure marker. Consecutive read/search results remain individually visible. Header layout prioritizes failed, waiting, and unknown outcomes; diagnostics remain separate. |
| compact user-command output | [Transcript](../src/Galatea.Tui/Transcript.fs) limits a folded command body to six wrapped screen rows, including omission markers. Running output shows its tail; completed output retains head and tail; successful empty output needs only its heading. Expansion and output copying retain captured text. [ClientState](../src/Galatea.Tui/ClientState.fs) stores command metadata separately from the visible body and records output boundaries for reopened shared records. Presentation limits do not change capture bounds or the model-visible command record. |
| local recovery feedback | Matched query failures can attach to the current panel or reader and preserve fields. Notices still primarily carry problem text; shared contextual recovery actions and error ownership across local and global presentation are not complete. |
| competing notices | [ClientFeedback](../src/Galatea.Tui/ClientFeedback.fs) retains unresolved conditions by operation and source, chooses a stable announcement with connection, current-action, and selected-Session priority, and keeps dismissed conditions inspectable. Routine copy/progress feedback cannot replace them; current successful retries resolve their condition, while stale results cannot clear newer failures. The legacy notice field is a cached projection, not another condition lifecycle. Contextual recovery actions across every source remain incomplete. |
| shared visual states | [TerminalTheme](../src/Galatea.Tui/TerminalTheme.fs) separates failure from waiting and unknown states. Ordinary user headings use the main foreground; active work retains restrained emphasis. Simultaneous focus, retained selection, and text-selection behavior still needs real-window acceptance. |
| appearance fallback | Palette selection uses the effective terminal color depth. Auto keeps terminal-default text and surfaces with named ANSI semantic accents when background detection is unavailable; Color Off uses default colors with non-color selection cues. Explicit high-contrast canvases and independent Unicode/Simple symbols are persisted preferences. Tests cover true color and reference indexed mappings, not customized terminal palettes or compositing. |
| fullscreen attention | Fullscreen Files and Changes now share target and connection context, with Status, Notice, and Sessions-needing-attention actions. An integration test covers reachable status details and retained query after reopening. The broader interrupted-work and cross-Session journeys still need real-window acceptance. |
| screen-reader access | No operating-system, terminal, and screen-reader combination has recorded acceptance. Keyboard and PTY tests do not establish control semantics, reading order, or usable status announcements; the [accessibility contract](client.md#appearance-and-accessibility) remains unqualified. |

The terminal refactors provide the conversation, composer, and supporting-surface
coverage below. Galatea's interaction contracts are defined in [Client](client.md);
implementation and acceptance boundaries are recorded here.

| contract | current boundary and remaining work |
|---|---|
| result-first tool details | Ordinary expansion shows the latest readable outcome. Item inspection provides source and attachment reads; explicit Diagnostics exposes Arguments, metadata, and ordered Attempt records. Nested records use the same exact-copy path as timeline records. Shell output copying excludes the shared record preamble through recorded boundaries, while source copying retains it. Binary or undecoded attachment reads currently show the latest loaded byte slice rather than an assembled attachment. These paths do not constitute a model-request viewer. |
| search inside details | Paged conversation recall searches retained history payloads. Opening a result retains the browser and reading bookmark; returning restores the previous folds and selection. Exact visible-text matches can be highlighted after navigation. Search of external content objects and precise matches that exist only in metadata or transformed tool payloads remain outside this verified path. |
| stable Markdown tail | Streams reuse safe completed layouts and keep growing tables, unresolved links, and transformable fences in the replaceable tail. [ClientState](../src/Galatea.Tui/ClientState.fs) preserves longer received text when completion supplies only a shorter preview, marks it provisional, and reads retained text through the existing single-flight loader. Confirmation replaces the same item; copying waits for confirmed source. Layout reuse does not commit model history. Cross-terminal responsiveness and human visual acceptance remain open. |
| composer completion lifetime | Slash completion dismissal is tied to its command token and survives unrelated suffix edits. Reference completion keeps the literal @ token in the composer, debounces candidate requests, and checks the query and draft version before accepting a capture. Esc preserves the draft; paste remains literal. Delayed capture cannot attach a reference to a changed draft. |
| draft and paste protection | Submission checks the editor version before clearing it, admission recovery preserves newer text, and bracketed paste inserts literal text with a composer size check. The decoder has no Codex-style timing-based paste fallback. Folded-paste editing and target-terminal fallback behavior are not implemented or qualified. |
| contextual input hints | The supporting footer row uses context-specific completion, submission, interruption, history, and return hints. Configurable client actions use effective bindings. Recovery takes that row before hints; long directories stay abbreviated in the context row; no queue/steering mode or cross-Session history is introduced. Broader per-surface hint and real-terminal acceptance remains open. |
| direction-key ownership | Completion owns Up/Down while visible. History recall requires an empty draft or an unchanged recalled value at the relevant document boundary without a selection. Editor movement preserves a preferred display column across short rows and reaches document start/end from the first/last visual row. Empty-composer Left opens Sessions only when no reference, selection, shell mode, or completion owns the input. |
| fullscreen Session overview | Sessions and conversation search use the full terminal. Sessions defaults to roots with explicit child disclosure; Enter and Right open the selected Session. Filters, object identity, and browser focus survive utility inspection. The selected-Session detail region uses retained metadata and does not issue a model request. |
| browsing and reading surfaces | Sessions, search, Files, and Changes are fullscreen browsers. Help, Status, Warnings, settings, and control forms replace the work area while retaining the composer. Closing a utility or Settings restores its actual source page and focus; an explicit conversation destination remains distinct. |
| short choices and local edits | Short menus are anchored above the input area. Rename is local to the conversation. The model menu separates the current model/effort from a candidate and requires Apply; defaults and connection setup remain in Settings. Existing backend acceptance and failure semantics govern effective values. |
| Session recognition and refresh | Session rows order from the accepted page rather than reordering on live activity updates. Live metadata updates labels while selection remains attached to identity. Child disclosure and unavailable selection are explicit. Real-window acceptance of very large Session families remains open. |
| attention and confirmation | Questions remain ordinary replies and answers ordinary messages. The revised design retains this protocol and the tool authority contract; no structured question queue or suspended approval Call is added. Recorded waiting reasons, preserved drafts during source inspection, and removal of stale Call resolution controls have deterministic coverage. Real-window cross-client journeys remain unqualified. |
| settings preview and scope | Interface controls edit an unapplied draft with a labelled appearance preview. The preview shows optional status-field order, current values and selected text; Color Off labels appearance inactive. Apply updates effective preferences and starts asynchronous persistence; Discard restores the effective values, and Restore defaults only prepares a draft. Save failure remains distinct from effective local preferences. Model and effort candidates remain separate from effective bindings. |
| utility readers and long choices | Utility readers retain scroll state and provide Back without dismissing conditions. Hide notice only suppresses the announcement. Help uses effective configured keys. Long choices keep an explicit inspection path; cross-terminal keyboard and pointer usability remains unqualified. |
| interface symbols | The local Unicode/Simple preference reaches generic controls and transcript layout before measuring. Borders, disclosure/selection markers, transcript separators, table decoration, and truncation use their selected vocabulary. Some preference labels, reference hints, and notices still use generated Unicode punctuation. Source text and copied content remain unchanged; real-terminal glyph width and font fallback still require acceptance. |
| text layout and truncation | Generic wrapping and truncation preserve graphemes and measure terminal cells. Chinese prose avoids leading closing punctuation or trailing opening punctuation when the available width permits. Admission-retry summaries use the same cell-aware clipping as other chrome. CJK, combining, emoji, and ambiguous-width behavior in real terminals remains unqualified. |
| complete user journeys | Per-Session drafts, admission recovery, browser return state, input-boundary navigation, and explicit setting application have deterministic regression coverage. Local command execution identifies its directory and retains the active view. Real-window setup, IME, cross-client recovery, and interruption journeys remain acceptance work; no automatic resend is introduced. |
| copying feedback and scope | Accepted native clipboard work announces Copying before its success or failure. Exact record copying includes nested diagnostic records. The item menu can copy the code block at the source cursor without fences or navigation. Busy clipboard refusal and operation ownership remain explicit; OSC 52 delivery is not implemented. |

The [waiting feedback](client.md#waiting-and-immediate-feedback),
[contextual key hints](client.md#contextual-key-hints), and
[content completeness](client.md#content-provenance-and-completeness) rules also
need cross-surface qualification. Pending operations, retained reference preview
labels, and full-content copy checks already exist; they do not establish that
every view follows the shared presentation and timing rules. The optional local
host probe (`eval/tui-acceptance.fsx`) measures the selected
build and workload. Regression budgets and real-terminal
[responsiveness acceptance](client.md#responsiveness-and-terminal-acceptance)
remain open; measurements do not qualify a different environment.

The remaining implementation work includes contextual recovery actions across
all surfaces, generic browser text copying, consistent active and retained
selections outside the transcript, and complete action hints across surfaces. Use the end-to-end journeys in
[client tests](client.md#tests) for the remaining interaction work and real-window
acceptance; the new deterministic regressions qualify only the behavior they
exercise.

### TUI control surfaces and recovery on 2026-09-28

The [client design](client.md#screen) now maps complete tasks to the conversation,
browsers, readers, and forms. The implementation adds Tools and access, complete
Status, Goal and Budget views, attention filtering, and source navigation.
Codex comparisons inform interaction choices without changing Galatea's execution
or authority model.

| area | implemented behavior |
|---|---|
| Status | Full identity, connection, execution, model/effort, context estimate, root budget, goal, Calls, authority, and warnings remain available independently of optional footer fields. Source actions open the relevant view and Back restores each preceding page. Disconnected facts are labelled as last known. |
| Goal and budget | Goal opens in read mode with revision, reason, checks, deadline, evidence and waiting references. Explicit editing preserves the complete definition; a changed revision requires review before submission. Budget shows the authoritative root owner, total, charges and remaining tokens. Children link to the root; changes submit a new nonnegative total under the backend's increase-only rule. |
| Tools and access | `settings capabilities` reads the activated host catalog and Session binding without model requests, tool execution, Skill loading or MCP connections. The searchable, paged view separates selection, availability and activation from the declarations offered to a model request. Availability and binding changes invalidate paging cursors. Sources are sanitized and descriptions/output bounded. |
| Attention | `sessions attention_only` filters before paging and includes waiting goals, paused Sessions and blocked Calls. Ended Sessions qualify only for unresolved blocked Calls when included. Source actions inspect goals, status or blocked Calls; resolution retains evidence drafts and rechecks current state. Cross-Session Back restores the original browser and filters. |
| Footer and activity | A non-color attention count has reserved space and an action, including at 40 columns. Long directories shorten around the basename while full paths remain in Status. Active submission says Send to next request (Send later when narrow). Observed elapsed time uses a monotonic local clock and does not imply progress. |
| Admission recovery | An untouched submitted editor restores its cursor, selection, undo state and references. Newer text or reference-only drafts remain separate from recovered messages, which have explicit Restore and Copy actions in Warnings. An uncertain admission keeps its original request identity; offline retry names its reconnection prerequisite. |

Capability availability uses each adapter's existing boolean check; adapters do
not supply detailed failure reasons. MCP entries describe startup activation,
not current network health. Attention counts describe received snapshots; the
backend filter supplies the accessible matching list. Goal revision review is a
client safeguard, not a new wire-level compare-and-swap guarantee.

The solution graph build and full suites pass: Core 13, Runtime 116, App 441,
and Terminal 94 tests. Formatting and the configured analyzer error gates pass;
advisory analyzer warnings remain. The evaluation runner checks also pass.
Deterministic tests cover capability authority, bounds and cursor invalidation,
root budget projection, waiting attention, full goal edits, draft recovery,
nested and cross-Session return, and narrow rendered footer actions. The live
host probe uses a scripted local backend with 1,000 messages, 100-row tail
excerpts, five terminal sizes, and 60 samples for streaming and input. It passes
streaming, Unicode draft preservation, Settings Apply and Color Off. These
checks do not qualify a real provider or establish human usability: real-window,
IME, operating-system clipboard and screen-reader acceptance remains open.

### TUI alignment follow-up on 2026-09-29

The follow-up closes five concrete gaps found in the control-surface audit:

- Restoring a recovered message retains the complete newer editor and references.
  Return to newer draft restores its cursor, selection and undo history while
  keeping edits to the recovered message. A late admission receipt updates the
  retained recovery and prevents a duplicate Restore action.
- Opening a retained ended Session requests its exact metadata through `sessions`
  with `session_id` and `include_ended`. Status, Goal, Budget and Tools show
  loading or unavailable states with refresh when metadata is missing. The client
  does not substitute its own directory, and a newer live Session notification
  supersedes an outstanding metadata response or failure.
- Edit access opens the current Session's binding scope even when Settings was
  previously showing Defaults.
- Returning from Attention restores the browser query, filters, selected Session
  identity and scroll position.
- A disconnected composer offers Reconnect and identifies the locally retained
  draft. It does not advertise an unavailable Send or interrupt action.

Settings also previews selection, optional field order and current status values,
and explains the effect of Color Off before Apply. The expanded preview exposed
missing wheel support in the shared scrolling container. Forms now retain a
manual scroll offset across redraws while keyboard focus changes reveal the
newly selected control. Scroll content is laid out before viewport clipping so
controls initially below the screen can be revealed without covering the footer.

Validation passes the solution graph build, Core 13, Runtime 117, App 453 and
Terminal 95 tests. The App suite includes the real PTY Settings workflow; the
Terminal regression covers wheel scrolling, redraw retention, offscreen focus
navigation and viewport clipping. Formatting, configured analyzer error gates
and evaluation runner checks pass; advisory analyzer warnings remain. These
fixtures do not qualify real-window IME, system clipboard or screen-reader use.

### Composer and status hierarchy on 2026-09-29

The input surface reserves one blank row between its editable text and status
at heights of twelve rows or more. Smaller windows reclaim the row. The footer
remains anchored, and focus changes do not alter input geometry. The local Codex
composer's vertical spacing and separate status/hint regions informed this
separation; Galatea retains its own Session and authority information.

Status renders semantic spans instead of tinting the entire line: Session
identity and optional model/usage fields use accent color, directory and
separators stay secondary, and execution or connection conditions use their
activity, attention or error role. The same spans render in fullscreen browsers
and the Settings preview. Auto without a reported background now uses terminal
ANSI cyan, yellow and red for semantic roles while preserving the host's canvas
and ordinary foreground. Color Off still removes all application colors.

The solution graph build and all 455 App tests pass, including real PTY
workflows, 80×24 and 40×12 spacing checks, unknown-background status colors,
and Color Off rendering. Formatting and configured analyzer error gates pass;
advisory analyzer warnings remain. Human acceptance in the user's terminal,
custom palette and font remains separate from this automated coverage.

### Compact default footer on 2026-09-29

The composer has symmetric top and bottom padding at ordinary terminal heights,
and a short `Message Galatea` placeholder. Idle conversations no longer reserve
an extra row for routine keyboard hints. Notices, reconnection, active execution,
Shell mode and active forms or menus can use one contextual supporting row.

The default status fields are model, reasoning and estimated context percentage.
The row also identifies the actual working directory, Git branch when available,
and Session. It preserves complete configured model identifiers when they fit
and uses an omission marker for clipping, never a model nickname. Existing saved
field choices remain intact. Budget and token totals stay optional. Ordinary
execution activity is shown in the conversation and only supplements status when
the conversation activity is not visible.

Git metadata uses a bounded asynchronous read on the terminal host, refreshed
when the selected Session or directory changes and every ten seconds. It handles
unborn branches, linked worktrees and detached HEAD; failures omit the optional
metadata. Correlated results cannot overwrite another directory's branch.

Terminal startup resets the pending redraw flag with its message queue. A
refresh requested before the event loop starts can no longer prevent later
configuration, connection and conversation updates from appearing.

The solution graph build, formatting check and configured Tui/Terminal analyzer
error gates pass. All 96 Terminal tests pass, including the startup redraw
regression. The final full App run passed 463 of 464 tests; the remaining
interaction test clicked before a resized frame had been drawn. After changing
that test to wait for the rendered status position, its complete interaction
workflow passed in a targeted rerun. The other App tests were not rerun after
that test-only change. Coverage includes real PTY workflows, narrow layouts,
semantic colors, Git worktrees and stale branch results. Human visual acceptance
in the user's terminal remains separate from automated coverage.

### Stable footer geometry on 2026-09-29

At twelve or more terminal rows, the footer keeps a context row and a supporting
row. Idle `/ commands` guidance, contextual actions and notices share that
supporting row, so their arrival or dismissal does not move the input or status.
A blank outer-margin row below the supporting row keeps the footer off the
terminal edge. Together with the three-row single-line input, normal footer
height is six rows. Shorter windows reclaim the margin and idle supporting row.

The input keeps its three-row footprint for a single line of text. With a known
background, its outer rows are blank padding on the shaded surface. When the
background is unknown or color is Off, thin horizontal rules occupy those same
rows; simple-symbol mode uses ASCII hyphens. There are no side borders, and
appearance or focus changes do not change geometry.

The solution graph build, formatting check and configured Tui analyzer error
gates pass. All 464 App tests pass in one full run, including real PTY workflows,
80-column and 40-column layouts, the final blank outer-margin row, stable footer positions through notice changes,
known-background padding, unknown-background rules and Color Off rendering.
These automated checks do not replace human visual acceptance in the terminal.

### TUI simplification audit on 2026-09-29

Message refusal handling shares its recovery and submitted-state cleanup while
preserving the distinction between user drafts and context-only shell sharing.
Two obsolete private draft/reference restoration paths and an unused transcript
layout wrapper have been removed after repository-wide reference checks.

Panel editors reuse the same draft-key calculation as their stored values.
Reference search reads the panel's current state directly, without an ignored
state argument. Unused element wrappers and TerminalClient forwarding aliases
have been removed; presentation tests call their owning module directly.

Saved navigation pages refresh only for correlated query results or problems.
Ordinary editing events no longer rebuild those histories. State-changing input
handlers rely on the shared commit boundary to request redraws; the activity
clock and focus-only interaction retain their own redraw requests.

The audit reduced Tui source by 80 lines. All 24 F# source files remain in the
project's compilation list. The solution graph build, formatting and configured
Tui analyzer error gates pass, along with all 464 App tests in a full run,
including admission recovery, saved-page navigation and real PTY workflows.

### TUI structural simplification on 2026-09-29

Interface preferences now render through `TerminalPanels`, alongside the other
Settings forms. Panel controls read effective preferences from the current
snapshot and own their editing and dismissal bindings. TerminalClient supplies
terminal capabilities and whether preferences can be persisted; it no longer
implements the preference form or provides separate preference and editor-binding
callbacks. Preference key editing does not update composer completion or input
history. The existing controls, preview, Apply/Discard behavior and footer
geometry remain unchanged.

Each pending message now has one submitted-draft record containing its captured
references, optional editor snapshot and recovery-presentation status. Submission,
disconnection and admission results update this record together. Unknown
admission retains it for explicit retry and late receipts; refused or unsent
messages release it after recovery. Context-only shell shares do not create
message-draft recovery state. The unused preserved-draft set has been removed.
If an operator restores an uncertain message and later returns to newer input,
a late rejection now stays marked as refused in the retained recovery record.

The solution graph build, formatting and configured Tui analyzer error gates
pass. All 466 App tests pass in a full run, including direct preference-panel
editing, repeated disconnection, late admission results, existing footer layouts
and real Linux PTY workflows. These checks do not establish human terminal or
Windows-host acceptance.

### Transcript visual hierarchy

The first footer row now distinguishes its fields and states through color
without bold, including attention counts and critical context usage. Color Off
keeps ordinary text weight and explicit labels.
The solution graph build, formatting, configured Tui analyzer error gates, and
21 focused status and rendered-color tests pass.

Output titles no longer display the internal `streaming` badge. Streaming
entries remain active; interruption, failure, and waiting labels remain visible.
The solution graph build, formatting and configured Tui analyzer error gates
pass, along with all 77 transcript tests.

The supporting footer row advertises Sessions navigation on Left when the message
composer is empty, input history on Up when available, and slash commands.
During execution, Interrupt takes priority alongside the applicable Sessions or
send hint. Recovery actions and notices retain priority. Routine clearing, exit,
and newline hints and the observed-duration counter have been removed,
along with the counter's per-second repaint timer.
A rendered interaction regression verifies notification priority and switching
between an empty draft, a pending draft, and idle discovery. Status fields now
separate identity, model, reasoning, and usage colors; estimated context uses
attention at a displayed 80% and error color at 95%, without changing execution
state. The solution graph build, formatting, and configured Tui analyzer error
gates pass. All 510 App tests pass, including the Sessions shortcut journey,
input-history discovery, color thresholds, and Color Off behavior.

Conversation headings, strong prose, and tool actions now use the accent color
as well as bold. Failure and attention states keep their semantic colors, and
reasoning remains secondary. Historical user messages share the composer's
surface and vertical padding, with aligned continuation text. Unknown terminal
backgrounds and Color Off use horizontal rules as the composer does.
Read results omit a retained attachment prompt only when structured identity
and completeness establish that the returned range's entire text is already displayed.

Read entries now separate the conversation projection from Diagnostics. Normal
headers show the file path, and bodies show literal content without byte ranges
or generated text headings. Partial reads, preview limits, empty files, unavailable
text, and failures retain readable notices. Diagnostics still exposes the exact
read range and recorded metadata.

The Jump to latest action is centered in its navigation row and uses the theme's
accent color with bold text. It retains ordinary button focus, hover, click,
and keyboard activation. The supporting footer row remains contextual hints or
notices; the final empty row is an outer margin.
The rendered interaction regression checks centering, color, emphasis, and
returning to the latest output.

Assistant replies have a leading bullet and aligned continuation rows. Tool
and reasoning headers are secondary entries indented two columns without a
generic speaker bullet. Tool headers emphasize the action and state; actions use
the accent color while states retain activity, attention, or failure colors. Targets and outcomes use
ordinary type. Reasoning keeps an unbolded label and a muted, indented body.
Tool results use an indented branch marker and aligned body. Expansion notices
count hidden rendered rows in the loaded body, without implying completeness.
A blank row separates entries, including consecutive reasoning and tool entries.
Generic reader text and source files retain their existing treatment. The duplicate tool Output
heading has been removed; state remains in the action header.

Prefixes are display decoration with no source offsets, so copying retains
original text. Wrapping reserves their width, and incremental rendering applies
them after the cached body layout. Default visibility and the 20-row preview
limit remain in effect.

The solution graph build, formatting check, and configured Tui analyzer error
gates pass. All 510 App tests pass. Coverage includes mixed roles at 40 and 80
columns, colored emphasis with status precedence, user surfaces and padding,
Color Off boundaries, Simple symbols, inset disclosure hit targets,
counted expansion notices, source-only copying, streamed assistant
continuations, and navigation past decorative blank rows. Read tests cover
literal content, partial ranges, truncated or unavailable previews, empty files,
retained problems, duplicate references, and unchanged diagnostic metadata. Rendered text
previews and headless interaction tests do not establish human visual acceptance.

### Default-visible model output

Tool and provider reasoning entries now show their readable bodies by default.
The display limit is 20 rendered body rows per entry, after wrapping; longer
entries retain the first 20 rows and a clickable expansion notice. Explicit
expansion shows the full loaded body, and closing it restores the preview.
Assistant replies remain complete. Backend previews still identify unavailable
or unloaded content and use the existing retained-content loading path.

Automatic read/search grouping and the reasoning-collapse preference have been
removed. Old preference files accept and ignore that retired key. The layout
cache retains full geometry for incremental streaming; presentation applies the
row limit afterwards. Selection copies only displayed ranges, and loading or
expanding does not silently grow an existing selection.

The solution graph build, formatting check, and configured Tui analyzer error
gates pass. All 496 App tests pass, including default projection, the 20/21-row
boundary, incremental streaming across that boundary, preview-only selection,
and pointer expansion. These automated checks do not establish human terminal
or visual acceptance.

### Focused interaction simplification

Right-click copies an existing transcript or reader selection without opening a menu,
including with automatic copy disabled. Confirmed success clears the original
selection without moving the reading position. Automatic copy and failed copy
retain it; a late confirmation cannot clear a new selection. Reducer and
host-level clipboard regressions cover completion. With no selection it still
opens the pointed item's actions. Selection menus contain Copy selection and
Add to message; message menus offer one source-copy action, optional code copy
or disclosure, and Details. Content previews, attachments and record diagnostics
are confined to Details. The duplicate Markdown menu entry and its stored
context copy have been removed. `/copy` continues to copy the last completed
reply directly.

Sessions show a bounded excerpt in the selected row's detail region using
already available preview text. Short screens hide secondary details to retain
list space. Empty lists distinguish loading, query failure, and no matches;
this does not add caching of earlier search results.

The client and backend share the existing 65,536-byte UTF-8 message-text limit.
The client checks the final draft before sending and keeps its text, editor
history and references on refusal. Paste remains literal and editable. Empty
composer Ctrl+C/Ctrl+D opens Warnings when recovered or retained newer drafts
contain unsaved content. Empty snapshots and accepted messages do not prevent
exit; explicit `/quit` remains available.

The solution graph build, formatting check, and configured Tui analyzer error
gates pass. All 494 App tests pass, including 14 added regressions for explicit
selection copying and success/failure completion, compact item actions and exact reads, Session excerpts and
empty states, UTF-8 submission limits, and recovered-draft exit behavior. The
existing Linux PTY journeys also pass. A panel-test event collector now uses a
thread-safe queue to avoid racing UI writes during assertions. These results
establish automated behavior, not human terminal or clipboard acceptance.

### Terminal rendering

On 2026-09-29, conversation presentation stopped sorting already displayed live
entries by record sequence and ID. Each conversation retains its display order;
new live entries append, and deltas, reply receipts and retained confirmation
update the same entry in place. Admission replaces a pending message's ID in
its existing position. Historical pages insert unseen records without moving
existing entries, with reasoning before the answer for a cold-loaded Attempt.
Each entry now carries its merge source: local content, reply delivery parts,
or a retained record position. Live fragments no longer use a placeholder
position. Reply parts belong to their entry instead of a global lookup table;
retained entries reject late reply receipts and deltas without a separate
confirmation set. Only positions from recorded versions of the same entry are
compared. Historical pages merge their item map once before placing unseen
entries, and `/copy` finds the latest completed answer in display order.

Confirmation preserves exact fields already read from the same record, while a
new tool Attempt replaces the old Attempt's content. In-flight text reads remain
tied to their source record, so an older Attempt's response cannot overwrite or
block a newer Attempt's read. Admission reconciles
pending and retained IDs even when history arrives first, including shared
shell output. The local Responses simulator still shows separate reasoning
entries for its two model Attempts.

The solution graph build, formatting and configured Tui analyzer error gates
pass, with all 480 App tests passing in a full run. Projection and reducer tests
cover both live reasoning/text arrival orders, successive model Attempts around
a tool, cold and paged history, duplicate and late events, exact-field
preservation, admission after history, and old record reads arriving during a
new Attempt's copy. Existing Linux PTY workflows also pass; this is automated
validation rather than human terminal acceptance.

`Galatea.Tui` now uses [Galatea.Terminal](../src/Galatea.Terminal/README.md)
for terminal input and output, layout, focus, and text editing; Hex1b is no
longer a project dependency. Tui builds the conversation, composer, and panels
on Terminal elements. Terminal owns the cell grid, grapheme-width rule,
incremental frame output, terminal device, input decoder, editor, and UI event
loop. The [rendering contract](client.md#rendering) remains the client-facing
behavior specification.

Editor text, cursor, selection and undo history, completion selection, reading
anchors, focus, panel fields, paging, and loaded file/diff data live in immutable
client snapshots. Event handling replaces these values before drawing; accepted
query responses update their original request's conversation. Request identities
use a client namespace created at initialization and a sequence allocated by the
pure update function, so replaying a transition emits the same request.

Views derive elements and transcript layouts from snapshots. Terminal layout
preparation returns interaction state explicitly; cell drawing does not change
editor, list, scroll, focus, or reader state. Transcript updates use temporary
working objects internally, but expose immutable replacements to their owner.

Markdig block and inline source ranges drive transcript layout and selection.
Transcript cells carry inline emphasis, code, and link styles. Known code
languages receive lexical highlighting; unified diffs use added, removed, hunk,
and metadata colors. Pipe tables are laid out as aligned cells. The highlighter
is a lightweight tokenizer rather than a language parser, so unsupported or
unusual syntax may appear uncolored. Text and local-file links keep their client
actions. Clicking a file link requests a workspace preview; pointer movement or
a changed link target between press and release prevents activation.

Expanded tool details retain structured Call and Attempt records separately from
the transcript projection. Known file, search, patch, and shell payloads are
rendered for reading, including partial-output and failure markers. Literal
content uses fenced blocks; unsupported payloads fall back to formatted raw data.
The item menu copies readable text or Markdown and offers raw-preview copying.
A newer Call invalidates stale detail records without overwriting retained source.
A Linux PTY simulator check verifies expanded file text and a useful byte-range
summary without escaped JSON or content hashes in the normal detail view.

Completed entries reuse their layout. Append-only streams retain rows before a
stable root-block boundary and reparse the remaining text. Closed fences and
resolved references can remain in the stable prefix; a new reference definition
can move the boundary back to an affected block. A stream with no stable prefix,
such as one open paragraph or fence starting at offset zero, reparses the entire
entry. Colors are applied when drawing, so a theme change does not invalidate
text layout or selection offsets.

The terminal host queries startup foreground and background colors, enhanced
keyboard flags, the original cursor, alternate-screen, mouse, paste, focus and
synchronized-output modes, and terminal identity. It restores reported original
modes when leaving or handing the terminal to a child process. For terminals
without mode reports it also uses private mode save/restore; if both facilities
are unsupported, only conventional shell cleanup defaults are available and
preservation of pre-existing modes remains unqualified. It enables
enhanced keyboard reporting when supported, except in the known VS Code under
WSL dead-key case. Color depth is inferred from environment variables and
terminal identity rather than queried directly. When mode 2031 is supported,
color-scheme notifications trigger fresh foreground/background queries and a
full redraw. Unsupported terminals retain their startup colors. The focused editor
returns its insertion-point cursor to the terminal, but actual IME composition
behavior remains unqualified.

Frame replay, the in-memory terminal, and Linux PTY checks exercise the new
stack. Startup, focus, scrolling, resizing during streaming, IME behavior,
clipboard usability, and color handling still need human acceptance in real
Windows Terminal and other supported terminal windows. Synthetic screenshots
and headless or PTY checks do not establish that acceptance.

Transcript hit testing distinguishes generated summary positions from body
source positions. Summary drags select their own text rather than mapping to
body offset zero. Selection saves separate per-item summary and body ranges;
plain-text copy, Markdown copy, highlighting, and reading bookmarks share those
ranges. Generated summaries retain their display provenance when attached.
Appending to an intermediate message or
inserting a message does not enlarge an existing selection. Appended code points
may complete the final selected grapheme without selecting the next character.
Rewriting or removing selected source invalidates the selection.

A follow-up interaction audit corrected cross-line selection direction,
right-click targeting, literal tab copying, empty Markdown heading spans, and
synthetic spacer hit testing. Replacing or removing selected intermediate
messages clears the selection; restoring a reading bookmark checks the saved
selected source before restoring it. Pointer callbacks cannot overwrite a newer
editor snapshot or reach an owner outside the active modal scope. Startup
capability probing preserves posted actions and input in order. Independent
directory expansions retain their own request identities and paging cursors;
superseded requests and replies from closed panels or old working directories
cannot replace current results. Test teardown now reports unexpected UI task
failures instead of swallowing them.

History loading records the active request identity separately from the latest
requested jump. A jump made during loading runs after the current request
succeeds or fails; a newer jump replaces it. Replies from superseded requests or
previous Session bindings cannot update history. Pointer capture holds its drag,
click, and owner together, and startup messages use the normal event handler.

The solution graph build, formatting, and full regression suites pass as recorded
under [Verification](#verification), including multi-update selection invalidation
and queued history jumps. A Linux PTY check against the
local simulator passes dragging the final Reasoning header, expanding its text,
and exiting cleanly. This does not replace the human terminal acceptance above.

The optional local Responses simulator (`eval/Galatea.Eval`)
exercises the real adapter, Runtime, and file tool with authored reasoning
summaries, native function calls, tool-result replay, and a final response. It
saves actual request bodies and synthetic SSE responses for inspection. Any
message triggers the sample scenario; another message in the same Session or
a new Session after `/clear` can trigger it again. The fixture derives its
response from the current request rather than a process-wide scenario counter,
and each response and tool call has a distinct identity. The
optional `--output` names a persistent root for its workspace, store, and
interface preferences. Restarting refreshes the local provider endpoint; saved
conversations remain available through `/sessions`. A root lock prevents two
simulators from changing the same data. Each launch saves separate wire artifacts
and logs in a new run directory; existing artifacts are preserved. A temporary
data link keeps Unix socket paths short even under long output roots, and startup
checks that the socket accepts connections rather than trusting a stale file.
Failed runs retain an `error.log`.
Each successful headless run verifies three scenarios through one backend:
arbitrary Chinese input, another input in the same Session, and another Session.
Repeated runs reuse the saved Sessions with new request and provider item IDs.
All three must deliver reasoning, a tool-result replay, and a final reply, with
six model requests in total. This regression passed along with the solution
graph build and formatting checks.
Its fixed scenario does not establish real Luna behavior or provider compatibility.
The directory regression script verifies retained Session identities, replayed
history, workspace edits and interface preferences across restart. It also
verifies same-root lock exclusion, concurrent independent roots, default paths,
failure logs, and preservation of existing files. A Linux PTY check restarted
the simulator, reopened the saved conversation through `/sessions`, recalled an
input with Up, and completed another reasoning and tool scenario before quitting.

## Deployment limits

Isolated delegation copies files; it is not a process sandbox and does not merge
changes back automatically. It withholds the whole-workspace Docker shell
because that adapter cannot enforce the copy's narrower scope. Media adapters
send native images; audio remains a retained reference. Web and desktop clients
are not implemented.
