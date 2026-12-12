# Implementation status

This page records compatibility baselines, known limits, and verification boundaries. Design and behavior contracts live in [ARCHITECTURE.md](../ARCHITECTURE.md) and the subsystem documents.

The current [client protocol](client.md) (version 9) requires a matching client and host. SQLite uses the version 10 storage baseline.

## Compatibility

- `galatea.sqlite` uses SQLite `user_version` 10. Earlier (v1–v9) and unknown future schema versions are rejected without modification. Opening a data directory that still contains legacy `agent.sqlite` or `channels.sqlite` without `galatea.sqlite` is refused so legacy Session files are never overwritten or deleted; back up or move legacy directories before starting fresh.
- Legacy inline provider configurations must be converted to named `providers` entries.
- Legacy permission settings using `mode: "auto"` or `mode: "ask"` must be updated to `mode: "default"` with `escalation: "auto"` or `"ask"`; legacy command-prefix `shell(...)` permission rules are no longer accepted (use `shell(offline)`, `shell(network)`, or `shell(unsandboxed)` in `ask`/`deny`, and `permissions.classifier_allow`/`classifier_block` for command guidance). Legacy permission rules and hook matchers referencing the removed `edit` or `write` tools no longer match built-in tools; update them to `apply_patch`, `read`, `shell`, or MCP tools as appropriate.

## Agent core

