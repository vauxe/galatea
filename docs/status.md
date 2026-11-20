# Implementation status

This page records implementation gaps, compatibility and deployment limits, and verification boundaries.
[Architecture](../ARCHITECTURE.md) and subsystem documents own the contracts and behavior descriptions.
Git history records changes. Keep this page understandable from a fresh checkout.
Update this page when a gap or qualification boundary changes.

## Compatibility

The store schema is SQLite `user_version` 1 and the client protocol is version 7. Neither is published yet.
Stores from earlier builds (store format 12 and before, under `store/`) are not read and not migrated; use a fresh application data directory.
Clients reject missing or incompatible protocol versions.

## Agent core

- Sessions are never deleted automatically, and clients have no delete request yet; `Store.Delete` exists for an explicit delete.
- A snapshot of a Session that another host runs is current when read; this host does not stream the other host's changes, and the client does not switch hosts itself.
- Spend is post-hoc: one model step can exceed a budget. Usage that a provider does not report is not charged.
- Compaction quality and cost depend on the model's summary; real-model handoff quality is unqualified.
- Interrupted external effects are reported as unknown; there is no automatic inspection of what they did.

## Tools and providers

- File tools act on the host even when a Docker Sandbox runs commands; rules, not the sandbox, bound them.
- Real Docker deployment and command termination are unqualified. macOS and Windows shell execution terminates the process tree without descendant containment and is unqualified.
- Background commands end with the host. A restart reports them as unknown; their output files remain readable.
- DeepSeek kinds share the existing codecs; live behavior, beta strict mode, and server tools are not covered.
- Messages server-tool continuation (`pause_turn`) is unsupported and fails explicitly. Optional server tools and Responses multiplexing are unimplemented.
- Image capabilities come from a bundled catalog; there is no remote refresh or configuration override.
- Live-provider acceptance is unqualified, including ChatGPT browser login, account eligibility, and subscription inference. Real SSH forwarding is unqualified.
- ChatGPT account selection, consent, model discovery, and sign-out are CLI commands; the terminal client has no account controls.

## Client

