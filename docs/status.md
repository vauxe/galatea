# Implementation status

This page records what the code implements and where it differs from the design.
[Architecture](../ARCHITECTURE.md) and the subsystem documents define the contracts.
Git history records changes. This page does not.

## Design transition

The execution refactor uses two production projects: Runtime and App.
Core rules compile inside Runtime; protocol, terminal primitives, and Tui compile inside App.
The following table records implemented boundaries.
Validation evidence and remaining limits appear below.

### Review follow-up

| area | implemented behavior |
|---|---|
| Invocation identity | One CallId associates request, start, result, usage, history, and stream. There is no Attempt identity or retry lifecycle. |
| Session loop | Model requests start directly. Tools share bounded capacity and preserve native result pairing across parallel completion. |
| Invocation resources | Adapters declare slot use and exclusion keys at admission. Saved requirements drive storage and physical-task capacity checks. |
| Child communication | `start`, `send`, `followup`, `status`, `wait`, and `cancel` use Session IDs. Local messages enter inboxes directly. |
| Child reuse | Completion leaves the child open. Each accepted task reserves its final notification; later tasks use a new admission boundary. |
| Child Goals | Follow-up messages and revision-checked Goal changes commit atomically. Waiting rejects unread messages and resumes on eligible notifications. |
| Pending input | `withdraw_input` retires user input only before dispatch reserves it. Original content and withdrawal controls remain visible. |
| Retained sources | `open` accepts bounded current-Session entry reads as well as paths and saved-content digests. |
| Checks | Named checks alias ordinary tools, shell commands, or snapshot reviews. No universal verdict receipt is required. |
| MCP | Optional setup failures remain visible as unavailable capabilities. Only explicit `required` mounts block startup. |
| Backup | Available shell evidence and unknown outcomes can be archived after excluding local writers. Restore creates no live shell authority. |
| History interface | Typed conversation pages, record text, and content slices carry an explicit view and retain request correlation. |
| Client requests | Actions construct typed workspace, settings, and history requests directly. Settings text validation belongs to the transition. |

### Decisions and gaps

The refactor removes generic replay, automatic checker orchestration, mutable assignment revisions, and the child outbox.
Session controls, Goal revisions, and invocation observations retain concrete cancellation and recovery responsibilities.
No WebUI implementation belongs to this refactor.
Full Workspace browsing and capture remain optional client features.

### Compatibility and rollout

This unreleased baseline starts both compatibility numbers at 1.
These numbers identify formats, not development iterations.
Published incompatible formats require distinct numbers.

The store uses schema format 1 and validates its exact structure.
The current structure includes saved invocation resources and the `calls.consumes_slot` column.
Earlier development stores without that structure are incompatible.
No automatic migration or importer is provided.
An incompatible store is rejected without rewriting or deleting it.
Retain the matching build for old history; select a fresh data directory for the new format.
A backup preserves saved evidence, not a workspace snapshot or external process state.

The host protocol version is 1.
Clients reject missing or incompatible host versions.
`operation_timeout_ms` replaces `attempt_timeout_ms`.
Obsolete retry, completion-requirement, detachment, and idle-exit settings are rejected explicitly.

### Validation boundary

Tests use scripted models, local servers, and process fixtures.
They exercise execution contracts, persistence, concurrency, recovery, and client synchronization.
They do not establish real-provider reliability, task-quality gains, or Docker process termination.
The verification section records test scope; outstanding acceptance remains explicit.

## Implemented scope