- Client result lookup covers ordinary Session submissions, including print. Private reports and Group deliveries share admission limits and use their own receipt types.
- Sessions are never deleted automatically; remove a subtree explicitly with `galatea delete <session> [--force]` or `session.delete`.
- The background host inherits its launch environment (including provider credentials), and a Session waiting for user input keeps the host alive indefinitely.
- Real-model compaction handoff quality and cost are not yet qualified.
- Receipt retention covers completed ordinary submissions copied into root forks. Private child context copies keep no result lookup rights. A read racing deletion of its selected copy can require a fresh lookup.
- The backup manifest detects changes since snapshot creation. It does not reconstruct Session files already missing at backup time. Verify archive provenance separately. The manifest authenticates neither the publisher nor the source store.
- The [leaf queue limits](agent.md#loop) cover admitted worker arguments and counts. They do not bound total host memory, outstanding human questions or disk use.
- Durable write claims cover in-process `apply_patch` calls and managed checkout applies in one store. Checkout applies serialize across that store. Recovery of an interrupted apply requires manual verification of the target and any surviving Git process. Independent processes, other stores, hooks and remote side effects remain outside these claims. Process tests use a local Responses endpoint and ordinary workspaces.

## Tools and providers

- Tool reload refreshes the mounted catalog and open root Sessions, while running subprocesses keep their launch environment.
- The Linux offline seccomp filter covers x86-64 and arm64. Sandboxed shells use cross-platform Session-scoped cache environment redirection under `<sibling>-tmp/<session-id>/.galatea-cache` independently of Bubblewrap version, rather than CoW `--overlay-src`/`--tmp-overlay` mounts (which upstream introduced in Bubblewrap 0.11.0 and require unprivileged overlayfs). macOS Seatbelt profile generation for credential denylist masking, Session-scoped scratch, and `.git/config` unlink/write guards has unit coverage, while live macOS Seatbelt execution of the v8/v5 refactor awaits a macOS host run (historical macOS 26.3 ARM64 runs verified read-only review worktrees and absent managed worktree roots).
- Background shell commands terminate when the host exits and recover as `Unknown` (their output files remain readable).
- Third-party Chat Completions endpoints and live providers—including ChatGPT browser login, account eligibility, subscription inference, and SSH port forwarding—are not yet qualified.
- Wizard fixtures cover Step 3 sign-in with a copyable URL, an SSH tunnel command for remote sessions, and cancellation with `Esc` while the TUI stays active. They also exercise saved multi-account `auth_file` paths managed through `config.json` or **Providers** in `/config`. The separate `galatea auth login` flow prints its prompt to stderr.
- Unlisted models without live capability metadata use best-effort image input and default context windows until discovered or configured explicitly. Anthropic `pause_turn` server-tool continuation is not implemented.
- Local `--json-schema` validation uses a bounded zero-reflection NativeAOT-safe subset (`type`, `properties`, `required`, `additionalProperties`, `items`, `minItems`/`maxItems`, `enum`, `const`, numeric bounds, `minLength`/`maxLength`, `pattern`, `anyOf`/`oneOf`/`allOf`/`not`) and refuses unsupported keywords such as `$ref`; `pattern` uses .NET `RegexOptions.NonBacktracking` (culture-invariant) for linear-time ReDoS safety rather than full ECMA-262 regex semantics.

## Client

- Print can recover a committed answer from another process with a saved command key. The TUI retains unconfirmed drafts and their keys in memory across reconnects. Restarting the TUI loses that in-memory list. Live event streams have no replay log.

TUI redesign Milestones 1–5B are implemented: the native-canvas Composer Dock and trays, embedded-rule sheets, the four-step setup wizard (`galatea setup` and `/setup`) with the 3×3 silhouette companion roster and `key_file` support, Config and model-picker forms, panel external editing, unified browsers and Compact Docks, and the shared avatar director with 2D companion TUI, Config wiring, and pinned `companions-v1` GitHub Release downloads (verified end-to-end against the public release in a tmux PTY). [Terminal client](terminal-client.md) defines the interaction contract. Real desktop terminal OAuth/resize runs and hardware GPU acceptance of the unified director and companion wiring remain pending.

- Attached Group wakes settle as interrupted on startup recovery without automatically replaying turns that may have external side effects, while eligible unstarted wakes resume after an ordinary restart. Open private children interrupted across a restart settle symmetrically through `RecoverPrivateChildren` (delivering unreported saved replies or one idempotent interruption report to their open on-branch parent via `parent_reported_id`). Startup also seals restored worktrees whose path falls outside the active host's managed worktree root, completes missing diff summaries on sealed local checkouts, and seals or auto-reclaims ownerless active checkouts; deleting a restored owner Session removes its local store record without touching the foreign checkout on disk.
- `Group.List` paginates summaries under the 1 MiB wire frame budget. If a subscription contains a serialized `GroupSnapshot` that exceeds the frame limit, the transport replaces the reply with a `too_large` problem frame.
- Session snapshots include the profile name and workspace state but omit `raw_prompt` and original instructions, so the Settings drawer marks both as set at creation once a Session is live.
- The HTTP transport and Web UI are not yet implemented, and `@path` completion assumes the client runs on the same machine as the host.
- Local `!` shell output sharing is capped at 64 KiB below the capture limit; oversized output stays local with a refusal notice.
- Cross-machine OSC 52 delivery over SSH and Mosh still needs verification with real receiving clipboards, both directly and through tmux and GNU screen. Automated checks can observe the bytes and client feedback.
- Real-terminal acceptance (glyph width, font fallback, theme, OSC 12/112 cursor color, and backdrop-scrim contrast, IME composition, screen readers, and real Wayland/X11/macOS/Windows clipboard interoperability) and end-to-end reflow/table latency remain unqualified.
- Distinct version directories from local installations and Companion updates stay on disk so running readers can keep using them. Automatic reclamation is pending.
- A blocked terminal can prevent escape-based mode restoration on exit, and terminals without color-scheme notifications keep startup colors until restart.

## Terminal rendering and avatar

- The 2D companion defaults to automatic matching but draws only when an optional local art pack is installed. The managed engine and TUI wiring are implemented. Release character art remains separate from the MIT repository.
- 3D PMX rendering is terminal-only, disabled by default, and tuned for anime-style humanoid PMX 2.0 rigs using common Japanese bone and expression names (no rest-pose retargeting, external HDR environments, or ray-traced reflection occlusion).
- Secondary motion uses a bounded bone-spring and capsule solver without mesh collision, spring self-collision, or VMD camera/light tracks; single-map PCSS soft shadows are bounded by depth-map resolution around tightly layered hair and collar geometry.
- Driver initialization and serial submission/readback delay the first frame. Auto can fall back to a WebGPU software adapter during device creation. Hung kernel graphics drivers fall outside managed cleanup timeouts.
- Real desktop terminal acceptance for Kitty, Sixel, Chars, Pixel, and Braille, as well as non-Apple integrated GPUs, remains open.

## Deployment limits

- Project `.galatea/config.json` sets Session model defaults only; parent-directory discovery, trust registries, and project hooks are intentionally absent.
- Managed Git worktrees require a Git repository and run under a sibling directory outside `GALATEA_HOME` so the OS sandbox masks `GALATEA_HOME` and `<worktreeRoot>` selectively; non-Git directories reject `worktree` requests cleanly. Dirty or foreign-root worktrees are sealed and preserved on startup recovery rather than deleted automatically. Host Git filter sanitization clears static repository-local `filter.*` entries before checkout, diff inspection, and controlled apply (which applies non-ignored changes up to 16 MiB as unstaged edits into clean same-repository roots at the checkout base commit while refusing managed worktree targets and submodule gitlink changes); concurrent untrusted modification of `.git/config` during worktree creation falls outside the single-user host threat model.
- Directory identity and no-follow backup traversal have Linux and case-insensitive macOS APFS regression coverage. Native verification on a case-sensitive macOS volume remains pending.
- Linux offline commands run in a private network namespace and deny `AF_UNIX` `socket` calls via seccomp, so commands that need local pathname Unix sockets require online mode or macOS.
- macOS Seatbelt permits the host loopback interface, which sandboxed commands share with loopback services.
- On Linux and macOS, the shell sandbox protects existing `.git/hooks` and `.git/config` (and worktree `.git` pointer files, or `.git` itself when incomplete) read-only while other Git metadata inside a complete repository stays writable so normal `git status/diff/add/commit/stash` work offline. See the [deployment checklist](../SECURITY.md#deployment-checklist).
- Unsandboxed `shell` commands require `setsid` process-group termination on Linux/WSL2 and use process-tree termination on macOS (verified on macOS ARM64); user `!` commands use `setsid` on Linux/WSL2 when available and process-tree fallback on macOS.

### Standalone executable

The Linux x64 NativeAOT artifact runs without an installed .NET runtime. Its static SQLite 3.53.4 archive comes from the official amalgamation pinned by SHA-256 and SHA3-256. JIT builds retain the SQLite bundle and dynamic renderer. [Configuration and operation](configuration.md#standalone-executable) describes publishing and artifact inspection.

The Linux artifact gate opens the frozen v10 store, runs FTS5 queries, exercises backup and restore, and checks a real PTY setup and attach. Three local SSE endpoints each receive MCP output and six prepared images, including ICC and EXIF fixtures. The PTY renders the golden Chars companion and decodes two studio-lit RGB frames from a self-spawned worker on Vulkan llvmpipe. The attach client starts the supervisor-managed host from the copied executable. The gate checks the decoded triangle and backdrop pixels at the PTY dimensions, hook descendants after each turn, and MCP descendants at host shutdown.

Local Linux x64 / WSL2 measurements from one Release run:

| measurement | result |
|---|---|
| Delivery directory | One executable, 57,654,896 bytes (54.984 MiB) |
| ELF dependency list | `linux-vdso.so.1`, `libm.so.6`, `libgcc_s.so.1`, `libc.so.6`, `ld-linux-x86-64.so.2` |
| Highest required GLIBC symbol | `GLIBC_2.35` |
| `--help` | 20.04 ms wall time, 42,304 KiB peak RSS |
| `status --json` | 21.62 ms wall time, 58,416 KiB peak RSS |
| Native compiler | Zero IL2xxx and IL3xxx warnings in application code and dependencies |
| Software GPU | Two verified 960 × 640 RGB PNG readbacks, worker exit code 0 |

Startup samples measure a fresh process, include process launch, and use the existing OS page cache. The status client contacted an already running host. The Linux artifact CI job saves its own measurements with the executable.

Historical macOS 26.3 ARM64 (Apple M1) NativeAOT builds (predating the v8/v5 refactor) linked cleanly with zero IL2xxx/IL3xxx warnings, producing one 53,182,728-byte (50.719 MiB) Mach-O executable whose `otool -L` dependencies stayed within `/usr/lib/` and `/System/Library/Frameworks/`, with isolated clean-environment runs verifying warm `--help` (~20 ms, 38.0 MiB peak RSS), `status --json` (~20 ms, 46.8 MiB peak RSS), and historical frozen v1 store `list`, `backup`, and `restore` (current builds load v5 and reject v1–v4). Current v8/v5 macOS NativeAOT builds, automated macOS PTY and self-spawned packaged avatar-worker smoke runs, Windows x64 (native avatar build and host support), Linux ARM64/musl, hardware GPU execution of the packaged executable, and live provider accounts remain unqualified.

## Verification

[AGENTS.md](../AGENTS.md#build-test-and-run) defines automated checks. `check` runs fake providers, local processes, and fixtures, excluding `avatar-glyphs`, `avatar-native`, and `live` provider checks.

| area | current qualification |
|---|---|
| Managed suites | Verified on Linux/WSL2 (`doc-check`, `format-check`, `lint`, `unit`, `terminal-lifecycle`, `terminal-device`, and `full`). Historical macOS 26.3 ARM64 runs (predating the v8/v5 refactor) verified `doc-check`, `format-check`, `unit`, `terminal-device`, `terminal-lifecycle`, and `full` (including descriptor-relative file replacement, regular-file offset checks, and alternate-case path completion); re-verification on macOS awaits a macOS host run. Earlier full runs passed on Linux arm64 containers; descriptor-relative file replacement and regular-file offset checks await a Linux arm64 run. |
| Shell execution | Bubblewrap mount, credential denylist masking, `.git/config` protection, Session-scoped private temporary directory + cache redirection, PID-namespace isolation, and unsandboxed `setsid` process-group termination verified on Linux/WSL2; macOS Seatbelt profile rules have unit coverage on Linux, while live macOS Seatbelt execution of the current v8/v5 refactor awaits a macOS host run (historical macOS 26.3 ARM64 runs verified read-only review worktrees and process-tree termination). |
| Native avatar and GPU | The embedded asset ABI has Vulkan `llvmpipe` coverage on Linux x64. Apple M1 Metal (`avatar-native`, `check-studio`, `check-lifetime`, `check-glyphs`, `check-renderer`, `check-stability`) is verified on macOS 26.3 ARM64. Earlier renderer revisions were verified on a discrete GPU under Linux/WSL2; non-Apple integrated GPUs remain unqualified. |
| Providers | Local HTTP and SSE fixtures cover the official preset model baselines, provider streams and client-side and host-backed model discovery, including gateway catalogs larger than 200 entries. Live-provider runs predate current code. |
| Terminal UI | Automated virtual-terminal and Linux PTY journeys pass; real desktop terminal, IME, clipboard, and screen-reader checks remain open (see [real-terminal acceptance](testing.md#real-terminal-acceptance)). |

Automated checks do not establish real-model quality, compaction handoff quality, provider reliability, or physical screen refresh rates. Commit or publish CI benchmark/capture artifacts before citing them in docs.
