# Implementation status

This page records implementation gaps, compatibility and deployment limits, and verification boundaries.
[Architecture](../ARCHITECTURE.md) and subsystem documents own the contracts and behavior descriptions.
Git history records changes. Keep this page understandable from a fresh checkout.
Update this page when a gap or qualification boundary changes.

## Design transition

The store uses format 12. The host protocol uses version 5.
Clients reject missing or incompatible host versions.
Stores require the exact current schema and store format version.

No automatic migration or importer exists; incompatible stores are rejected without modification.
Retain the matching build for old history, or select a fresh data directory.

## Runtime and storage

- Root Sessions support rewind and fork at retained initial user-message boundaries.
  Both create a successor path that references an earlier prefix; previous paths remain stored.
  Navigation to abandoned paths and path-metadata collection remain unimplemented.
  A query-work fixture checks that unrelated Sessions do not increase selected-path traversal work.
  A fork can also select the current prefix when tool pairing is complete.
  Mid-turn guidance cannot be selected independently.
  Double Esc and **Edit previous prompt** (`Ctrl+P`) open the turn picker; **Fork conversation** (`Ctrl+P`) branches the current conversation.
  With no active interaction, Esc interrupts running work and preserves the draft.
  Pause, Resume, Stop, and Compact execute directly; Close retains confirmation.
  Accepted prompt edits restore complete text and saved attachments through scoped capture tokens.
  Unconfirmed edits remain in the turn picker; repeating **Fork conversation** confirms an unconfirmed fork without creating another branch.
  Prepared image parts cannot currently be restored into the composer.
  Keyboard fixtures provide automated evidence; human real-terminal acceptance remains separate.
  Missing retained source data prevents selection instead of reconstructing it from a later summary.
  File rollback, workspace snapshots, and branch merging remain outside these controls.

- Dispatch and work queries read execution facts in single transactions, independently of display labels.
  Session notifications are coalesced before snapshot construction; unchanged scheduler visits emit no update.
  Fixtures cover calibrated estimates, usage anchoring, and native replay costs. The replay tests use an independent pairwise span oracle.
  Live-provider tokenizer agreement and end-to-end gains in latency and allocations remain unmeasured.
- Operations can outlive their deadlines. Runtime tracks occupied capacity but cannot guarantee that external work stops.
  Bounded shutdown waits report unfinished work; they do not prove cancellation completed.
- Real Docker command termination is unqualified.
  After a Session ends, its model tools cannot collect remaining shell output.
- Shell command sessions live in backend memory. A restart ends every command and discards its output.
  macOS and Windows shell execution terminates the process tree without descendant containment and remains unqualified.
- Backups preserve history, content, and notes, not workspace contents or external process state.
  Shell commands end with the backend, so backups hold no shell state.
- Compaction fixtures cover budget accounting, replacement estimates, retention of original messages, oversized requests, and stale context notices.
  Real-model handoff quality and cost improvements remain unqualified.
- Goal completion records model judgment. Checks and reviews do not lock shared files or certify their future state.
- Content collection waits for active preparation and unsettled work to finish.
  The optional content capacity limit refuses new bytes while protected objects occupy that capacity.
  It does not bound database metadata, notes, or unavailable files awaiting deletion.

The provider name `openai-chatgpt-lite` is rejected; configuration has no capability overrides.
Use `openai-chatgpt` for subscription access. `openai-chat` endpoints must accept developer instructions and `max_completion_tokens`.

## Tools and providers

- Explicit DeepSeek Chat and Responses kinds share the existing codecs with provider-specific instruction, token, and thinking rules.
  Local protocol fixtures cover request rendering, streaming, and retained thinking; live-provider behavior remains unqualified.
  DeepSeek beta strict mode and server tools are not implemented.

