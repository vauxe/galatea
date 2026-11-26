# Implementation status

This page records current compatibility baselines, known limits, deferred work, and verification boundaries.
Design and behavior contracts live in [ARCHITECTURE.md](../ARCHITECTURE.md) and the subsystem documents; Git history records past changes.

## Compatibility

- Both `agent.sqlite` and `channels.sqlite` use SQLite `user_version` 1 as the clean pre-release baseline. Older development stores require a fresh `GALATEA_HOME`.
- The old inline provider configuration requires conversion to a named `providers` entry.
- The unpublished client protocol carries no version number. The host and terminal client ship together and decode JSON strictly on both sides.

## Agent core

- Sessions are never deleted automatically; use `galatea delete <session> [--force]` or the `delete_session` request to remove a Session subtree.
- The background host inherits the environment, including provider credentials, of the process that started it. Run `galatea stop` before relaunching to pick up changes.
- A Session waiting for user input keeps the background host alive indefinitely. The one-shot print client cancels a turn that opens an interactive gate.
- Budget enforcement is post-hoc: one model step can exceed the configured limit, and usage omitted by a provider is not charged.
- Compaction quality and cost depend on the model's summary; real-model handoff quality is not yet qualified.
- Interrupted external effects are reported as `Unknown` rather than inspected or replayed automatically.

## Tools and providers

- File tools run on the host under the backend account and permission rules.
- Tool reload applies to the mounted catalog and open root Sessions. A subprocess keeps the environment it received at launch.
- Linux sandbox mounts and network isolation are tested with bubblewrap. A shell can fail to start if a host socket disappears while bubblewrap prepares its mounts. The offline seccomp filter supports x86-64 and arm64. macOS Seatbelt execution still needs a host run.
- Background shell commands end when the host exits. Recovery marks them `Unknown`, while their output files remain readable.
- Third-party Chat Completions endpoints and live providers—including ChatGPT browser login, account eligibility, subscription inference, and SSH port forwarding—are not yet qualified.
- ChatGPT account selection, consent, model discovery, and sign-out are CLI-only (`galatea auth`); the terminal client has no account controls.
- Image capabilities come from a bundled catalog without remote refresh or config overrides.
- Messages server-tool continuation (`pause_turn`) is not implemented; the adapter accepts the stop reason as `Other("pause_turn")` without continuing server tools.

## Client

