# Implementation status

This page records compatibility baselines, known limits, and verification boundaries. Design and behavior contracts live in [ARCHITECTURE.md](../ARCHITECTURE.md) and the subsystem documents.

## Compatibility

- `agent.sqlite` uses SQLite `user_version` 2 (v1 Session stores migrate automatically at startup) and `channels.sqlite` uses `user_version` 3 (v1 and v2 channel tables are reset when creating v3 room tables while preserving `session_profiles`; run `galatea backup` beforehand if you need an offline copy); unknown future versions are rejected.
- Legacy inline provider configurations must be converted to named `providers` entries.
- The unpublished client protocol is unversioned; host and terminal client ship together and decode JSON strictly.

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

- Pending room deliveries check `agent.sqlite` attachment on startup recovery without automatically replaying turns that may have external side effects; startup also discards unattached isolated input.
- Session snapshots include the profile name but omit `raw_prompt` and original instructions, so the Settings drawer marks both as set at creation once a Session is live.
- The HTTP transport and Web UI are not yet implemented, and `@path` completion assumes the client runs on the same machine as the host.
- Local `!` shell output sharing is capped at 64 KiB below the capture limit; oversized output stays local with a refusal notice.
- Cross-machine OSC 52 delivery over SSH and Mosh still needs verification with real receiving clipboards, both directly and through tmux and GNU screen. Automated checks can observe the bytes and client feedback.
- Real-terminal acceptance (glyph width, font fallback, contrast, IME composition, screen readers, and real Wayland/X11/macOS/Windows clipboard interoperability) and end-to-end reflow/table latency remain unqualified.
- A blocked terminal can prevent escape-based mode restoration on exit, terminals without color-scheme notifications keep startup colors until restart, and the non-Linux alternate-case branch in `ClientPathPickerTests` still needs a macOS run.

## Terminal rendering and avatar

- The 2D companion defaults to automatic matching but draws only when an optional local art pack is installed. The managed engine and TUI wiring are implemented. Release character art remains separate from the MIT repository.
- 3D PMX rendering is terminal-only, disabled by default, and tuned for anime-style humanoid PMX 2.0 rigs using common Japanese bone and expression names (no rest-pose retargeting, external HDR environments, or ray-traced reflection occlusion).
- Secondary motion uses a bounded bone-spring and capsule solver without mesh collision, spring self-collision, or VMD camera/light tracks; single-map PCSS soft shadows are bounded by depth-map resolution around tightly layered hair and collar geometry.
- Driver initialization and serial submission/readback delay the first frame. Auto can fall back to a WebGPU software adapter during device creation. Hung kernel graphics drivers fall outside managed cleanup timeouts.
- Real desktop terminal acceptance for Kitty, Sixel, Chars, Pixel, and Braille, as well as integrated GPUs and macOS native builds, remains open.

## Deployment limits

- Project `.galatea/config.json` sets Session model defaults only; parent-directory discovery, trust registries, and project hooks are intentionally absent.
- Writable child directories are caller-managed; concurrent writers need independent copies without hardlinks across workspaces.
- Linux offline commands run in a private network namespace and deny `AF_UNIX` `socket` calls via seccomp, so commands that need local pathname Unix sockets require online mode or macOS.
- macOS Seatbelt permits the host loopback interface, which sandboxed commands share with loopback services.
- On Linux, the shell sandbox overlays existing `.git/hooks` read-only while other Git metadata inside the workspace stays writable. See the [deployment checklist](../SECURITY.md#deployment-checklist).
- Unsandboxed `shell` commands require `setsid` process-group termination on Linux/WSL2 and use process-tree termination on macOS; user `!` commands use `setsid` on Linux/WSL2 when available and process-tree fallback on macOS (macOS host runs remain unverified).

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines automated checks. `check` runs fake providers, local processes, and fixtures, excluding `avatar-glyphs`, `avatar-native`, and `live` provider checks.

| area | current qualification |
|---|---|
| Managed suites | Verified on Linux/WSL2 (`lint`, `unit`, and `full`, including real PTY and Unix-socket IPC fixtures); earlier full runs also passed on macOS arm64 and Linux arm64 containers. |
| Shell execution | Bubblewrap mount and PID-namespace isolation and unsandboxed `setsid` process-group termination verified on Linux/WSL2; macOS Seatbelt and macOS process-tree termination require a host run. |
| Native avatar and GPU | Verified on a discrete GPU under Linux/WSL2 (`avatar-native`, `check-renderer`, `check-stability`, `check-glyphs`, `check-lifetime`, `check-studio`) plus Vulkan `llvmpipe`; integrated GPUs and macOS remain unqualified. |
| Providers | Local HTTP fixtures cover standalone and host-backed model discovery, including gateway catalogs larger than 200 entries. Live-provider runs predate current code. |
| Terminal UI | Automated virtual-terminal and Linux PTY journeys pass; real desktop terminal, IME, clipboard, and screen-reader checks remain open (see [real-terminal acceptance](testing.md#real-terminal-acceptance)). |

Automated checks do not establish real-model quality, compaction handoff quality, provider reliability, or physical screen refresh rates. Commit or publish CI benchmark/capture artifacts before citing them in docs.
