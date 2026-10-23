# Implementation status

This page records current implementation, verification evidence, and remaining gaps.
[Architecture](../ARCHITECTURE.md) and the subsystem documents define the contracts.
Git history records earlier changes.

## Implemented scope

| area | current implementation | contract |
|---|---|---|
| execution | Session, Input, Call, and Attempt records; concurrent tools; cancellation, recovery, committed root replies, and durable child delivery | [Architecture](../ARCHITECTURE.md) |
| persistence | SQLite admission and result transactions, retained requests and content, bounded history, and paused backup restore | [Storage and backup](layout-and-config.md#store-and-backup) |
| scheduling | One owner coordinates recovery, dispatch, result commits, and shutdown; independent Sessions prepare instruction and notes files asynchronously | [Calls](../ARCHITECTURE.md#calls) |
| resource control | Root budgets shared with children, unknown-usage reservations, model and tool capacity, deadlines, retry limits, and bounded goal continuation allowances | [Budgets and limits](../ARCHITECTURE.md#budgets-and-limits) |
| context | Native history, recorded goal and notes presentations, compaction, recall, retention, and conservative token estimates | [Context and memory](memory.md) |
| providers | Responses, Messages, Chat Completions, and Codex HTTP/WebSocket adapters; native replay, visible reasoning, streaming, usage, images, and context-limit recovery | [Provider boundary](providers.md) |
| tools | Scoped files, version-checked patches, Docker Sandbox shell, installed Skills and supported plugin components, MCP, discovery, recall, timers, and configured checks | [Tool interface](tool-interface.md) |
| delegation and goals | Child Sessions, shared workspaces, steering, deferred reports, native goal decisions, bounded continuation, and evidence-bound reviews | [Delegation](subagents.md) |
| clients | One shared backend per store, automatic startup and idle exit, local HTTP requests and NDJSON events, script relay, and the Protocol/Terminal-based TUI | [Protocol](client.md), [terminal interactions](terminal-client.md) |
| configuration | User configuration and data in the selected application directory; workspace model and reasoning defaults for new local Sessions | [Layout and configuration](layout-and-config.md) |

The store saves typed check results separately from ordinary content.
Runtime compares the actual SQL schema before writing application data and decodes persisted records with the current types when reading them.
It does not migrate or reset incompatible data.
Store metadata, backup manifests, shell records, and local search cursors have no separately maintained format numbers.
Adapter identities retain tool-name, input-schema, and configuration checks without manually numbered prefixes.
Tool descriptions remain in request context but do not affect execution fingerprints.
Goal revisions, editor revisions, content digests, and external protocol versions still enforce their existing contracts.

Model requests share immutable prefixes, tool declarations, conversation entries, and native envelopes.
Reconstruction batches each request's context ancestry into one query and verifies each stored digest.
Explicit store codecs replace the transaction-aware JSON converter.
Recovery, history queries, and recall byte ranges retain the same reconstructed request.
Retention counts shared payloads and removes entries after their last retained owner.

The host scheduler waits for committed changes, worker completion, or the nearest scheduled transition.
Timer and command results keep their successful outcome when their content exceeds presentation limits.
Ledger failures inside adapters and client admission propagate to host shutdown.
Command checks and durable shell observations preserve this failure boundary instead of reporting ledger failures as uncertain command outcomes.
HTTP request failures signal the host before transport cleanup, so active requests cannot delay scheduler cancellation.
Expected transaction rejections use a dedicated exception. Unexpected logic exceptions remain fatal store failures.
App no longer has access to Runtime transaction internals.
Check verdicts and versions remain typed through execution, persistence, recovery, and client presentation.
Operator recovery carries structured check evidence through the client protocol. Displayed receipts are not parsed back into execution evidence.

Ordinary root text publishes directly from a committed model result, without a reply Call or Attempt.
Oversized-input refusals publish committed control records with their Session, Input identity, and position, without reply Calls.
Clients merge these notices with history and restore them after reconnection.
Child delivery retains its durable execution path, including waiting notices.
Root goal state uses Session snapshots without delivery Calls, Attempts, or a reply callback.
Context pauses publish committed control records. Other runtime diagnostics preserve their Session identity through client feedback.
The scheduler retains returned results after commit failures, without repeating adapter I/O.
Queries include newly admitted database work and do not require scheduler ownership.
Scheduling and the context display reuse the estimate calculated during request preparation.
It does not read instruction files or estimate newly pending input for each query.

Ended Sessions release context protection during retention; pending effects and delivery dependencies remain protected.
The running scheduler continues bounded payload cleanup and reports budgets blocked by protected history, including on client connection.
Online cleanup preserves unadmitted client captures; content collection remains a startup and shutdown operation.
Deadline checks share one calculation across claiming, execution, delegation, and review.
Timer due times and goal deadlines share strict UTC parsing.
Tool discovery and automatic publication share count and byte limits.
Range reads reuse one verified content object up to 64 MiB per Store, with file-metadata checks and copied output ranges.
Protocol validates retained byte slices once; client state checks request ownership, and views use typed slices.
Text search stops at the hit limit. File previews align UTF-8 boundaries and report the actual range for capture.
MCP availability uses Session identity and permits only root Sessions.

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

### Shared communication and script interface

TUI and `open` share [App communication](../src/Galatea.App/Connection.fs) through local HTTP JSON requests and NDJSON events.
The backend publishes its endpoint and per-instance access key in private `backend.json` after recovery and listener startup.
Only the store owner publishes or removes discovery.
Clients validate ownership, permissions, and the loopback address before sending credentials.

All user requests use the fixed `operator`/`local` source.
The host rejects stores with other Session sources before recovery and transport creation.
Parent, child, Call, and Runtime sources retain their original attribution.
Clients supply explicit directories for new Sessions and preserve request content for redelivery.
The TUI receives a Protocol interface; App owns discovery, startup, HTTP, and script input.
Protocol supplies typed request operations and shared request construction.
Control requests, rename, and fixed history reads use typed payloads. Other operation payloads remain JSON values.
Fixed operation types reach backend handlers directly. HTTP request handling and initial event snapshots use separate callbacks.
One request boundary converts handler failures into correlated problem responses.
Client history reads share Session validation, content authorization, and record decoding.
Response sizing trims captured pages without another database query. Anchored first pages retain the requested position.
Protocol owns response matching and the 1 MiB object limit.
Clients encode outgoing requests once. Tui preserves pending state when a response has the wrong type.
Tui renders typed history parts directly and keeps content-read positions in pending requests.
Content responses match the current record and digest. Failed text reads retire the matching copy action.
Transitions update feedback directly; notices are display projections.
Response validation failures survive routine progress and remain attached to their originating request and Session.
Capture and content-read feedback distinguishes source objects. Local validation has action-specific ownership.
Pending requests own supersession for feedback, metadata, capabilities, and draft defaults.
These paths no longer synchronize separate current-request tables.
Metadata views and notices share one failure condition. An accepted Session snapshot resolves it.
History reads reuse content conversion when selecting ordinary or detailed entries.
The HTTP idle monitor runs only when automatic exit is enabled.
Stdio backend and virtual-terminal fixtures reside in test code.
`open` writes responses and events as JSONL and waits for pending responses at EOF.

Subscription registration, initial snapshots, and live events share one publication lock.
Queries and events carry versioned Session snapshots.
The terminal refreshes cached Sessions after reconnection, including ended Sessions, and marks interrupted provisional output as incomplete.
HTTP streams use keepalive lines and bounded writes.
Separate request and stream limits preserve request capacity during streaming.
Idle exit counts active requests and streams alongside pending execution.

Discovery permission tests run on Linux.
Windows and macOS discovery paths still require execution on those platforms.
Transport latency and resource use have no recorded benchmark.

### Terminal interaction

[ClientTransition](../src/Galatea.Tui/ClientTransition.fs) combines pure state, navigation, and presentation changes.
Effects control connections, processes, clipboard operations, and preference writes.
Terminal input and backend notifications enter one serialized host update path.
Rendering does not change the client snapshot.

Conversation merging, request ownership, and retained-read transitions have separate modules operating on the shared `ClientSnapshot`.
Displayed notices derive directly from feedback. Output previews and copying share strict command-output boundaries.

Composer edits, history navigation, submission, and reference-search decisions run through the pure transition.
Reference-search timers report captured editor revisions; stale results cannot start requests.
Search reveal, return, reference entry, and dismissal are state actions. The host cannot replace the complete interaction state.
Each panel or reader owns its Git diff identity and accumulated bytes.
List responses use their saved request cursors to update accumulated rows once.
Return navigation does not replay a page. Covered panels retain their response ownership.
Workspace page and capture validation precedes state changes, including saved navigation state.
Semantic focus selection uses the shared navigation policy.
Panel and Settings return state uses one navigation stack, including covered-panel response ownership.
Control actions construct typed requests directly; the redundant control-operation enum and internal JSON decoding path have been removed.
[Galatea.Terminal](../src/Galatea.Terminal/README.md) supplies terminal primitives. The project does not depend on Hex1b.

`ClientComposer` shares composer layout and eligibility between transitions and rendering.
`ClientBottomPane` owns contextual hints and bottom-pane composition without host resources.
Draft hints use effective send bindings. Work-area panels no longer replace composer hints when the editor owns focus.
Compact layout removes decoration before required controls and uses a control-dependent minimum height.

Automated cases cover prompt-width wrapping, focused hints, disconnected drafts, binding overrides, and row allocation.
Host journeys cover Left, Tab, and Up reassignment, Shell sharing buttons, reference-button focus, and Escape return.
Keyboard journeys also activate Reconnect and Status without losing their focused controls or drafts.
Hidden-history reconciliation retains its deferred projection regression.
Real-window ergonomics and input-method acceptance remain outstanding.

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

### Interaction limits and remaining work

The [terminal scope](terminal-client.md#scope) defines required workflows and optional extensions.
The table records current limits and remaining work within that scope.

| area | current boundary or remaining work |
|---|---|
| recovery feedback | Conditions retain operation and source identity, survive dismissal, and reject stale resolutions. Consistent ownership of local and global errors remains incomplete across surfaces. Recovery journeys still need real-terminal acceptance. |
| selection and copying | Transcript bodies, summaries, and diagnostic values have source-aware selection. Browser labels can remain controls. Consistent selection preservation across supported readers remains incomplete. |
| input hints | Composer and major actions use effective key bindings. Panel-local hints are optional. Discoverability and pending feedback for required actions still need acceptance. |
| paste | Bracketed paste remains literal and size-bounded. Ordinary key events carry no reliable paste identity. Timing-based detection and folded-paste editing are outside the required scope. |
| user shell sharing | Capture retains up to 128 KiB per stream. Sharing uses one text message with a 64 KiB limit, including its descriptive prefix. An oversized result stays local with a refusal notice. |
| content inspection | Text reads retain exact source and completeness. Binary or undecoded attachments show the latest loaded byte slice. Consistent completeness feedback across readers remains unqualified. |
| search | Backend recall matches decoded strings in retained history and surviving metadata. External content bodies and precise UI match locations remain outside verified coverage. |
| symbols and colors | Unicode/Simple symbols and color fallback are implemented. Some generated labels still contain Unicode punctuation. Contrast, glyph widths, and font fallback need acceptance in the selected terminal. |
| clipboard | Native clipboard helpers and operation ownership are implemented. Interoperability still needs a real copy-and-paste check on the selected environment. |
| accessibility | Keyboard operation has automated coverage. Real-terminal focus and readability still need acceptance. Screen-reader support requires qualification for each claimed combination. |
| complete journeys | Deterministic tests cover drafts, source inspection, browser return state, settings, interruption, and multiple clients. Setup, IME, and recovery still need real-window acceptance. |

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

Cross-platform CI fixture corrections use fully qualified paths for client workspace responses and Git effects.
Authority-scoped temporary workspaces resolve existing directory links before creation.
Windows discovery fixtures explicitly assign directory ownership to the current user.
Production path, link, and ownership checks remain enforced.
The two macOS failures pass locally with a linked temporary directory on Linux.
CI passed lint and all three platform unit jobs on 2026-10-23 at `7fb88b7`.
The Linux integration suite failed because the keyboard journey expected an unabbreviated title in the compact footer.
The same assertion could pass before the Sessions picker finished redrawing.
The journey now checks the compact Session ID and verifies the full title and ID in Status.
The corrected journey passed in a Linux container with .NET SDK `10.0.402` on 2026-10-23.
The App unit suite passed on macOS with 465 passing cases and two skipped cases.
The App test project built without warnings, and Fantomas accepted the modified test file.
CI passed all five jobs at `704937b`.

The routine dependency update regenerates the full solution lock graph, including App and test dependencies on SQLite.
Locked restore, lint, build, and unit checks passed on macOS on 2026-10-23.
Full-suite macOS validation remains incomplete because two integration fixtures assume canonical temporary paths or unabbreviated paths in narrow status rows.
Both failures reproduce with the previous dependencies.

Build, formatting, analyzers, unit, integration, and e2e checks passed on Linux on 2026-10-23 on the working tree based on `5151e02`.
Verification used .NET SDK `10.0.402` and runtime `10.0.13`.
**1002 cases passed: Core 18, Runtime 200, App 681, and Terminal 103.**
One Windows-only test was skipped on Linux.
Locked restore and dependency audits passed. NuGet dependencies remain unchanged.
The `check` target passed, including the graph build, Fantomas check, and the `unit` and `full` targets.
New regressions cover fatal command-result retention failures and strict retained-slice decoding, including preservation of previews after malformed copy responses.
Scheduler tests cover multiple retention batches, protected-budget notices, periodic retries, and preservation of unadmitted client captures.
Budget regressions cover changed usage, recovery notifications, and current state after reconnect.
Client regressions preserve dismissal during a continuing condition and remove resolved conditions from Warnings.
Client tests cover malformed output coordinates, unchanged source text, and shared output selection for display and copying.
Workspace regressions cover malformed text responses, UTF-8 boundaries, diff continuations, changed versions, and independent picker and reader content.
They also cover saved-panel failures and capture provenance from nested context menus.
List regressions cover pagination across Back, covered responses, duplicate receipts, stale cursors, changed Git versions, and normalized directory paths.
They also cover closed-picker responses and independent directory requests from covered Files panels, including requests for the same path.
Navigation regressions retire directory reads after returning to the conversation, switching Sessions, or abandoning covered panels.
They preserve covered-picker insertion ownership and reject superseded directory responses.
Binding regressions retire workspace requests and clear active and saved views, including when the user changes back to the original directory.
Response tests reject incomplete capture metadata and preserve valid whitespace filenames.
Retained-content tests reject missing, invalid, and empty media types.
Backend workspace tests validate real responses against the shared decoders and validators.

The format-number cleanup retains backup integrity, shell recovery, search pagination, and declaration-derived contract checks.
New regressions separate typed check evidence from display text and reject check outputs from ordinary tools.
They cover structured operator evidence, receipt presentation limits, fatal internal exceptions, and unchanged incompatible stores after refusal.
Control regressions preserve omitted and cleared binding fields, check evidence, redelivery, and correlated refusals.
HTTP fault injection verifies scheduler cancellation before waiting for another active request to finish.
Client recovery tests exercise rendered check controls with live snapshots and retained history after reconnect.
Search return and reference-entry tests use the shared transition without host callbacks.
Client regressions cover deterministic submission, draft preservation for disconnected or ended Sessions, stale reference-search delays, and 64-bit history offsets.

New regressions cover shared context recovery, search, range reads, retention, scheduler wakeups, adapter store failures, and result presentation limits.
Root-reply regressions cover publication after commit, cancellation, bounded text parts, numeric ordering, duplicate events, and durable model identity.
Context-refusal regressions cover publication after commit, Session ownership, duplicate events, history merging, and reconnection.
Session-diagnostic regressions preserve independent failures across wire delivery and publish context pauses from retained records.
Goal regressions restore terminal state through Session snapshots while paused, closed, or reconnected, without root delivery work.
Reply dispatch rejects Calls without a child assignment before creating an Attempt.
Typed binding regressions distinguish omitted fields, selected values, and explicit clearing through wire round trips.
Context reconstruction rejects corrupt and missing shared entries.
Navigation regressions restore deeply covered browsers after closing Settings with utility panels still open.
Tool identity tests separate description edits from name and schema changes.
One Windows-specific discovery test was skipped on Linux.
New regressions cover strict UTC parsing, timer format refusal, and tool publication count and UTF-8 byte boundaries.
This run covers shared-workspace delegation and rejection of the removed `isolated` preset option.
It also covers legacy-source startup refusal, request identity encoding, and the relocated terminal fixtures.
Client regressions cover direct Unicode request handling, typed operation decoding, and preservation of pending state after wrong-type responses.
Content-read tests cover duplicate suppression, retries after rejection, chunk progression, and late responses after disconnection.
They also cover replaced sources, out-of-order replies, and viewing text after an output-copy failure.
History tests also cover detailed and ordinary tool-result identities.
Feedback tests cover validation failures across navigation and progress, successful retries, and late response suppression.
They also cover independent capture failures, refreshed source versions, and action-specific validation recovery.
Content tests cover copied ranges, cache replacement, corruption outside the requested range, and deleted files.
File tests cover bounded search allocation, UTF-8 preview paging, exact capture ranges, and malformed UTF-8.
Provider tests cover malformed response objects and stream indexes, token-count overflow, null usage, and HTTP success with invalid response structures.
This run covers MCP authority, deadlines, retention, snapshot recovery, and the shared local HTTP implementation.
MCP HTTP regressions cover result preservation, session recovery, and reverse-response cleanup after failures and timeouts.
Attachment tests cover early size rejection, allocation bounds, text previews, and shared byte limits.
HTTP tests cover discovery, startup races, stream ordering, independent capacity, response matching, redirection refusal, disconnection, and idle exit.
Script and PTY tests cover directory handling, EOF responses, unknown admission, and terminal interaction.
Output-failure tests verify cancellation of blocked sends and preservation of the original error.
The solution graph build had no warnings or errors.
Formatting, locked restore, dependency audit, and configured analyzer error gates passed.
Advisory analyzer warnings remained.

Skill tests cover replaced directory links, invalid pagination parameters, and byte-bounded catalog pages.
Scheduler tests cover shared readiness rules, future retries, pauses, and claims before worker registration.
They also distinguish future timers from immediate work.
Recall tests cover serialized response limits, detached-page trimming, unchanged snapshots, and complete pagination.
Conversation regressions cover anchored trimming, frozen snapshots, continuation identity, and byte-bounded jump results.
Cursor regressions cover invalid Base64, malformed JSON, and invalid record shapes across all three pagination APIs.
Persisted JSON corruption remains a fatal store failure.
Retention regressions cover byte-budget stopping, shared-context ownership, preserved newer requests, and mutation bounds.
Client tests cover read-response ownership, range validation, and goal review after concurrent revisions.
They also cover superseded replies, disconnect cleanup, and metadata recovery that clears both view errors and notices.
Session status tests exercise concurrent claims and commits.
Goal regressions cover revision conflicts, clearing, cancellation, redelivery, protocol rejection, and draft preservation with state refresh.
Fault injection verifies claim rollback and scheduler exit before provider I/O.
The PTY workflow waits for loaded model choices before sending selection keys.
Native host redelivery and the PTY workflow passed in the full check.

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
Model and tool Attempts share deadline handling.
Regressions cover goal revision changes, inherited limits, cancelled reconciliation, and physical operations that outlive their Attempts.
Evidence tests use the production goal-decision query.

Completion tests cover valid evidence outside the status display limit and rejection after applicable failures, unknown results, or evidence changes.
Scheduler tests cover idle Session filtering, new input, cancellation, future timers and retries, goal continuation, and child-report maintenance.

Review tests cover rejection of guidance from the producing Session.
Recall tests search decoded text across pages and retention changes.
Retention tests cover ended Sessions with and without summaries, while preserving unresolved actions and their source Inputs.
Compaction tests retain native envelopes across compaction, fallback, and restart.
They also check that an independent summary model does not change the size-comparison model or prevent ordinary work from resuming.

Persistence tests check that the new metadata survives serialization and reject records with missing fields.
Store-opening tests reject incompatible SQL structures without rewriting their data.

| boundary | evidence |
|---|---|
| Runtime and storage | [Runtime tests](../tests/Galatea.Runtime.Tests) cover admission, redelivery, concurrency, cancellation, budgets, recovery, compaction, retention, goals, checks, reviews, and backup. |
| Model protocols | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs) and [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover native pairing, replay, malformed output, usage, transport failures, and bounded credential refresh. |
| Backend lifecycle | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs), [native tests](../tests/Galatea.App.Tests/NativeTests.fs), and [transport tests](../tests/Galatea.App.Tests/ClientTransportTests.fs) cover startup, multiple clients, disconnection, idle exit, failure, and shutdown. |
| Local HTTP | [Discovery tests](../tests/Galatea.App.Tests/BackendDiscoveryTests.fs), [HTTP tests](../tests/Galatea.App.Tests/HttpInputTests.fs), and [connection tests](../tests/Galatea.App.Tests/ConnectionTests.fs) cover private discovery, authentication, bounds, subscription, response matching, and independent request completion. |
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

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
The [required journeys](client-acceptance.md#real-terminal-acceptance) define local acceptance.
Broader compatibility and comparative performance work follow concrete support or performance requirements.

- Broad live-provider compatibility, reliability, cost, and latency, including
  the ChatGPT Lite endpoint, remain unqualified. Further paid runs require
  separate authorization and a concrete budget.
- Goal continuation and review strategies have not had a comparative task
  evaluation. Deterministic fixtures do not establish success-rate or cost gains.
- Docker deployment remains unqualified. Shell
  fixtures use real local processes with a test Docker CLI.
- Backend detachment and full integration checks were exercised on Linux.
  macOS and Windows have CI unit jobs but lack equivalent recorded process
  qualification.
- Startup, selection, scrolling, resize during streaming, IME,
  clipboard, colors, focus, and readability need human acceptance in the selected terminal.
  Screen-reader acceptance applies to each claimed combination.
  Synthetic renderings, frame replay, and PTY tests are separate evidence.

## Deployment limits

Project configuration accepts only `model` and `reasoning_effort` in the selected workspace.
The implementation does not search parent directories or provide project trust registries and hooks.
Projects cannot activate their own providers or tools.
Skills load from installed directories.
Plugin support covers only the components in the [tool contract](tool-interface.md).

Delegation uses shared workspace directories and preserves inherited file scopes.
The parent coordinates concurrent edits.
The Docker shell requires full workspace authority, so narrower child scopes can make it unavailable.

Media adapters send native images. Audio remains a retained reference.
Web and desktop clients are not implemented.
The host account owns the store. Its Sessions share retained content and workspace access within their configured scopes.
[Process and network boundary](sandbox.md) defines the deployment boundary.