- The terminal edits profiles and manages peer groups, coordinated groups, and DMs through the client protocol. The terminal channel view supports member streams, scoped questions and approvals, and navigation into private Sessions. See [Channels](terminal-client.md#channels).
- Committed channel messages and cursors survive restart. Pending channel wakes and reply scopes are held in memory and do not replay after restart. Startup removes any isolated input that was still waiting to attach.

- The TUI edits all seven backend configuration sections through versioned settings requests and can reload MCP mounts and Skills. One-shot print runs and interactive continuation use the same shared host. Session snapshots include the profile name. They do not carry the raw prompt flag or original instructions, so the Settings drawer marks both fields as set at creation once the Session is live. The HTTP transport and Web UI remain unimplemented.
- Attachments without displayable text appear as references; the terminal loads full retained text incrementally.
- `@path` completion reads the local working directory, so it assumes the client runs on the same machine as the host.
- Ordinary terminal key events carry no reliable paste identity; timing-based paste detection is out of scope.
- Shell output sharing has a 64 KiB message limit below the capture cap; oversized output stays local with a visible refusal.
- Glyph width, font fallback, contrast, IME composition, and screen-reader accessibility still require real-terminal acceptance. Clipboard helper fixtures cover bitmap, copied image file, and copied pathname selection, validation, and staging. Interoperability with real Wayland, X11, macOS, and Windows clipboards remains unqualified.
- Loaded-history reflow and large Markdown tables can delay layout. No end-to-end latency budget is qualified yet.
- A blocked terminal can prevent escape-based mode restoration on exit even when OS terminal settings are restored. Cleanup on terminals without mode reporting or private mode save/restore is not yet qualified.
- Terminals without color-scheme notifications keep their startup colors until restart.
- The non-Linux alternate-case highlight branch in `ClientPathPickerTests` still needs execution on macOS.

## Terminal rendering and avatar

- Avatar presentation is terminal-only and disabled by default. See [Terminal avatar](avatar.md) for setup and [Avatar architecture](avatar-architecture.md) for rendering details.
- Built-in material inference and studio shading target anime-style humanoid PMX models with common Japanese bone and expression names. Alternate bone naming, rest-pose retargeting, external HDR environments, and ray-traced reflection occlusion are not supported.
- Secondary motion is a bounded bone-spring and capsule solver rather than full MMD rigid-body physics; mesh collision, spring self-collision, and VMD camera or light tracks are absent.
- Single-map PCSS soft shadows are bounded by depth-map resolution and finite sample counts around tightly layered hair, neck, and collar geometry.
- The `auto` display mode chooses Kitty, Sixel, or Chars from reported capabilities, and Braille can be selected explicitly. Real-terminal acceptance across desktop terminals and fonts remains open for the current 86-glyph Chars atlas, Oklab Braille, Kitty, and Sixel paths.
- Studio reflections are prefiltered at native build time, but driver initialization and first submission still delay the first frame. GPU submission and readback run serially, and system-wide driver failures fall outside managed cleanup timeouts.
- Supersampled rendering and cell-pixel graphics output have only been exercised on a discrete GPU under WSL2 (plus Vulkan `llvmpipe` for `adaptive.wgsl` checks). Integrated GPUs and macOS native builds remain unqualified.

### Deferred avatar work

- Remove the unused `const float *vertices` parameter from `src/Galatea.App/Avatar/Native/wgpu-renderer.c` when the next native ABI change is verified on hardware.
- Merge the picking pass into the MSAA pass.
- Transfer Kitty frames as raw pixels via shared memory or files after real-terminal qualification.
- Overlap GPU rendering with readback and encoding.
- Replace analytic shader heuristics (hair strand modulation, sclera detection, facial SDF) with optional offline-baked per-model maps.
- Evaluate flatter shading presets for Chars and Braille modes after reviewing real-terminal captures.

## Deployment limits

- Project `.galatea/config.json` supplies Session model defaults only. Parent-directory config discovery, project trust registries, and project hooks are intentionally absent.
- Writable child directories are caller-managed. Concurrent writers need independent copies without file hardlinks to other workspaces.
- Linux isolates IP and abstract Unix sockets in a private network namespace. Pathname Unix sockets outside the masked directories that are created after launch or bound with a relative pathname can remain reachable. The application data directory is masked for the lifetime of the shell.
- macOS Seatbelt permits the host loopback interface. Loopback services share it with sandbox commands.
- On Linux, the shell sandbox overlays existing `.git/hooks` read-only, while other Git metadata inside the workspace stays writable. See the [deployment checklist](../SECURITY.md#deployment-checklist).
- User `!` commands use `setsid` process-group termination on Linux/WSL2 when available and process-tree termination as a fallback on macOS; macOS execution still needs a platform run.

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines the automated checks. The standard `check` target uses fake providers, local processes, and fixtures; it excludes `avatar-glyphs`, `avatar-native`, and `live` provider tests.

| area | current qualification |
|---|---|
| Managed build and test suites | Verified on WSL2 Linux with SDK 10.0.404 (`lint`, `unit`, and `full` including real PTY and Unix-socket IPC fixtures). Earlier full-suite runs also passed on macOS arm64 and Linux arm64 containers. |
| Shell sandbox | Bubblewrap mount and PID-namespace isolation verified on Linux/WSL2. macOS Seatbelt requires a host run. |
| Native avatar and GPU checks | Verified on WSL2 Linux with a discrete GPU (`avatar-native`, `check-renderer`, `check-stability`, `check-glyphs`, `check-lifetime`, `check-studio`) and Vulkan `llvmpipe`. Integrated GPUs and macOS remain unqualified. |
| Providers | Verified against local fake HTTP/SSE servers and protocol fixtures. Live-provider runs predate current code. |
| Terminal UI | Automated virtual-terminal and Linux PTY journeys pass; real desktop terminal, IME, clipboard, and screen-reader checks remain open. |

Automated checks do not establish real-model quality, compaction handoff quality, provider reliability, or physical screen refresh rates. Keep detailed benchmark or capture reports outside this file, and commit or publish them as CI artifacts before citing them in docs.

## Outstanding acceptance

Follow [real-terminal acceptance](testing.md#real-terminal-acceptance) for desktop terminal checks. Before claiming broad support, qualify:

- Live-provider compatibility, reliability, cost, and latency under an approved budget.
- Real sandboxed shell execution and termination on macOS (Seatbelt) as well as target Linux/WSL2 hosts.
- Native avatar builds and rendering on macOS and non-flagship GPUs.
- Startup, recovery, selection, copying, scrolling, resize during streaming, IME composition, colors, focus, and screen-reader behavior in each supported desktop terminal.