- Shared authorization wraps all activated tools. Backend policy selects allow, deny, review per invocation, or explicit task authority.
  MCP tools default to individual review; built-ins retain their configured authority.
  Root task grants survive compaction. Children inherit them; root Stop, root Close, backend restart, or changed authority prevent reuse.
  Generic task grants cover the configured tool's complete service boundary, not inferred per-file or per-recipient restrictions.
  Service-specific narrower grants and automatic Docker resource reconfiguration remain unimplemented.
  Review and manual approval share the existing cancellation, provider-budget, presentation, and atomic-consumption lifecycle.
  Durable review metadata stores each approval state under a stable key; the wire version is unchanged.
- Optional `tools.host_execution` adds review and backend execution within one Session-bound shell invocation.
  Host commands require explicit unrestricted account access; native resource sandboxing has been removed.
  Requests without `permissions: {"unrestricted": true}` fail decoding and cannot enter approval or execution.
  Docker Sandbox mounts and network policy define the fixed resource scope.
  Galatea binds a pre-created sandbox; automatic provisioning and per-Session sandbox selection remain unimplemented.
  `tools.approval` defaults to isolated model review; `user` retains manual approval.
  Review invocations use provider concurrency limits, budget reservation, and actual usage accounting.
  Ordinary and review providers share physical-task capacity; timeout does not free a still-running provider slot.
  Insufficient required context or invalid output prevents approval.
  Changed guidance or Goal definitions refresh model review within shared attempt, time, and token budgets; changes after final review refuse execution.
  Manual answers bind the exact action independently of later messages; pause delays consumption until resume.
  Requests expire on stop or backend restart. Host stdin and EOF receive independent review within the launch scope.
  Fixed reviewer operations inspect workspace files through directory-bound descriptors; normal inspection rounds do not consume retry attempts.
  Each review has fixed budgets of three evidence attempts, 90 seconds, and a 262,144-token reservation.
  Manual questions support complete bounded stdin and launch text through wire protocol version 5.
  Host bodies and approval reasons use payload retention; issued launch arguments remain protected until Session closure.
  Docker manages destination-based network policy; Galatea does not mutate those rules. PTY interaction remains unimplemented.
  Local fixtures exercise restricted-request refusal, stdin approval, reviewer inspection, denial, cancellation, Session boundaries, and host command control.
  Host execution fixtures pass on Linux arm64 in a container; macOS, Windows, Linux x64 outside CI, and live-model review behavior remain unqualified.
  Reviewer file inspection needs `openat2` (Linux 5.6 or later); without it, inspection fails and the review refuses execution.


See [provider contracts](providers.md) and the [tool interface](tool-interface.md) for supported behavior.

- Retained content reads and Goal observation citations now span all Sessions in the same store.
  `open` still requires a known digest or entry ID; it does not discover or search Sessions.
  Sandbox activation does not provision a read-only history mount.
  Direct live SQLite reads through Docker mounts remain unqualified, including WAL and shared-memory visibility.
- Workspace `open(path)`, `search`, and `apply_patch` have been removed.
  Use sandbox shell for text reads, searches, and edits, including `git apply` for unified diffs.
  `view_image` executes through the configured sandbox.
  Existing tool calls are not rewritten or replayed.
  Remove `search` and `apply_patch` from old selections; select `view_image` only when a sandbox is activated.
  Host application-data notes remain preserved; configure notes inside the sandbox workspace for model access.
  Local fixtures cover image reads through simulated Docker and explicit test-only host execution.
  They also cover bounded reads, cancellation, sandbox policy refusal, and image-capability refusal.
  Sandbox activation fixtures reject linked workspace and application-data paths, including linked ancestors, before invoking the CLI.
  Image fixtures cover decoding, GIF normalization, detail persistence, and Codex-compatible dimension budgets.
  They check output formats, JPEG quantization and 4:4:4 sampling, lossless WebP transparency, all eight EXIF orientations, and RGB ICC preservation.
  Resizing, orientation, and encoding use SkiaSharp; sampled pixels and encoded bytes can differ from Codex.
  The application does not implement a separate resampler or require pixel equality with Codex.
  The decoder still reduces 16-bit PNG channels to 8 bits before resizing; Codex retains 16-bit precision through resizing.
  Re-encoding retains readable original RGB ICC data without forcing sRGB conversion.
  Fixtures cover omission of unreadable source ICC metadata and propagation of encoded-container errors.
  EXIF orientation is applied to pixels; source EXIF metadata is not preserved.
  Image capabilities resolve automatically from a bundled catalog and compatibility defaults; configuration cannot override them.
  Fixtures cover model changes, unknown models, and custom endpoints.
  The image tool always advertises optional detail; tool execution, request estimates, and providers share its selection rule.
  Remote catalog refresh is not implemented; bundled metadata changes with application updates.
  Codex Code Mode and environment selection arguments are not implemented.
  Real Docker workspace, network isolation, and image execution remain unqualified by those fixtures.