| area | current implementation | contract |
|---|---|---|
| execution | Session history and one invocation identity; parallel tools, cancellation, recovery, and transactional child notifications | [Architecture](../ARCHITECTURE.md) |
| persistence | SQLite admission and result transactions, request metadata and referenced content, bounded history, and paused backup restore | [Storage and backup](layout-and-config.md#store-and-backup) |
| scheduling | Round-robin Session admission into shared operation capacity; one owner coordinates recovery and commits; request files prepare asynchronously | [Session loop](../ARCHITECTURE.md#from-input-to-result) |
| resource control | Root budgets shared with children, unknown-usage reservations, model and tool capacity, operation timeouts, and bounded goal continuation allowances | [Budgets and limits](../ARCHITECTURE.md#budgets-and-limits) |
| context | Native history, recorded Goal and brief presentations, compaction, history reads, retention, and conservative token estimates | [Context and memory](memory.md) |
| providers | Public and subscription Responses HTTP/WebSocket adapters, Messages, and Chat Completions; native replay, reasoning, streaming, usage, images, and context-limit recovery | [Provider boundary](providers.md) |
| tools | Scoped files, version-checked patches, Docker Sandbox shell, installed Skills and supported plugin components, reconnecting MCP mounts, discovery, and configured checks | [Tool interface](tool-interface.md) |
| delegation and goals | Ordinary assignments with optional Goals; guarded decisions, local messages, capacity-limited final reports, bounded continuation, and model-selected snapshot reviews | [Delegation](subagents.md) |
| clients | Foreground standalone ownership, explicit shared hosting, direct or HTTP client operations, script EOF policies, and the Protocol/Terminal-based TUI | [Protocol](client.md), [terminal interactions](terminal-client.md) |
| configuration | User configuration and data in the selected application directory; workspace model and reasoning defaults for new local Sessions | [Layout and configuration](layout-and-config.md) |

## Known gaps

### Runtime and storage

- Stores have no migration. A store from a build with a different schema does not open.
  Stored payloads still use domain record codecs, so internal record changes can require a new store.
- A completed Goal records model judgment. Checks and reviews do not lock shared files or certify their future state.
- An operation can outlive its configured deadline. Runtime tracks its capacity and reports a late failure, but cannot stop it.
  Runtime bounds shutdown task waits, including instruction reads; it reports unfinished work rather than claiming cancellation stopped it.
- Real Docker termination of durable shell commands is unqualified.
  An ended Session cannot collect remaining shell output through model tools.

### Tools and providers

- GPT-6 subscriptions use one `openai-chatgpt` adapter with Responses Lite. The legacy Lite name is accepted at the parsing boundary.
- Public and subscription Responses adapters share Session connections, confirmed-response deltas, bounded idle caching, and Session-scoped HTTP fallback.
  Subscription adapters add namespaced tools and private routing metadata. Public adapters retain the public protocol fields.
  Runtime supplies a temporary execution identity across tool loops, output repair, and compaction. Subscription routing uses that identity instead of individual Call identities.
  Requests retain full local history for reconnect and compaction. Tests cover protocol fixtures, isolation, credential changes, cancellation, and shutdown.
  These checks do not establish acceptance by live provider backends.
- Chat Completions uses modern instruction and token-limit fields. An explicit legacy option supports older compatible endpoints.
- Messages separates adaptive thinking generation from optional reasoning replay. Current client-tool exchanges preserve thinking while its bound prefix remains unchanged.
  Prefix edits and compaction invalidate dependent signatures; new thinking binds to the corrected history.
  Server-tool continuation through `pause_turn` is unsupported and fails explicitly.
- The Docker Sandbox shell can write the whole workspace, including `.git`. The [deployment checklist](../SECURITY.md#deployment-checklist) states the mitigation.
- Built-in tools validate arguments in code beside their declared JSON schema. The schema does not express per-operation fields.
- The selected Codex `auth.json` has a single-writer contract. A concurrent Codex CLI refresh makes Galatea fail closed with a `codex login` instruction.

#### Protocol audit

The 2026-10-27 audit compared the supported adapter surface with the official references below and local Codex revision `c587d6e54`.
Fixtures cover refusal streaming, reasoning dependencies, truncated tools, nullable fields, invalid identities, strict schema limits, and routing after connection eviction.
Session termination releases transport state. Routing metadata accepts case-insensitive headers and array values; WebSocket errors accept both status field names.
Messages requests select API version `2026-10-21`; emitted requests omit its removed sampling parameters.
Messages enforces request-wide strict limits and binds thinking to the rendered prefix, including configuration-dependent strict decisions.
Chat rejects malformed tool types and post-finish choice content, and retains reported cache-write usage.
Native OpenAI overload events use temporary-refusal accounting. Codex credential selection recognizes Bedrock access-key mode.

| adapter | reference contracts reviewed |
|---|---|
| Responses | [Requests](https://developers.openai.com/api/reference/resources/responses/methods/create), [stream events](https://developers.openai.com/api/reference/resources/responses/streaming-events), [reasoning](https://developers.openai.com/api/docs/guides/reasoning), and [function calls](https://developers.openai.com/api/docs/guides/function-calling) |
| Responses transport | [WebSocket continuation and errors](https://developers.openai.com/api/docs/guides/websocket-mode) and [Codex client](https://github.com/openai/codex/blob/c587d6e54/codex-rs/core/src/client.rs) |
| Chat Completions | [Requests](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create), [stream events](https://developers.openai.com/api/reference/resources/chat/subresources/completions/streaming-events), and [strict schemas](https://developers.openai.com/api/docs/guides/structured-outputs#supported-schemas) |
| Messages | [Version migration](https://platform.claude.com/docs/en/api/migration-2026-10-21), [stream events](https://platform.claude.com/docs/en/build-with-claude/streaming), [thinking](https://platform.claude.com/docs/en/build-with-claude/thinking), [caching](https://platform.claude.com/docs/en/build-with-claude/prompt-caching), [schemas](https://platform.claude.com/docs/en/build-with-claude/structured-outputs), and [errors](https://platform.claude.com/docs/en/api/errors) |

The audit covers text, images, client function tools, reasoning, usage, errors, and the configured HTTP/WebSocket transports.
Optional server tools, Responses multiplexing, and `generate=false` prewarming remain unimplemented.
Transport retries remain bounded by the [project failure contract](providers.md#failure-and-retry), including explicit resume after uncertain outcomes.
Protocol fixtures do not establish live-provider acceptance or complete API feature parity.

## Client architecture

- Empty conversations show no introduction; the composer placeholder and supporting row provide input guidance.
- History, settings, workspace results, Session lists, and capability pages use shared typed records.
  Protocol decoding validates replies before client state changes; rename receipts match their requested Session.
- Page identities route replies through one page table. Navigation retains identities and focus, without response copies.
  Dismissed pages are released; reopening cannot accept their earlier replies.
- Typed requests replace the generic JSON request-construction path.
  Default settings and connection setup share versioned drafts; refreshes preserve their reviewed version, and save receipts preserve newer edits.
  Connection setup reads current settings on each open. Current and covered panels receive correlated read results through the same path.
  Settings refresh replaces the active view's request; covered same-name instances retain their own requests.
  A client admits one pending configuration write across conversations, preserving its receipt and any newer edits.
  Successful writes update every retained configuration view and retire outstanding editor reads, preventing stale values and obsolete refresh errors.
  Failed writes preserve independent reads and report their own failure.
  Default and Session field selections have separate owners.
  Each field editor owns its text, cursor, and undo history. Configuration drafts identify edited fields without copying their text.
  Cursor movement stages no save. Refresh replaces untouched values and preserves edited fields.
  Conversation interaction state retains closed browser snapshots and selection maps.
- Callers pass typed request purposes directly. Response handlers match those purposes and protocol request types.
  Request supersession and feedback ownership use typed operation keys, including distinct history and workspace search cases.
  Pending directory reads supply page ownership and normalized-path supersession without a second request index.
- Page kinds, settings scopes, and setting fields use closed types. Form fields use direct keys instead of string-based scope combinations.
  Capability loading and recovered-message admission also use closed states. Workspace ownership uses a conversation-directory pair.
- Reader and editor ownership use structured keys. Key actions, focus regions, and status-field selections use explicit types.
  Snapshot states, item states, content availability, and retained-text selectors use shared protocol types.
  JSON retains existing strings. Unknown response values preserve their text; invalid retained-text selectors fail during decoding.
  Status priority uses field identity, independent of displayed text.
- List selection keys contain the page and list slot. Composer focus behavior uses explicit control identities.
  Capability kinds and activation states retain typed values, including unknown wire values.
- History navigation carries separate record and display coordinates. Record reads never substitute a display ID for missing provenance.
  Legacy request identity decoding occurs only at the JSON boundary. Tool formatters use explicit tool names, independent of labels.
  Record identities use `RecordId` across history contracts, Goal evidence, and client state; JSON values remain strings.
  Reads, chunk progress, and deferred copies share a retained-entry value. Automatic reply completion uses the same read admission path.
  History results without provenance remain visible; reading and navigation require a retained identity.
- Call snapshots include an explicit target category; legacy snapshots without it remain unclassified.
  Tools named `model`, `compact`, or `reply` retain their tool identity.
- Pending and queued messages retain their composer or shell origin. Shell delivery labels derive from state.
  Admission receipts preserve newer history, and input actions require the retained input identity.
- Transcript summaries retain semantic parts before formatting. Layout no longer parses labels to recover their fields.
  Session filters, capture kinds, diff comparisons, file-search kinds, and provider kinds also use explicit cases.
- Directory, Session, and Git browser entries retain their cursor and metadata in one accepted page value.
  Accepted replies update browser state in their response handler, without a later event-reconciliation pass.
  Open pages own their results and directory trees; rendering and continuation validation use the originating page.
  Closing a browser can retain its snapshot. Reopening transfers that snapshot to a fresh page identity without keeping a second copy.
  Request supersession respects page identity, including covered Session and Git pages.
  Disconnection clears pending reader identities across conversations, preserves loaded content, and reports interrupted reads.
- Hosts and interaction tests use `ClientTransition.update`; internal reducers do not repeat validation and navigation.
- The host queues synchronous effect results until the current event's effects have been scheduled.
- Protocol errors carry text and correlation identities, without stable machine-readable error codes.
- Direct and HTTP clients share operations. The TUI remains part of App; separately packaged clients and generated cross-language contracts are unimplemented.
- No framework replacement benchmark or language migration has been completed. Separate packaging and framework replacement remain conditional design options.
- Frame preparation commits focus, scroll position, and reader geometry under the terminal lock.
  This view-state commit runs no transition or effect; policy-changing focus events follow the frame, as the design requires.
- User `!` commands require the documented Linux [process-owner capabilities](sandbox.md#host-side-adapters). The Windows detached-process path compiles but has no acceptance. macOS is unsupported.
- Discovery permission tests run on Linux. Windows and macOS discovery paths need execution on those platforms.

The [terminal scope](terminal-client.md#scope) defines required workflows and optional extensions.
This table records current limits within that scope.

| area | current boundary or remaining work |
|---|---|
| recovery feedback | Conditions retain operation and source identity, survive dismissal, and reject stale resolutions. Uncorrelated diagnostics retain Session or global scope. Copy and input-validation retries clear their own failures. Recovery journeys need real-terminal acceptance. |
| selection and copying | Transcript bodies, summaries, and diagnostic values have source-aware selection. Browser labels can remain controls. Workspace versions, ranges, and content parts have distinct source identities. Reconciled replacement and copy state prevents stale selection revival. |
| input hints | Composer and major actions use effective key bindings. Panel-local hints are optional. Discoverability and pending feedback need acceptance. |
| paste | Bracketed paste remains literal and size-bounded. Ordinary key events carry no reliable paste identity. Timing-based detection and folded-paste editing are outside the required scope. |
| user shell sharing | Capture retains up to 128 KiB per stream. Sharing uses one text message with a 64 KiB limit, including its descriptive prefix. An oversized result stays local with a refusal notice. |
| content inspection | Text reads retain exact source and completeness. Binary or undecoded attachments show the latest loaded byte slice. Completeness feedback across readers is unqualified. |
| search | History search matches serialized retained record text. Decoded-value search, external content bodies, and precise UI match locations remain unqualified. |
| symbols and colors | Unicode/Simple symbols and color fallback are implemented. Some generated labels still contain Unicode punctuation. Contrast, glyph widths, and font fallback need acceptance in the selected terminal. |
| clipboard | Native clipboard helpers are implemented. Interoperability needs a real copy-and-paste check. |
| accessibility | Keyboard operation has automated coverage. Real-terminal focus and readability need acceptance. Screen-reader support requires qualification for each claimed combination. |

### Terminal rendering and performance

The terminal element API supports opt-in right-button drag capture, with button-specific movement and release.
The optional avatar now uses this inside the real terminal client.
Its managed renderer and client adapter are part of App and the formal solution.
Native compilation and glyph reproduction have a separate Linux x64 CI job.

- Avatar settings are startup-only fields in `tui.json`; the Interface panel preserves them but does not edit them.
- Avatar layout preserves normal composer growth, padding, controls, and at least four reading rows; the character uses the remaining height.
- The avatar requires 60 columns and 13 remaining rows; insufficient space hides it before reducing the conversation area.
- Prototype framing, action, expression, tint, picking, and help controls are available in the real client.
  Client shortcuts take precedence; panels temporarily use the full terminal.
- Render statistics and optional bounded frame timing records are available. Studio and authored lighting are selectable at startup.
- GPU and asset failures disable avatar presentation while retaining the conversation.
- PMX material admission matches packed picking capacity. Color, picking, and shadow passes honor authored material sidedness.
- Cumulative asset and viewport budgets reject oversized inputs before their corresponding allocations.
  [Terminal avatar](avatar.md#resources-and-builds) defines these limits and the optional hardware checks.
- The PMX importer approximates SDEF and skips non-vertex Morphs; full MMD physics and animation import are absent.
- Animation uses common Japanese MMD bone and expression names; alternate naming and automatic rest-pose retargeting remain unsupported.
- Model-specific hair motion and fixed hand-pose files are removed. Material names no longer drive body-part rendering rules.
- GPU submission and readback remain serial across frames. Pipe transfers, selected snapshots, and UI composition still allocate.
- A dedicated renderer process owns model loading and GPU resources; the client uses cancellable pipe requests and bounded cleanup waits.
  Fault tests cover stuck initialization, rendering, and destruction, plus cancellation, child crashes, invalid responses, and abrupt client loss.
  Nonzero exit during graceful shutdown reports a cleanup failure.
  WSL cleanup retains loaded D3D12 runtime code through native thread exit, preventing callbacks into an unloaded library.
  System-wide driver failures and operating system I/O remain outside these waiting bounds.
- Native runtime qualification covers the current NVIDIA/WSL environment. Windows and macOS execution remain unqualified.
- Main-client PTY checks cover a real local echo conversation, GPU output, camera drag, resize, retained drafts, and terminal restoration.
  Process checks verify that only the child loads the GPU library and that client exit reaps the renderer.
  Forced renderer termination preserves conversation input and replies.
  The migrated decoder produced identical RGBA pixels for all 31 checked model and Toon textures.

- The terminal host exposes `AfterUpdate` for immutable worker-input publication and `FrameCompleted` for composition and write timing.
These callbacks run outside the state gate; write completion does not establish physical presentation.
- The terminal host exposes `BeforeFrame` for selecting external results at scheduled rendering time, outside its state gate.
- Terminal input uses bounded admission; reservations include startup buffering and active dispatch.
  Oversized paste batches wait for exclusive admission. Input backpressure suspends reads without dropping accepted events.
  Posted actions have a separate count limit; `TryPost` reports refusal and `Post` throws on refusal.
- Terminal runs acquire exclusive ownership before device startup and retain it through complete cleanup.
  Starting runs accept posts; idle and stopping applications reject them. Pending work never carries into another run.
  Stop closes admission synchronously and preserves cancellation during startup. Old caller tokens cannot cancel a later run.
- Resize, repaint, and output-completion notifications coalesce outside the ordered work queue.
  Cancellation wakes asynchronously, so cleanup can join another reader on the same cancellation source.
- `TerminalPresentation` pairs pending output with its frame metadata and owns the successful baseline and displayed layout.
  The writer enforces single-operation admission independently of its caller.
- Terminal output has one dedicated writer. Input continues during backpressure; dirty state coalesces without preparing additional frames.
  Frame baselines and pointer layouts commit after successful writes. Control queries use the same writer.
- Unix output uses a private nonblocking terminal descriptor. Cancellation leaves the inherited stdout flags unchanged.
  Windows output requests synchronous I/O cancellation; execution on Windows remains unqualified.
  A blocked terminal can prevent escape-based mode restoration, even though device shutdown restores operating-system settings.
- Prepared glyphs reuse validated Unicode segmentation during cell writes.
- The frame scheduler measures its interval between render starts. The default remains 16 ms; callers can select zero through one second. Rendering and terminal writes consume this interval; they do not extend it.
- Width changes reflow loaded history. Row aggregation grows with loaded content, and large tables can take time to prepare.
- Unsafe Markdown appends can make the parser process an entire entry again.
- The glyph-cache budget does not limit loaded source text or all layout data.
- If a terminal reports no modes and lacks private mode save and restore, cleanup uses conventional defaults without acceptance.
- Terminals without color-change notifications keep startup colors. Actual IME composition has no acceptance.
- Deterministic tests cover input batching, bounded dispatcher work, and layout reuse. No fixed latency budget is enforced.

## Verification

On 2026-10-27, the final `check` run passed: 1,222 tests passed, one was ignored, and none failed or errored.
The run included locked restore, dependency audit, formatting, analyzers, build, unit, integration, and e2e checks.

Resource regressions cover stored subscriptions, full execution capacity, and configured tool aliases.
Alias regressions cover all delegation operations, captured and current grants, cancellation, and original Call identity.
Storage-failure regressions verify fatal propagation and transaction rollback across sibling tool admissions.

Client identity regressions cover opaque request IDs, queued shell origins, and exact withdrawal identities.
Call category regressions cover same-name tools, legacy snapshots, and both wire payload shapes.
Summary regressions preserve literal separators, source selection, and role-based styling.
Client-boundary regressions cover renamed tool labels, missing record identities, independent navigation coordinates, and legacy request decoding.
Record-identity regressions preserve JSON strings, reject empty identities, and prevent search jumps without provenance.
Automatic completion reads retain their record and display coordinates while sharing deferred-copy requests.
Capability round trips preserve known and future kind and activation values.

Client regressions cover typed capture validation, preserved drafts, and bounded file-link line numbers.
Configuration regressions cover concurrent edits, explicit clearing, in-flight draft changes, originating-conversation ownership, and both settings forms.
They also cover reopening setup, covered read and save replies, panel-scoped supersession, and Session-editor preservation after default save or discard.
Nested same-name views retain independent reads. Real-file tests verify repeated saves produce one write and preserve its successful receipt.
Save admission tests cover other conversations, newer drafts, failures, and disconnect without automatic resend.

Save-confirmation tests cover returning editors, overlapping refresh failures, both response orders, and subsequent explicit refresh.
They also verify preserved drafts across conversations and independent reads of running defaults.
Successful save confirmation resolves earlier editor-read errors even after their panels close.
Field regressions cover cursor movement without staged writes, shared setup/default editors, and preserved undo after refresh or save.
Page regressions cover dismissal, late replies, loading cleanup after disconnect, and model choices after changing settings scope.
Feedback keys distinguish separators within names. Event-order tests cover synchronous effect results and shutdown.
Directory tests cover equivalent paths, both reply orders, independent covered pages, and retirement after dismissal.
Search regressions verify independent history and workspace requests, failures, and retries.
Reader-action regressions verify that byte-offset drafts belong to the displayed file.

Fresh reviews without conversation history compared Runtime and App paths with local Codex and Pi sources.
Reported defects received fixes and regression coverage, including MCP startup cancellation, diagnostic ownership, clipboard completion, and reader selection.

The changes above do not complete every design recommendation. Remaining architecture work and conditional options are listed above.
External-environment and human acceptance remain separate.
These reviews and tests remain bounded by the acceptance limits below.

[AGENTS.md](../AGENTS.md) defines the build and test targets.
`check` runs lint, the solution build, and the unit, integration, and e2e lists.
Tests use local fixtures, scripted models, and fake servers.
They do not establish real-provider or Docker acceptance, or an improvement in task quality.

| boundary | evidence |
|---|---|
| Runtime and storage | [Runtime tests](../tests/Galatea.Runtime.Tests) cover admission, redelivery, concurrency, cancellation, budgets, recovery, compaction, retention, goals, invalid observation references, reviews, and backup. |
| Model protocols | [Provider tests](../tests/Galatea.App.Tests/ProviderTests.fs), [connection tests](../tests/Galatea.App.Tests/ResponsesConnectionTests.fs), and [Codex transport tests](../tests/Galatea.App.Tests/CodexTransportTests.fs) cover native pairing, replay, malformed output, usage, transport failures, and credential refresh. |
| Tools | [MCP tests](../tests/Galatea.App.Tests/McpTests.fs), [MCP HTTP tests](../tests/Galatea.App.Tests/McpHttpTests.fs), [file tests](../tests/Galatea.App.Tests/FileAdapterTests.fs), [shell tests](../tests/Galatea.App.Tests/ShellTests.fs), and [check tests](../tests/Galatea.App.Tests/CheckTests.fs) cover tool authority and recovery. Coverage includes protected directory names, deadlines, reconnection, concurrent HTTP session replacement, and cancellation ordering and isolation. |
| Backend lifecycle | [Host tests](../tests/Galatea.App.Tests/HostProcessTests.fs), [native tests](../tests/Galatea.App.Tests/NativeTests.fs), and [transport tests](../tests/Galatea.App.Tests/ClientTransportTests.fs) cover standalone EOF, interruption, explicit hosting, multiple clients, disconnection, failure, and shutdown. |
| Local HTTP | [Discovery tests](../tests/Galatea.App.Tests/BackendDiscoveryTests.fs), [HTTP tests](../tests/Galatea.App.Tests/HttpInputTests.fs), and [connection tests](../tests/Galatea.App.Tests/ConnectionTests.fs) cover private discovery, authentication, bounds, subscription, and response matching. |
| Client state and effects | [State tests](../tests/Galatea.App.Tests/ClientArchitectureStateTests.fs), [admission tests](../tests/Galatea.App.Tests/ClientAdmissionTests.fs), and [effect tests](../tests/Galatea.App.Tests/ClientEffectsTests.fs) cover ownership, interleavings, draft recovery, limits, and late results. |
| Terminal behavior | [Interaction tests](../tests/Galatea.App.Tests/TerminalInteractionTests.fs), [multiple-client tests](../tests/Galatea.App.Tests/MultiClientInteractionTests.fs), and [Terminal tests](../tests/Galatea.Terminal.Tests) exercise text, selection, layout, protocol events, and incremental frames. |
| Real client process | [Linux PTY tests](../tests/Galatea.App.Tests/TerminalPtyTests.fs) drive the actual TUI with fixtures. They establish exercised process behavior, not human visual acceptance. |

The [integrated Runtime test](../tests/Galatea.Runtime.Tests/IntegratedTests.fs) combines a large result, concurrent children, interrupted compaction, reopening, child reports, and a model-decided final Goal.
It does not prove that a real model can rediscover all work from its request after recovery.

Earlier authorized live-provider runs predate the current code.
They do not establish the reliability of any provider or of the current task loop.

## Outstanding acceptance

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
The [required journeys](client-acceptance.md#real-terminal-acceptance) define local acceptance.

- Live-provider compatibility, reliability, cost, and latency are unqualified, including the ChatGPT Lite endpoint.
  Paid runs need separate authorization and a concrete budget.
- Goal continuation and verification strategies have no comparative task evaluation.
- Docker deployment is unqualified. Shell fixtures use real local processes with a test Docker CLI.
- Current process and full-suite evidence applies to Linux fixtures. Other platforms need their own acceptance.
- Startup, selection, scrolling, resize during streaming, IME, clipboard, colors, focus, and readability need human acceptance in the selected terminal.
  Screen-reader acceptance applies to each claimed combination.

## Deployment limits

Project configuration accepts only `model` and `reasoning_effort` in the selected workspace.
The implementation does not search parent directories or provide project trust registries and hooks.
Projects cannot activate their own providers or tools.
Skills load from installed directories.
Plugin support covers only the components in the [tool contract](tool-interface.md).

Delegation uses shared workspace directories and preserves inherited file scopes.
The parent coordinates concurrent edits.
The Docker shell requires full workspace authority, so narrower child scopes can make it unavailable.
