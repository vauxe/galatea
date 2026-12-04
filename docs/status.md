# Implementation status

This page records compatibility baselines, known limits, and verification boundaries. Design and behavior contracts live in [ARCHITECTURE.md](../ARCHITECTURE.md) and the subsystem documents.

Protocol v2 changes the shared-host connection and stream-JSON format. Clients and hosts must use the same wire version. SQLite retains its version 1 storage baseline.

## Compatibility

- `galatea.sqlite` uses SQLite `user_version` 1 as the unified single-database store (combining Sessions, messages, tasks with structured facts, managed worktrees, and Groups). Opening a data directory that still contains legacy `agent.sqlite` or `channels.sqlite` without `galatea.sqlite` is refused so legacy Session files are never overwritten or deleted; back up or move legacy directories before starting fresh. Unknown future schema versions are rejected.
- Legacy inline provider configurations must be converted to named `providers` entries.

## Agent core

- Sessions are never deleted automatically; remove a subtree explicitly with `galatea delete <session> [--force]` or `delete_session`.
- The background host inherits its launch environment (including provider credentials), and a Session waiting for user input keeps the host alive indefinitely.
- Real-model compaction handoff quality and cost are not yet qualified.

## Tools and providers

- Tool reload refreshes the mounted catalog and open root Sessions, while running subprocesses keep their launch environment.
- The Linux offline seccomp filter covers x86-64 and arm64. macOS Seatbelt execution still requires a host run.
- Background shell commands terminate when the host exits and recover as `Unknown` (their output files remain readable).
- Third-party Chat Completions endpoints and live providers—including ChatGPT browser login, account eligibility, subscription inference, and SSH port forwarding—are not yet qualified.
- Wizard fixtures cover Step 3 sign-in with a copyable URL, an SSH tunnel command for remote sessions, and cancellation with `Esc` while the TUI stays active. They also exercise saved multi-account `auth_file` paths managed through `config.json` or **Providers** in `/config`. The separate `galatea auth login` flow prints its prompt to stderr.
- Provider image capabilities come from a bundled catalog without remote refresh or config overrides, and Anthropic `pause_turn` server-tool continuation is not implemented.

## Client

TUI redesign Milestones 1–5B are implemented: the native-canvas Composer Dock and trays, embedded-rule sheets, the four-step setup wizard (`galatea setup` and `/setup`) with the 3×3 silhouette companion roster and `key_file` support, Config and model-picker forms, panel external editing, unified browsers and Compact Docks, and the shared avatar director with 2D companion TUI, Config wiring, and pinned `companions-v1` GitHub Release downloads (verified end-to-end against the public release in a tmux PTY). [Terminal client](terminal-client.md) defines the interaction contract. Real desktop terminal OAuth/resize runs and hardware GPU acceptance of the unified director and companion wiring remain pending.

- Attached Group wakes settle as interrupted on startup recovery (cancelling any remaining serial suffix with an idempotent recovery notice) without automatically replaying turns that may have external side effects, while unstarted pending wakes resume cleanly. Open private children interrupted across a restart settle symmetrically through `RecoverPrivateChildren` (delivering unreported saved replies or one idempotent interruption report to their open on-branch parent via `parent_reported_id`). Startup also seals restored worktrees whose path falls outside the active host's managed worktree root, completes missing diff summaries on sealed local checkouts, and seals or auto-reclaims ownerless active checkouts; deleting a restored owner Session removes its local store record without touching the foreign checkout on disk.
- `Group.List` paginates summaries under the 1 MiB wire frame budget; subscribing to or saving a single Group with an oversized roster (>1 MiB serialized `GroupSnapshot`) still fits in one frame and returns `too_large` past that wire limit.
- Session snapshots include the profile name and workspace state but omit `raw_prompt` and original instructions, so the Settings drawer marks both as set at creation once a Session is live.
- The HTTP transport and Web UI are not yet implemented, and `@path` completion assumes the client runs on the same machine as the host.
- Local `!` shell output sharing is capped at 64 KiB below the capture limit; oversized output stays local with a refusal notice.
- Cross-machine OSC 52 delivery over SSH and Mosh still needs verification with real receiving clipboards, both directly and through tmux and GNU screen. Automated checks can observe the bytes and client feedback.
- Real-terminal acceptance (glyph width, font fallback, theme, OSC 12/112 cursor color, and backdrop-scrim contrast, IME composition, screen readers, and real Wayland/X11/macOS/Windows clipboard interoperability) and end-to-end reflow/table latency remain unqualified.
- A blocked terminal can prevent escape-based mode restoration on exit, terminals without color-scheme notifications keep startup colors until restart, and the non-Linux alternate-case branch in `ClientPathPickerTests` still needs a macOS run.