- Live-provider acceptance remains unqualified, including SIWC browser login, account eligibility, and subscription inference.
  Protocol fixtures do not establish backend acceptance or complete API feature parity.
  Fixtures cover native error classification, partial-stream failures, and accounting after restart.
  Request-size failures and confirmed context rejections have separate recovery behavior.
  Fixtures also cover split SSE byte order marks, repeated output indexes, malformed metadata with valid usage, and terminal-error diagnostics.
  Handshake fixtures distinguish failures before submission from uncertain HTTP fallback and WebSocket requests.
- Messages server-tool continuation through `pause_turn` is unsupported and fails explicitly.
  Optional server tools, Responses multiplexing, and `generate=false` prewarming remain unimplemented.
- `shell`, `delegate`, and `skill` schemas express per-operation fields through shared contract definitions.
  The retained content tool derives permitted top-level fields from its declaration.
  Adapters still validate field values and nested objects.
- Request diagnostics retain dispatch estimates and expose a client protocol query.
  Exact historical provider requests and a dedicated terminal diagnostics view remain unavailable.
- Structured questions support keyboard choice selection and free-text answers through a dedicated terminal panel and the client protocol.
  Real-terminal acceptance of this question panel remains unqualified.
- SIWC account selection, consent, model discovery, and sign-out use CLI commands and explicit registration files.
  Integrated TUI account controls and automatic model pickers remain unimplemented.