The [client architecture](../src/Galatea.App/Tui/README.md) and [terminal scope](terminal-client.md#scope) define required behavior and optional extensions.

- WebUI and separately packaged clients are unimplemented. The protocol requires an exact version match and strict decoding on both sides; a separately released client first needs tolerant decoding of host messages and a major version with capabilities.
- Binary or undecoded attachments expose only the latest loaded byte slice.
- Ordinary key events carry no reliable paste identity; timing-based paste detection is out of scope.
- Shell output sharing has a message-size limit below the capture limit; oversized results stay local and the refusal is visible.
- Glyph width, font fallback, contrast, clipboard interoperability, and accessibility require real-terminal acceptance.

### Terminal rendering and avatar

See [terminal interaction](terminal-client.md) and [avatar rendering](avatar.md) for controls, resource limits, and build instructions.

- Loaded-history reflow and large tables can delay layout. Unsafe Markdown appends can trigger a full entry reparse.
  The glyph-cache budget does not bound loaded source text or all layout data.
- No fixed latency budget or stable end-to-end performance gain is qualified.
  Frame timing ends at output completion, not physical presentation.
- A blocked terminal can prevent escape-based mode restoration, even when operating-system terminal settings are restored.
  Cleanup defaults remain unqualified for terminals without mode reporting or private mode save and restore.
- Terminals without color-change notifications retain startup colors. IME composition still needs acceptance.
- Avatar settings are startup-only; the Interface panel preserves them but cannot edit them.
- Avatar presentation is terminal-only; experimental graphical windows and their command and configuration interfaces have been removed.
- Same-frame source and reconstructed-character captures are implemented, including asset fingerprints and separate pixel timing.
  Version 2 profiles (and deterministic topological studio inference on unprofiled humanoid rigs) supply material roles, procedural HDR studio reflections, lossless PMX `.spa`/`.sph` sphere-map fusion, filtered or multi-direction soft shadows, paired-sample screen-space contact AO, selective HDR bloom, AgX gamut-compressing tone mapping, interior same-material subpixel luma-contrast anti-aliasing, foreground-protected `Close` portrait bokeh depth-of-field, eight-tap screen-space hair-to-face drop shadows, depth-offset screen-space warm/cool silhouette rim light, occluded eyebrow/eyelash `seeThrough` bangs transmission, eye-centered cranial normal smoothing, real-time 3D analytic facial SDF (with optional external `sdfMap` override) and tangent-space `normalMap` textures, skin terminator subsurface scattering, sawtooth Kajiya-Kay dual-lobe hair highlights, upper-eyelid eye shadow with concave iris parallax and dual cornea catchlights, Charlie cloth sheen, and 4× MSAA inverted-hull geometry outlines (using position-welded smooth normals and PMX per-vertex `EdgeScale`) paired with albedo-tinted internal contours.
  Two-pass ordered premultiplied alpha blending over the 4× MSAA scene target preserves foreground dominance on layered bangs, eyelashes, and eye highlights.
  Optional pigment overrides replace baked texture lighting on uniformly painted surfaces while retaining texture alpha.
  External HDR environments and local ray-traced reflection occlusion remain absent.
  Premium collectible appearance remains an artistic qualification target across user-supplied models, not an established equivalence for arbitrary unprofiled assets.
- Local second-model checks cover Animasa Luka converted from the bundled MMD model into PMX.
  Conversion preserves vertex positions, normals, UVs, and triangle indices; all 31 material roles use explicit profile entries.
  Offline captures cover seven views and ten seconds of animation.
  Strong reflections expose coarse geometry and normal seams; this establishes compatibility, not premium appearance or full rigid-body MMD physics equivalence.
  Three optional expression names are absent, and this model has no secondary-motion profile.
- Adaptive texel-snapped shadow volumes and golden-angle Vogel disk sampling improve portrait shadow density and eliminate grid banding in single-map soft shadows, though finite emitter samples and depth-map resolution still limit contact precision around tightly layered hair, neck, and collar geometry.
  Optional sixteen-direction shadows reduce visibility error against a local independent ray reference in one fixed pose; animated contact regions and additional assets still require qualification.
- Local Windows Terminal 1.24 captures cover 80×24 and 120×36 avatar grids with CaskaydiaMono Nerd Font at 16 points.
  All 803 candidate characters advance one cell; captured glyphs show no unexpected empty or missing-control matches.
  An optional `avatar.font` path rasterizes supported glyphs from a user-supplied TTF or OTF font into an exact 8×16 coverage atlas via SkiaSharp at startup, excluding missing glyphs so the fitter never emits `.notdef` boxes; automatic terminal font auto-detection without a configured path remains unsupported.
  An optional `avatar.glyphs: "braille"` setting renders colored Unicode Braille characters (`U+2801`–`U+28FF` and `U+0020`), a visible 1-row footer strip below the 3D pixel area exposes mouse hints alongside clickable `[Chars]`/`[Braille]`/`[Graphics]`, `[Split]`/`[Cinema]`/`[Full]`, and contextual `[Reset]` pills (also reachable via `Render mode` and `Stage layout` in `/` or `Ctrl+P`), and `Full` mode displays live assistant subtitles while automatically expanding the bottom composer on direct typing (`Type-to-Chat`) and collapsing back to full screen after send without dedicated global shortcut keys.
  An optional `avatar.graphics` setting (`true`, `"auto"`, `"kitty"`, or `"sixel"`) emits Kitty graphics protocol PNG placements or adaptive 64-color Sixel DCS bitmaps scaled to reported `CSI 16 t` cell-pixel dimensions outside DEC mode 2026 synchronized text blocks while preserving cell hit-testing and clearing placements under modal scrims; iTerm2 inline image protocol is not implemented, and real-terminal Kitty, Sixel, and Braille acceptance across third-party desktop terminal windows remains open.
  Temporal fitting bounds current-frame error while penalizing changes in the displayed reconstruction and retaining history across continuous small camera drags.
  Studio reflection integration runs during the native build; driver initialization and first submission still delay the first frame.
  Other font configurations, physical keyboard translation, and human IME operation remain unqualified.
  Cross-cell optimization and approximate candidate indexing are unimplemented.
- PMX loading supports BDEF1/2/4, SDEF, Group/Vertex/Bone/primary UV/Material Morphs, translation and rotation bone grants, bounded CCD IK chains with Euler joint limits, bounded 30 FPS `.vmd` bone and Morph track playback with cubic Bezier channel easing, and optional `"motion": "authored"` conversion of PMX rigid bodies and 6DOF spring joints into multi-link bone springs, horizontal skirt/cloth cross-joints, and sphere/capsule colliders.
  Secondary motion resolves closest segment-to-capsule collisions across full bone links and enforces lateral distance bounds across sibling cross-joints; mesh collision, arbitrary spring-to-spring self-collision, VMD camera/light tracks, and full rigid-body contact simulation remain absent.
  Animation expects common Japanese bone and expression names; alternate naming and automatic rest-pose retargeting are unsupported.
- GPU submission and readback remain serial. Pipe transfers, selected snapshots, and UI composition still allocate.
  System-wide driver failures and operating-system I/O remain outside the renderer's bounded cleanup waits.

## Deployment limits

- Workspace configuration supplies only Session model defaults and cannot activate providers or tools. Parent-directory discovery, project trust registries, and hooks are unavailable.
- Child agents share the parent's working directory; the parent coordinates concurrent edits.
- Commands can write `.git` when the workspace allows it. See the [deployment checklist](../SECURITY.md#deployment-checklist).
- User `!` commands require the Linux [process owner](execution.md#process-owner). The Windows detached-process path compiles but lacks execution acceptance; macOS is unsupported for this path.

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines automated checks.
They cover execution, persistence, recovery, tools, provider protocols, client state, and terminal behavior using fixtures and local processes.
Core fixtures use a fake model and fake tools for the loop, background tasks, permission prompts, `Auto` classification, compaction, retry, delegation, budgets, recovery, and takeover by a separate process; FsCheck properties cover permission rules and host state transitions.
Client fixtures cover history synchronization, search, and details, including requests sent through the general submission path.
Linux PTY checks exercise the real client with fixtures; they do not establish human visual acceptance.
`global.json` pins SDK 10.0.404 without roll-forward.
That SDK once compiled the earlier script relay into invalid IL.
The full macOS arm64 and Linux arm64 checks pass for the rewritten relay and current failure-boundary changes.
The Linux check uses an Ubuntu 24.04 container with a 1 GiB .NET GC heap limit and memory-conservation level 9.

| boundary | current qualification |
|---|---|
| Process and full-suite checks | Current macOS arm64 and Linux arm64 container fixtures pass with SDK 10.0.404. Windows requires execution on its own platform. |
| Test process ownership | Linux covers timeout, parent exit, detached descendants, and adopted exit reaping. macOS fixtures cover cleanup of process groups on command exit and timeout. Windows Job cleanup requires platform execution. |
| SIWC credential permissions | Unix exercised. Windows ACL creation and rejection tests require Windows execution. |
| Host registry permissions | Unix permission, link, and stale-record fixtures exercised on Linux. Windows ACL paths require platform execution. |
| Terminal output cancellation | Unix exercised; Windows synchronous I/O cancellation remains unqualified. |
| Native avatar | Local discrete GPU through WSL/D3D12. Windows and macOS execution remain unqualified. |
| GPU checks | Fitting oracle, synthetic scenes, fixed-sequence output comparison, and native-thread cleanup on that local environment. |
| Shell | Host and Docker paths use local process fixtures and a test Docker CLI. Real Docker deployment and termination remain unqualified. macOS and Windows execution paths are not qualified on their own platforms. |
| Providers | Fake servers and protocol fixtures. Earlier live runs predate the current code. |

These checks do not establish real-model recovery quality, task-quality gains, provider reliability, or physical terminal refresh rates.
Keep only qualification boundaries here; detailed measurements belong in separate run reports.
Referenced reports must be committed or published as accessible CI artifacts.

## Outstanding acceptance

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
Use the [required terminal journeys](testing.md#real-terminal-acceptance) for local acceptance.

- Qualify live-provider compatibility, reliability, cost, and latency. Paid runs require separate authorization and a concrete budget.
- Qualify real Docker deployment and command termination.
- Run platform checks for each claimed operating system and GPU environment.
- Check startup, recovery, selection, copying, scrolling, resize during streaming, IME, clipboard, colors, focus, and readability in the selected terminal.
  Screen-reader support requires qualification for each claimed combination.

## Simplification acceptance

This inventory tracks the 2026-11-20 simplification and correctness pass against code revision `7b61594`.
Baseline at `7b61594`: `unit` passes (854 passed, 2 skipped).
`full` reported 2 App integration errors before any change. Both came from the shell's `HTTP_PROXY` with an empty `NO_PROXY`, which routed loopback test traffic through a proxy.
Run test targets with `NO_PROXY=127.0.0.1,localhost`; with it, the provider merge passes `unit` and `full`, including e2e.
Decisions: the store format may change without migration (the new core uses a fresh schema, `user_version` 1); request-handler faults return an error instead of stopping the shared host; changes stay uncommitted.
Each item records status, implementation location, and evidence. Status values: open, implemented, accepted, deferred (with reason).
Items B1–B16, R1, R6, and P3 name files of the old Runtime and App as they were fixed; K5 deleted that code. The new core prevents the same failures by construction or with its own tests (for example B1 and B17 through `Host.streamWithRetry`, B3 through `ClientHandlers.respond`).

### Correctness root causes

| id | requirement | status |
|---|---|---|
| B1 | A model Call cancelled before its provider invocation starts is recorded as not started and charges no budget. | implemented: `Execution.executeWithDeadline` records `Refused`/`NotStarted` for a cancelled Call, stopping host, or expired deadline before adapter invocation; `OwnProviderCall` is removed. Test: SchedulingTests "a model Call stopped before provider invocation releases its reservation". Merged with the provider changes; `unit` and `full` (with `NO_PROXY`) pass. |
| B2 | Content retention tolerates entries removed since enumeration; filesystem probes do not run inside store transactions; only database and codec failures become `StoreFailure`. | implemented: `Store.TransactDispatch` wraps only `SqliteException` and `JsonException` (and a closed connection) as `StoreFailure`; retention scans and link checks run outside the transaction and tolerate removed files; content write I/O refuses the operation. Test: RetentionTests "content files removed between cleanup passes do not fail the store". Merged with the provider changes; `unit` and `full` (with `NO_PROXY`) pass. |
| B3 | An unexpected request-handler fault returns an error to that request; the shared host continues. Storage and lifecycle faults still stop it. | implemented: `ClientHandlers.respond` (ClientTransport.fs) answers refusals and unexpected faults with a correlated problem for both transports; only `StoreFailure` stops the host. HttpInputTests cover four fault types. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B4 | The request-body timeout does not bound handler execution; a timed-out request never returns an empty success; attached and standalone clients agree. | implemented: only the body read has a 10 s deadline (408); handlers run under host cancellation and a stopped handler answers 503; the listener stops after handlers finish, so no empty 200 is sent; the client has no separate cap. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B5 | Client notification projection does not convert store results into swallowed exceptions; failed notifications are not silently lost. | implemented: `notificationSink` handles store Results explicitly. The catch-all in `Execution.publish` remains and is removed with the old Runtime in K5. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B6 | A ChatGPT refresh that fails before the request is sent does not leave the refresh marker or force sign-in. | implemented: `ChatGptOAuth.grant` returns `NotSent` before the form body starts sending; `ChatGptAuth` removes the marker. Tests in `ChatGptAuthTests.fs`. `unit`/`full` pass after merge. |
| B7 | An unrecognized provider stop reason keeps the generated output. | implemented, approximated: unknown Chat/Messages reasons become `ToolUse` or `Natural` (`ProviderJson.stopWithOutput`); unknown Responses incomplete reasons become `OutputLimit`. The raw value is not retained because `StopReason` has no open case. Tests in `ProviderTests.fs`. |
| B8 | `ESC [` and `ESC O` without a following byte resolve as Alt+[ and Alt+O after the escape quiet period. | implemented: `InputDecoder.HasAmbiguousEscape` covers ESC, ESC [, ESC O, and ESC _; decoder tests added; Terminal README matches the code. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B9 | A late usage callback for a settled, closed, or retained observation cannot fault the scheduler. | implemented: `observeUsageIn` ignores settled, retained, or missing observations. Test in SchedulingTests. Merged with the provider changes; `unit` and `full` (with `NO_PROXY`) pass. |
| B10 | Host file reads resolve beneath their root through descriptor-bound lookup without a check-then-open race. | implemented: `BoundedIO.Beneath.openRead` (`openat2`, RESOLVE_BENEATH and NO_SYMLINKS) serves ReviewFiles, HostFileRead, and instruction includes on Linux; past-EOF offsets return a Result. Roots with a linked ancestor remain refused. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B11 | Nested cleanup waits report the innermost specific failure instead of an outer generic timeout. | implemented: nested cleanup waits are strictly shorter (5, 4.5, 4, 3.5, 3 s); a test checks that the inner reason is reported. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B12 | Streamed Chat tool calls tolerate repeated `id`/`name` fields and a missing `index` for a single call. | implemented: `ChatCodec` keeps the first id and name, rejects conflicting repeats, and infers a missing index. Tests in `ProviderTests.fs`. |
| B13 | Large content range reads do not rehash the whole object on every read while holding the content lock. | implemented: verified large objects are cached by digest, length, and file times; range reads seek without rehashing. Test in ContentTests. Merged with the provider changes; `unit` and `full` (with `NO_PROXY`) pass. |
| B14 | A streaming text delta does not rebuild every conversation item in the client. | implemented: `ConversationItems.put` settles only the changed item; an allocation test on 20,000 items fails on the old code. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B15 | A stale reference-capture reply cannot splice into a replaced composer. | implemented: `TextEditor` revisions come from one process-wide counter; a stale-capture test fails on the old code. Frame feedback no longer discards reducer effects, and the glyph cache shares one lock. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| B17 | Provider rate-limit and overload failures that did not start generation retry automatically with bounded backoff, reported to clients, before the Session stops. Added 2026-11-20: the baseline retries such failures. | implemented in the new core; the running application uses it after K4. `Host.streamWithRetry` retries RateLimit and Unavailable that did not start and publishes `Retry`. |
| B16 | A transient WebSocket failure does not permanently disable WebSocket for the Session. | implemented: three consecutive transient WebSocket failures switch the Session to HTTP; a completed WebSocket response resets the count (`ResponsesTransport.fs`). Tests in `ResponsesConnectionTests.fs`. |

### Low-value code, tests, and documentation

| id | requirement | status |
|---|---|---|
| D1 | Remove the dead `simpleSymbols` path from Tui and its documentation. | implemented: `simpleSymbols` removed from Tui and the Terminal theme, with its tests and documentation. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| D2 | Remove unused provider 401-recovery machinery (`onUnauthorized`, `RecoverRejection`) or wire it to a real consumer. | implemented: removed `RequestAuthorization`, `onUnauthorized`, and `withAuthorizationRecovery`; `RequestAuthorizer` returns headers. SSE payloads are parsed once (`ProviderHttp.readSse`). |
| D3 | Remove configuration and validation surfaces with no configurable input (`ApprovalLimits`, `HostFileLimits.tryCreate`, Shell constant validation, `ShellFailure`). | implemented: removed `reviewLimits`, the private `HostFileLimits` validation, `ShellFailure` and constant checks, `HostFileAccess.fs`, the duplicate declaration check, and the `Capabilities` invalidOp path. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| D4 | Remove Protocol compatibility catch-alls and legacy identity rewriting unreachable under the exact protocol-version gate. | implemented: open-set catch-alls removed from nine Protocol value types and `CallTargetView`; `target_kind` is required; `LegacyHistoryIdentity` deleted; protocol version 6. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| D5 | Remove the pass-through `IAvatarRenderer` adapter and the unused native `vertices` parameter. | partial: the pass-through adapter is removed; `WorkerRenderer` implements `IAvatarRenderer`, which now lives beside it in `Avatar/WorkerProcess.fs` and stays as the test seam for fake renderers. Deferred: removing the unused native `vertices` parameter changes the native ABI and needs `avatar-native` builds and hardware checks, which this pass did not run. |
| D6 | Remove Tui re-export and duplicate-handler indirection (`ClientState` re-exports, duplicate `SwitchPanel`/`OpenPanel`, separately passed action and handler). | implemented: re-exports removed (`ClientDispatch` renamed `ClientState`, reducer in `ClientActions`); nested calls dispatch by action; `OpenPanel` and `SwitchPanel` share one handler. Eight `applyAction` calls remain in earlier-compiled modules. Merged; `unit`, `full`, and `lint` pass on the combined tree. |
| D7 | Merge duplicated helpers: path containment, `GetFullPath` guards, transcript glyph types, fence delimiters. | implemented: App path helpers merged into HostFilePath; Tui glyph types merged; reader and editor lookups shared. The remaining named items no longer exist: `Instant.now` left with the old Runtime, fence handling lives only in `TranscriptLayout` and `TranscriptMarkdown`, and no panel render aliases remain. `check` passes. |
| D8 | Remove over-defense: same-transaction rechecks, impossible-case checks, unbounded-limit validations, saturating token arithmetic, client revalidation of host replies, repeated size checks. | implemented with a recorded scope change: Runtime rechecks left with the old Runtime; compaction summaries now have Protocol item kind `summary` (`ItemKind.Summary`), replacing text-prefix detection; dead Protocol paths are removed (`diagnostics` request and notification, `withdrawn_input` metadata, `ItemState.Withdrawn`, the unused control `Input` shape, the `runtime:context` filter). Kept on purpose: client-side `SessionSnapshot` and settings checks, because attached clients decode host bytes from a socket and AGENTS requires parsing external input once at the boundary. Not re-examined: repeated HTTP size checks. `history_limit` is removed in N1. `check` passes. |
| D9 | Remove or merge low-value tests that only restate removed mechanisms; keep regression evidence for each B item. | implemented: tests that restated removed mechanisms (Goals, pause, withdraw, diagnostics, presets, notes, `backend.json`) were removed or rewritten; regression evidence for B items lives in the new core and App suites. `check` passes. |
| D10 | Update owning documents for every changed contract and remove documentation of removed mechanisms. | implemented: every owning document was rewritten for the new core: `ARCHITECTURE.md` (folds in the core redesign), `docs/agent.md`, `docs/configuration.md`, `docs/execution.md`, `docs/providers.md`, `docs/client.md`, `docs/terminal-client.md`, `docs/testing.md`, README, AGENTS, SECURITY, CONTRIBUTING, and the App, Tui, Terminal, and Protocol READMEs. Documents of removed mechanisms are deleted (`memory.md`, `tool-interface.md`, `subagents.md`, `shell.md`, `sandbox.md`, `layout-and-config.md`, `operations.md`, `client-acceptance.md`, `core-redesign.md`). The bundled model instructions (`Instructions.md`) were rewritten; they described removed tools. A local link and anchor check reports no broken links. |

### Runtime and storage

| id | requirement | status |
|---|---|---|
| R1 | Provider and operation capacity is claimed in memory inside the start transaction and released when the physical task ends; database capacity counts and their union are removed. | implemented: in-memory `OperationCapacity` (StoreRecords.fs) claims slots in start transactions, releases on completion commit, and is retained by `Store.RetainOperation` while the physical task runs; database capacity counts and the provider-call union are removed. Merged with the provider changes; `unit` and `full` (with `NO_PROXY`) pass. |
| R2 | Request composition, fitting, and model-step start share one transaction; preparation keys, presentation epochs, and full-request revalidation are removed. | superseded by M1–M3 (2026-11-20): the message-tree store replaces request preparation. |
| R3 | Tool approval state uses a typed table instead of JSON paths in `calls.metadata`. Store format 13. | superseded by M2 (2026-11-20): approval state moves to the merged `calls` table. |
| R4 | Observations reference the instruction prefix and tool declarations instead of copying them per request. Store format 13. | superseded by M2 (2026-11-20). |
| R5 | `StoreRecords` is split into cohesive modules; Call completion does not own approval or Goal policy. | superseded by M1–M3 (2026-11-20): the store modules are rewritten. |
| R6 | Runtime trusts records it wrote: remove the Goal provenance re-proof and repeated Session-existence queries. | implemented: removed the Goal provenance re-proof, Session-existence queries in sealed records and derived inputs, and double encoding of observation records. Merged with the provider changes; `unit` and `full` (with `NO_PROXY`) pass. |

### Protocol and App

| id | requirement | status |
|---|---|---|
| P1 | Protocol messages use one symmetric serializer path; duplicate `*Wire` DTOs and hand-built encoders are removed where the public type can serialize directly. Protocol may use Core value types (decision 2026-11-20); mirrored Protocol types and two-sided string parsing are removed. | deferred with a recorded scope change (2026-11-20): the backend projects core values into the existing versioned protocol (K4c) instead of exposing core types on the wire. Reason: Tui state and rendering (about 30,000 lines) are built on the protocol values, and replacing them would change every client module without a user-visible gain; a separately versioned wire contract also keeps the core free to change. Protocol 7 removes Goal, pause, withdraw, and diagnostics shapes. |
| P2 | Owned-process use is limited to processes it can contain; redundant `setsid` and nested shells are removed. | implemented: the old host shell nesting left with the old Shell; `ShellTool` runs `bash -c` directly under the process owner. Per-command `setsid` stays because it keeps group signals from reaching the owner helper. |
| P3 | Standalone transport does not serialize messages solely to count bytes; transports share one queueing and accounting implementation where they duplicate it. | implemented: the standalone queue is bounded by count (4096) without JSON encoding; queues stay separate because their behavior differs. Merged; `unit`, `full`, and `lint` pass on the combined tree. |

### Terminal client

| id | requirement | status |
|---|---|---|
| T1 | Slash-command acceptance and Enter routing run through `ClientTransition.update`, not view closures. | deferred: commands-as-data still meets the `CommandCompletion`–`ClientAction` dependency cycle. It is a Tui-internal refactor with no behavior change, needs terminal acceptance, and was outside the core rewrite; it remains a candidate. |
| T2 | Each panel has one state representation; the type-erased panel data union and its silent mismatch path are removed. | partial (unchanged): mismatched panel data fails as a routing bug and reader pages share one helper. Deferred: collapsing `PanelKind`/`PanelState` and saved-browser storage, for the same reason as T1. |
| T3 | Focus return uses one mechanism with typed keys and consistent identifiers. | partial (unchanged): focus keys follow one `<region>:<control>` scheme. Deferred: one focus-return mechanism and label-free button keys, for the same reason as T1. |
| T4 | Preference persistence is proportionate to its single field; runtime mutable state does not duplicate snapshot state. | partial (unchanged): unused preference paths and runtime mutables are removed. Deferred: moving stage mode out of `AvatarView`, for the same reason as T1. |

### Concurrent hosts

Decision 2026-11-20: replace store-wide host exclusivity with per-root-Session execution ownership, following the per-session process model of comparable local agents.

| id | requirement | status |
|---|---|---|
| S1 | Several standalone or shared hosts can open one application data directory at the same time; a second plain launch no longer exits with "another process owns the store". | implemented in the new core; the running application uses it after K4. Hosts open the store with a shared lock and immediate transactions. |
| S2 | Each root Session and its descendants execute in at most one host. Ownership is an operating-system lock per root, released automatically when the host exits or crashes. | implemented in the new core; the running application uses it after K4. `Ownership.TryClaim`; the takeover test kills the owning process. |
| S3 | Startup recovery, scheduling, and shutdown apply only to roots the host owns; an unowned root with interrupted work is recovered when a host claims it. | implemented in the new core; the running application uses it after K4. Recovery and loops apply only to claimed roots. |
| S4 | SQLite access tolerates other writers (busy timeout, immediate write transactions); backup, restore, and schema creation require exclusive store access and are refused otherwise. Hosts keep no durable state; any host can continue a Session from storage alone. | implemented: busy timeout, immediate transactions, stateless hosts; backup and restore take the store lock exclusively (`Galatea.Agent.Backup`); the running application uses it since K4d. |
| S5 | Clients show when a Session is owned by another host and offer read-only inspection or attachment to that host's endpoint; discovery lists each live host. | implemented: every host publishes `hosts/<instance>.json` and holds `hosts/<instance>.lock` for its lifetime (`BackendDiscovery.publish`, `Publication`); readers list live hosts and remove records whose lock is free (`BackendDiscovery.list`). A claim records the host's instance beside the root lock (`Ownership.Holder`). Snapshots carry `owner_host` when another live host runs the Session; the Tui marks it "Runs in another host" or "Read-only" and names the owner in details; a request that needs the Session is refused with the owner and `galatea open <instance>`. `galatea open [instance]` selects one of several shared hosts by instance prefix and lists them when the choice is ambiguous (`BackendDiscovery.select`). `backend.json` is removed; the Protocol stays version 7 within this unpublished change. Tests: `BackendDiscoveryTests` (registry, stale removal, selection), the second-host transport test, the chrome owner test; `check` passes. Limit: snapshots of a Session another host runs are current when read and do not stream that host's changes; the Tui does not switch hosts itself. |

### Claude-baseline redesign

Decisions 2026-11-20, using Claude Code's local design as the baseline: one append-only message tree per Session, first-class workspace tools under permission rules, and few fixed limits.
These items follow the merge of the items above. They change store format (one new version) and protocol version.

| id | requirement | status |
|---|---|---|
| M1 | Each Session stores one message tree (`messages` with `parent_id`); the Session points at its head. Rewind and fork branch from an earlier message. Separate path, item, active-context, envelope, and cut tables are removed. | implemented in the new core; the running application uses it after K4. |
| M2 | One `tasks` row holds each tool invocation or child agent: state, permission decision, output file, and outcome. `calls` and `observations` are replaced. | implemented in the new core; the running application uses it after K4. |
| M3 | Compaction appends a summary message that marks a boundary; active context is the walk from the head to the latest boundary. Automatic compaction runs near the model's context limit; instructions and notes are re-supplied after it. Queued input joins the next boundary through a flag. | implemented in the new core; the running application uses it after K4. |
| M4 | Store tables are Sessions, messages, and tasks; files live under each Session directory. Nothing is deleted automatically (decision 2026-11-20). One format version covers M1–M4. | implemented in the new core; the running application uses it after K4. |
| W1 | Built-in host workspace tools `read`, `edit`, and `write` resolve paths under the Session working directory and follow permission rules; search uses shell. Large tool results are saved and read back through `read` with a short preview. Revised 2026-11-20 from the official tools reference, where `Glob` and `Grep` are absent by default on Linux, macOS, and WSL. | implemented in K4b: `read`, `edit`, `write` resolve under the working directory or Session files and follow permission rules; search uses shell. Large results are saved with a preview by the core. |
| W2 | `shell` runs on the host by default under permission modes and allow, deny, and ask rules; Docker Sandbox is an optional execution backend. The `unrestricted` flag and per-stdin review are removed. | implemented in K4b and K4d: `shell` runs on the host by default under permission modes and rules; a configured Docker Sandbox is the optional backend and its commands are `Sandboxed`. The `unrestricted` flag and per-stdin review are gone from the new path; the old code is deleted in K5. |
| W3 | Permission modes (`Default`, `AcceptEdits`, `Plan`, `Auto`, `Bypass`) and deny, ask, allow rules replace per-tool authorization modes. `Auto` uses one classifier request per undecided call and ships with the core (decision 2026-11-20). | implemented: modes, configured `permissions` rules, and `Auto` classification (`AutoClassifier.ofModel` in `AgentBackend`) run in the application. Saving a rule from a prompt is added in N3. |
| C1 | Session state converges to idle, running, waiting for user, and closed. Interrupt stops the current model step; background tasks stop only by task stop, stop all, or close. Pause, budget pause, restart suspension, cancel boundaries, and Goals are removed (decision 2026-11-20). | implemented: the core derives the four states (`Loop.sessionState`) and Protocol 7 exposes them as `idle`, `running`, `waiting`, and `closed` (K4e). |
| C2 | Budget is post-hoc accounting: a Session whose recorded spend reaches its budget starts no new model step. Reservations and per-call charges are removed. | implemented in the new core; the running application uses it after K4. |
| C3 | Count limits that protect no resource (`maxRootSessions`, `maxPendingInputs`, and similar) are removed. Output tokens and context window come from the model catalog. Shell accepts a per-call timeout (default 2 minutes, maximum 10 minutes); a command reaching its timeout continues as a background operation. Inline output keeps about 30,000 characters and saves the rest with a preview. Provider response bounds apply per event and scale with output tokens. | implemented with a recorded scope change. No count limit remains except the MCP pagination bound (4,096 items, protects memory against endless pages) and the local client cap. Unused `HostLimits.operationTimeout`, `inlineResultBytes`, and `modelEnvelopeBytes` and `ProviderConfiguration.maxEnvelopeBytes` were removed. Inline output keeps 30,000 characters (`HostConfig.inlineChars`); response bounds are per event and scale with output tokens (`RequestModel.bounds`). Scope change 2026-11-20: (1) the bundled catalog has no context-window or output-token data and inventing values would be wrong, so both stay in `model.context_window` and `model.max_tokens`; (2) every call already continues in the background after its inline wait (K6, shell 10 seconds), so `timeout_ms` is an optional hard bound with no default or maximum; without it a command runs until it ends or `task_stop`, close, or host exit stops it, as background commands do in Claude Code. `ToolAdapterTests` pass. |
| Q1 | Tests named after refactor rounds, tests that assert documentation text, and long scenario scripts are replaced by table-driven `update` tests and pure-module tests; PTY tests keep a small smoke set. | implemented with a recorded scope change: refactor-round files are renamed by subject (`ClientArchitectureStateTests` to `ClientTransitionTests`, `TuiRedesignTests` to `ClientRenderingTests` with `TUI-0x` prefixes removed, `ClientUxCompletionTests` to `ClientJourneyTests`) and test lists are named by subject (`tool adapters`); no test asserts documentation text; the PTY suite is two smoke journeys. Scope change: long scenario scripts were not converted to table-driven `update` tests, because they exercise real presentation and focus behavior that pure transitions do not cover, and conversion risks losing that coverage without a measured benefit. `check` passes. |
| Q2 | Documentation is consolidated to about six documents; `status.md` lists only gaps. | implemented with a recorded scope change: `docs/` holds nine documents instead of fifteen: `agent`, `configuration`, `execution`, `providers`, `client`, `terminal-client`, `testing`, `avatar`, and `status`. Terminal interaction and the avatar keep their own documents because they own distinct contracts and build procedures. `status.md` lists gaps, verification, and this inventory. |

### Minimal core

Decision 2026-11-20: rewrite Runtime as a minimal core derived from first principles; [Architecture](../ARCHITECTURE.md#derivation) now holds that design.
The K phases deliver M1–M4, C1, C2, S1–S4, and B17, and remove the mechanisms listed in that proposal.
Implementation starts after the proposal is reviewed.

| id | requirement | status |
|---|---|---|
| K0 | The core interface proposal is reviewed and its open questions are answered. | implemented: proposal revised with the 2026-11-20 decisions (no Goals, no automatic deletion, `Auto` now, background tasks, stateless compute over shared storage). |
| K1 | Core types and pure `Context` and `Permissions` modules exist with property tests. | implemented: new assembly `src/Galatea.Agent` (Types.fs, Context.fs, Permissions.fs) with `tests/Galatea.Agent.Tests` (16 tests, including FsCheck properties: deny decides in every mode, Plan never allows edits or commands, only Auto classifies). Source-check rule forbids other Galatea layers. `unit` and `lint` pass. |
| K2 | The three-table store, per-root ownership, recovery, and Session-directory files work across processes. | implemented: `Store.fs` (three tables, immediate write transactions, busy timeout, schema `user_version`, client-ID idempotency, queued input, Session directories, explicit delete) and `Ownership.fs` (per-root OS lock, `Recovery.recover`). 8 integration tests use two independent store instances on one directory; a separate-process crash and takeover test is part of K3. `full` and `lint` pass. |
| K3 | The Session loop, background tasks, and host pass fake-provider tests for interrupt, task completion notifications, permission prompts, `Auto` classification, recovery, compaction, delegation, retry, and takeover by another host. | implemented: `Adapters.fs`, `Classifier.fs` (`AutoClassifier`), and `Host.fs` (Session loop, background tasks, permission prompts, `Auto` classification, compaction with the pending request kept, ContextLimit compaction retry, provider retry, child agents, stop, close, rewind). `HostTests.fs`: 15 e2e fake-provider tests and a separate-process crash and takeover test; ten repeated runs and a sequenced run pass; `check` passes. Not yet in the core: fork across Sessions and `ask_user` (planned in K4). |
| K4 | Providers, tools (including `read`, `edit`, `write`), host, transports, Protocol, and Tui run on the new core. | implemented: K4a–K4e. The running application uses only `Galatea.Agent`; `check` passes at the K4e revision. |
| K4a | `src/Galatea.App/Providers/` implements `ModelAdapter` for every provider kind with ported protocol tests; the old `Model/` path keeps working until K5. | implemented: `src/Galatea.App/Providers/` (ProviderAdapters.create, Responses, Messages, Chat dialects, transport, wire). Unknown stop reasons keep their raw value (`StopReason.Other`); per-event and output-scaled response bounds. `LegacyAuth.fs` bridges the old ChatGPT credential error type until K5. The subagent stopped at its token quota before running `unit` and `full`; the coordinator ran them after merge. Merged; `check` and `lint` pass. |
| K4b | `src/Galatea.App/Tools/` implements `read`, `edit`, `write`, `shell` (host default, Docker optional), MCP, and skills as `ToolAdapter`s with tests. | implemented: `src/Galatea.App/Tools/` (ToolInput, FileTools, ShellTool, McpToolAdapters, SkillTool, ToolSet) with 24 tests including FsCheck properties. `ToolAdapter.target` takes a `ToolScope`; Session files are readable without a prompt and are not editable without one. Duplicates of `McpTools.fs` helpers are removed in K5. Merged; `check` and `lint` pass. |
| K4c | `src/Galatea.App/Backend/` serves the existing client protocol on `Galatea.Agent.Host`, with permission configuration and backend tests. | implemented: `src/Galatea.App/Backend/` (AgentBackend, BackendProjection, BackendPresentation, BackendContent, AgentInstructions) serves the existing protocol on `Galatea.Agent.Host`; `permissions` configuration added. Core additions ported onto the pure-transition host: `Store.Log`, caller-chosen Session IDs (refused as Results), `Host.Owns`, `Host.State` (`Loop.sessionState`), `Host.Compact` (`HostState.tryBegin`). The subagent stopped at its token quota before two self-review fixes it had planned; their content is unknown and the merged code was reviewed and tested by the coordinator. Merged; `check` and `lint` pass. |
| K4d | Program uses the new backend by default; providers, tools, and backend are wired; `check` passes. | implemented: Program runs `AgentBackend` with `Composition.services` by default; the transitional switch is removed. The 7 host-process failures were resolved: the backend emits `Reply` for assistant turns; headless completion waits for model steps, not background tasks, which end with the process (Claude `-p` semantics, `Host.WhenStepsIdle`); a stop signal during startup is a clean exit and started MCP processes are closed; commands in a Docker Sandbox are `ToolKind.Sandboxed` and run without a prompt except in Plan mode or under a rule (Claude sandbox auto-allow); tests that read the old store now read `<data>/agent` and check released ownership; the pause test checks that the removed control answers a problem. All 15 host-process tests and `check` pass. |
| K4e | Tui removes panels and controls for removed features (Goals, pause, budget pause, old approvals) and adopts derived Session states. | implemented: Protocol version 7. `ControlRequest` is `Cancel`, `Close`, `Compact`, `Rewind`, `Fork`, `Budget`, `Bind`; `SessionRunState` is `Idle`, `Running`, `Waiting`, `Closed`; Goal snapshots and Goal types are removed. Tui deletes `GoalPanel`, Goal edit state and actions, pause and resume commands, the withdraw action, and the unused `ChoreographyState.Failed`; the Budget tab replaces Goal; badges read "Waiting for you" and "Closed"; the Sessions filter has four states. Goal-specific tests were removed and the rest updated to the new labels. `check` passes (unit 735, integration 302, e2e 23). Not run: manual terminal acceptance. |
| K5 | The old Runtime, Goals, retention, and their tests and documentation are deleted; the new store format rejects old stores. | implemented: `src/Galatea.Runtime`, `tests/Galatea.Runtime.Tests`, `tests/Galatea.Core.Tests`, and `tests/RuntimeFixture.fs` are deleted; the solution holds `Galatea.Agent` and `Galatea.App`. Remaining users were moved: `StrictJson` and the `Utf8`, `ContentDigest`, `Canonical`, image-detail, and provider-fault types live in App (`StrictJson.fs`, `Text.fs`); old provider helpers and `ToolContracts`, `ShellCommands`, `ShellContracts`, the old Skills adapter, and the old workspace capture path are removed; `ShellProcess.fs` keeps the process launcher; `Config` drops nine dead fields (`limits`, `tools.host_execution`, and `tools.approval` are refused as unknown). Backup and restore use the new store (`Galatea.Agent.Backup`: exclusive store lock, SQLite backup API, Session directories; restore never overwrites). Old-mechanism tests were removed and transport tests ported. `check` and `lint` pass. Source is 68,831 lines (82,255 at `7b61594`); tests are 61,700 (89,978). Residual: `Providers/LegacyAuth.fs` bridges the ChatGPT credential modules' `ProviderFault` to the core `ProviderError`. |
| K6 | Every tool call, including child agents, runs as a background task with an output file; a call not finished within its inline wait returns a task handle, and completion appends a notification that wakes the Session. | implemented in the new core; the running application uses it after K4. Calls not finished within their inline wait reply `Started`; completion queues a task notification and wakes the Session (`Host.launch`, `Host.reply`). |

### Follow-up after the core rewrite

Decision 2026-11-20: finish the items with direct user value or contract value; leave behavior-neutral refactors (T1–T4) for the next change in their area; drop P1.

| id | requirement | status |
|---|---|---|
| N1 | The `history_limit` notification, a leftover of removed retention, is removed from Protocol, backend, Tui, and tests. | implemented: removed from `Notification`, its codec, the backend snapshot sequence, Tui feedback (`FeedbackOwner.HistoryLimit`), and five tests; transport tests now wait for the Session snapshots. App unit (625) and transport (31) suites pass. |
| N2 | A client can switch a Session's permission mode (`default`, `acceptEdits`, `plan`, `auto`, `bypass`); the terminal client offers it as a command, and the Session snapshot shows the current mode. | implemented: Protocol `SessionPermissionMode`, `BindingSnapshot.permission_mode`, and `BindingRequest.permission_mode`; `Controls.bind` applies it and `PermissionModes` maps it to the core. The terminal client adds **Permission mode** (`ClientAction.CyclePermissionMode`: default → accept edits → plan → auto → default; bypass only by configuration) and labels non-default modes in the horizon. Shift+Tab stays focus navigation, unlike Claude Code. Tests: request round-trip, backend bind and snapshot, Tui cycling, chrome label; App unit (627) and integration (226) pass. Not run: real-terminal acceptance. |
| N3 | A permission prompt offers "always allow" for the call's tool and target; accepting saves an allow rule in the user configuration and applies it to later calls without a restart. Project files still cannot grant authority. | implemented: `Permissions.suggest` and `Permissions.format` in the core; the prompt lists `Always allow` with the rules it adds (`BackendProjection.question`); `Answers.decide` returns `Approval`; `AgentService.AllowAlways` appends to `permissions.allow` through `ClientSettings.addAllowRules` (shared atomic replace) and swaps the live rules read by the host. A FsCheck property found that a compound command needed one rule matching every part; `Permissions.decide` now requires each part to match some allow rule, as Claude Code does. Tests: suggestion properties and examples, the end-to-end always-allow test, and the updated prompt test; core (55) and backend suites pass. |
| N4 | An `ask_user` tool lets the model ask the user a question with optional choices through the existing question and answer channel; the answer returns as the tool result. | implemented with a recorded design choice: `ask_user` is a core built-in (`Harness`, never prompted). Its call becomes a `Waiting` task that replies `Started`, and `Host.Respond` settles it, so the answer returns as the task notification instead of blocking the step, consistent with K6. `Loop.askUser` validates arguments within client display bounds; the backend projects the question and routes answers (`Approval.Reply`); the bundled instructions point the model to `ask_user`. Tests: two core e2e tests (Plan mode, refusal through `Answer`, invalid arguments) and one backend e2e test; core and backend suites pass. Not run: real-terminal acceptance of the question panel. |
| N5 | The client protocol has a machine-readable contract: a JSON Schema exported from the protocol types and checked in CI, stable error codes on `problem`, and a version handshake of a major version plus a capability list instead of exact version equality. | implemented with a recorded scope change: `ProblemCode` (`invalid_request`, `refused`, `too_large`, `unavailable`, `internal`) is required on every `problem` and assigned at each construction site; `ProtocolSchemaTests` generates `src/Galatea.App/Protocol/protocol.schema.json` from the 48 wire records with `JsonSchemaExporter` (wire values as enumerations, required members, no additional properties) and fails on drift. Scope change (decision 2026-11-20): the version stays an exact match and both sides keep strict decoding. A major version with capabilities only helps when clients ignore unknown members, which departs from the strict-decoding rule in AGENTS; the only client ships in the same binary as the host, so it has no consumer yet. Revisit when the first separately released client is planned: tolerant decoding of host messages, then a major version with capabilities. `check` passes. |