## Terminal rendering and avatar

- The 2D companion defaults to automatic matching but draws only when an optional local art pack is installed. The managed engine and TUI wiring are implemented. Release character art remains separate from the MIT repository.
- 3D PMX rendering is terminal-only, disabled by default, and tuned for anime-style humanoid PMX 2.0 rigs using common Japanese bone and expression names (no rest-pose retargeting, external HDR environments, or ray-traced reflection occlusion).
- Secondary motion uses a bounded bone-spring and capsule solver without mesh collision, spring self-collision, or VMD camera/light tracks; single-map PCSS soft shadows are bounded by depth-map resolution around tightly layered hair and collar geometry.
- Driver initialization and serial submission/readback delay the first frame. Auto can fall back to a WebGPU software adapter during device creation. Hung kernel graphics drivers fall outside managed cleanup timeouts.
- Real desktop terminal acceptance for Kitty, Sixel, Chars, Pixel, and Braille, as well as integrated GPUs and macOS native builds, remains open.

## Deployment limits

- Full-application NativeAOT publishing remains open. A Linux x64 Release probe statically links the avatar bridge and wgpu and reads back a studio-lit frame. `sqlite-native` builds the static archive under `artifacts/sqlite-native/<rid>/` from the SHA-256 and SHA3-256 pinned official SQLite 3.53.4 amalgamation on Linux, macOS, and Windows. The macOS and Windows builds and Linux musl execution await host verification. JIT uses the existing SQLite bundle.
- Project `.galatea/config.json` sets Session model defaults only; parent-directory discovery, trust registries, and project hooks are intentionally absent.
- Managed Git worktrees require a Git repository and run under a sibling directory outside `GALATEA_HOME` so the OS sandbox masks `GALATEA_HOME` and `<worktreeRoot>` selectively; non-Git directories reject `worktree` requests cleanly. Dirty or foreign-root worktrees are sealed and preserved on startup recovery rather than deleted automatically. Host Git filter sanitization clears static repository-local `filter.*` entries before checkout, diff inspection, and controlled apply (which applies non-ignored changes up to 16 MiB as unstaged edits into clean same-repository roots while refusing managed worktree targets and submodule gitlink changes); concurrent untrusted modification of `.git/config` during worktree creation falls outside the single-user host threat model.
- Directory identity and no-follow backup traversal have Linux regression coverage. Native verification on both case-sensitive and case-insensitive macOS volumes remains pending.
- Linux offline commands run in a private network namespace and deny `AF_UNIX` `socket` calls via seccomp, so commands that need local pathname Unix sockets require online mode or macOS.
- macOS Seatbelt permits the host loopback interface, which sandboxed commands share with loopback services.
- On Linux, the shell sandbox overlays existing `.git/hooks` read-only while other Git metadata inside the workspace stays writable. See the [deployment checklist](../SECURITY.md#deployment-checklist).
- Unsandboxed `shell` commands require `setsid` process-group termination on Linux/WSL2 and use process-tree termination on macOS; user `!` commands use `setsid` on Linux/WSL2 when available and process-tree fallback on macOS (macOS host runs remain unverified).

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines automated checks. `check` runs fake providers, local processes, and fixtures, excluding `avatar-glyphs`, `avatar-native`, and `live` provider checks.

| area | current qualification |
|---|---|
| Managed suites | Verified on Linux/WSL2 (`lint`, `unit`, and `full`, including real PTY and Unix-socket IPC fixtures); earlier full runs also passed on macOS arm64 and Linux arm64 containers. The descriptor-relative file replacement and regular-file offset checks await a run on those two platforms. |
| Shell execution | Bubblewrap mount and PID-namespace isolation and unsandboxed `setsid` process-group termination verified on Linux/WSL2; macOS Seatbelt and macOS process-tree termination require a host run. |
| Native avatar and GPU | The embedded asset ABI has Vulkan `llvmpipe` coverage. Earlier renderer revisions were verified on a discrete GPU under Linux/WSL2 (`avatar-native`, `check-renderer`, `check-stability`, `check-glyphs`, `check-lifetime`, `check-studio`) plus Vulkan `llvmpipe`; integrated GPUs and macOS remain unqualified. |
| Providers | Local HTTP fixtures cover standalone and host-backed model discovery, including gateway catalogs larger than 200 entries. Live-provider runs predate current code. |
| Terminal UI | Automated virtual-terminal and Linux PTY journeys pass; real desktop terminal, IME, clipboard, and screen-reader checks remain open (see [real-terminal acceptance](testing.md#real-terminal-acceptance)). |

Automated checks do not establish real-model quality, compaction handoff quality, provider reliability, or physical screen refresh rates. Commit or publish CI benchmark/capture artifacts before citing them in docs.