- SIWC credential transfer to self-hosted VMs has no dedicated import command.
  Browser sign-in requires a callback reachable on the browser's own computer.
  SSH and headless Linux login display [manual forwarding steps](operations.md#sign-in-over-ssh) without starting a browser.
  Real SSH forwarding and browser authorization remain unqualified.

## Client architecture

The [client architecture](../src/Galatea.App/Tui/README.md) and [terminal scope](terminal-client.md#scope) define required behavior and optional extensions.

- WebUI, separately packaged clients, and generated cross-language contracts are unimplemented.
  Framework replacement and language migration have no comparative benchmark; they remain conditional options.
- Protocol errors contain text and request correlation, without stable machine-readable error codes.
- Host approval and execution share one command entry with separate backend review state and execution results.
  Structured decisions survive reconnect and history loading; reviewer purpose is explicit metadata.
  Automated projection and terminal-frame fixtures cover updates, narrow layouts, retained decisions, and Color Off.
  Real-window acceptance of these approval views remains unqualified.
- History search matches serialized retained record text.
  Each request scans at most 128 records; a continuation cursor can accompany an empty result page.
  Paging sorts record identities before reading payloads and batches dispatched-input associations.
  Database selection cost still grows with retained history; no fixed history-read latency is qualified.
  Decoded-value search, external content bodies, and precise UI match locations remain unqualified.
- Binary or undecoded attachments expose only the latest loaded byte slice; completeness feedback across readers remains unqualified.
- Ordinary key events carry no reliable paste identity.
  Timing-based paste detection and folded-paste editing are outside the required scope.
- Shell output sharing has a message-size limit below the combined capture limit; oversized results remain local and the refusal is visible.
  See [local shell commands](terminal-client.md#local-shell-commands) for the sharing boundary.
- Some generated labels still contain Unicode punctuation when simple symbols are selected.
  Automated unit, interaction, and Linux PTY fixtures cover the dark/light five-tier surface palettes with Phosphor Teal selection contrast, borderless VFD top header, `75%` compaction-threshold context/token horizon gauge without currency estimates, pure-CPU Braille oscilloscope fallback, `74`-column prose lane, active 4-line / completed 1-line dynamic audit spines, compacted-context seams, zero-modal inline `DockedGate` bars (`Question` with `Alt+Enter` approval interlock, in-place `Rewind` with `Alt+F` fork, `Rename`, `Close`), responsive right Inspector drawers (`>= 108` columns) versus full-height sheets (`< 108` columns), wide-screen Live Rack and subagent strip (`Alt+1..9` / `Alt+0`), dual-pane `Ctrl+P` omni-palette, and borderless `LeftStage`/`TopCameo` avatar stage (`>= 132` column co-reading gaze and `/` or `Ctrl+P` diagnostics toggle).
  Glyph width, font fallback, contrast, clipboard interoperability, and accessibility still require real-terminal acceptance.

### Terminal rendering and performance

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

- Workspace configuration supplies only documented Session defaults and cannot activate providers or tools.
  Parent-directory discovery, project trust registries, and hooks are unavailable.
  Skills load from installed directories; plugin support is limited to the [tool contract](tool-interface.md).
- Delegation shares workspace directories and inherits tool selections; the parent coordinates concurrent edits.
- Shell uses the configured Docker Sandbox permissions, including writable `.git` when that directory is writable in the sandbox.
  See the [deployment checklist](../SECURITY.md#deployment-checklist) for mitigation.
- User `!` commands require the documented Linux [process-owner capabilities](sandbox.md#host-side-adapters).
  The Windows detached-process path compiles but lacks execution acceptance; macOS is unsupported for this path.

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines automated checks.
They cover execution, persistence, recovery, tools, provider protocols, client state, and terminal behavior using fixtures and local processes.
Regression fixtures cover completion target mismatches, running-tool and waiting-Goal filters, and delegation argument refusal before dispatch.
Client fixtures cover independent history synchronization, search, and details, including requests sent through the general submission path.
Mailbox and client-owner fixtures cover producer backpressure, independent input capacity, preference coalescing, cancellation, and late results after shutdown.
Runtime signal fixtures cover changes during sampling and independent waiter cancellation.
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
| Discovery permissions | Unix permission and link fixtures exercised on Linux and macOS. Windows ACL paths require platform execution. |
| Terminal output cancellation | Unix exercised; Windows synchronous I/O cancellation remains unqualified. |
| Native avatar | Local discrete GPU through WSL/D3D12. Windows and macOS execution remain unqualified. |
| GPU checks | Fitting oracle, synthetic scenes, fixed-sequence output comparison, and native-thread cleanup on that local environment. |
| Shell | Local process fixtures with a test Docker CLI. Real Docker deployment and termination remain unqualified. macOS and Windows execution paths are not qualified on their own platforms. |
| Providers | Fake servers and protocol fixtures. Earlier live runs predate the current code. |

These checks do not establish real-model recovery quality, task-quality gains, provider reliability, or physical terminal refresh rates.
Keep only qualification boundaries here; detailed measurements belong in separate run reports.
Referenced reports must be committed or published as accessible CI artifacts.

## Outstanding acceptance

Prioritize the selected operating system, terminal, provider, and enabled execution environment.
Use the [required terminal journeys](client-acceptance.md#real-terminal-acceptance) for local acceptance.

- Qualify live-provider compatibility, reliability, cost, and latency. Paid runs require separate authorization and a concrete budget.
- Compare Goal continuation and verification strategies through task evaluation.
- Qualify real Docker deployment and command termination.
- Run platform checks for each claimed operating system and GPU environment.
- Check startup, recovery, selection, copying, scrolling, resize during streaming, IME, clipboard, colors, focus, and readability in the selected terminal.
  Screen-reader support requires qualification for each claimed combination.
