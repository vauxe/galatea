# Configuration and operation

This reference covers supported platforms, files, CLI commands, and configuration for the running application. See [Implementation status](status.md) for current gaps and limits.

## Platforms

Galatea supports Linux, WSL2, and macOS. Install bubblewrap on Linux and WSL2 (for example, `sudo apt install bubblewrap`); macOS uses `/usr/bin/sandbox-exec`. The host requires the [workspace write sandbox](execution.md#workspace-write-sandbox) at startup.

### Standalone executable

Build the Release executable for the host RID with the SDK pinned by `global.json`. On Ubuntu, install CMake, a C/C++ compiler, Clang, LLD, binutils, and zlib development headers. The native build downloads and verifies wgpu and SQLite. The artifact test also needs GNU time, the SQLite CLI, bubblewrap, and Mesa's Vulkan software driver (`mesa-vulkan-drivers`).

```sh
dotnet run --project tools/Build -- --target publish-aot aot-smoke
artifacts/publish-aot/linux-x64/galatea setup
```

`publish-aot` builds `avatar-native` and `sqlite-native`, uses locked NuGet restore and checks the delivery directory. Copy the single `galatea` file. Debug symbols are stored separately under `artifacts/publish-aot/<rid>-symbols/<executable-sha256>/`. On Linux, the target checks every library resolved by `ldd` and reports the highest required GLIBC symbol version. On macOS, it checks every library reported by `otool -L` against `/usr/lib/` and `/System/Library/Frameworks/`. The executable supplies .NET, SQLite, the avatar bridge, wgpu and the renderer assets. The OS supplies system libraries, ICU, the sandbox and graphics drivers. Install optional companion art or supply a PMX model as described in [Terminal avatar](avatar.md).

Run `dotnet run --project tools/Build -- --target aot-smoke` independently to qualify an existing artifact. It copies the executable to a fresh directory with isolated application data and a PATH containing only system helpers. See [measured results and platform limits](status.md#standalone-executable).

## Application data

Galatea stores user configuration and state in `~/.galatea`. Set `GALATEA_HOME` to an absolute path to use another directory (an empty value falls back to `~/.galatea`).

```text
config.json                  # backend configuration
tui.json                     # terminal client preferences
themes/<id>.json             # optional custom VS Code color themes
AGENTS.md                    # optional user instructions
memory/<workspace>/MEMORY.md # optional workspace memory
skills/<skill>/SKILL.md      # installed Skills
profiles/<name>.md           # single-Session role templates
groups/<name>.json           # reusable Group team presets
keys/<provider>-<id>.key     # owner-only (0600) API key files (when used)
chatgpt/default.json         # ChatGPT registration (when used)
chatgpt/host-id
provider-scope.key           # private HMAC key for cross-process API-key replay
host.sock                    # private shared host socket
supervisor.lock              # exclusive host lock for this directory
supervisor.log               # background host diagnostics
agent/galatea.sqlite         # unified SQLite WAL v10 store (Sessions, messages, tasks, worktrees, Groups)
agent/store.lock
agent/sessions/<id>/         # task outputs, saved results, attachments
```

Host-managed Git worktrees and Session-scoped private temporary directories live outside `GALATEA_HOME` in sibling directories so the OS sandbox masks `GALATEA_HOME` without hiding worktrees or scratch storage:

- `<parent>/<name>-worktrees/<id>` (for example `~/.galatea-worktrees/<id>`): managed Git worktrees. Closing a writer automatically reclaims a zero-change checkout (with no modified, untracked, or ignored files, no commits beyond `base_commit`, and no open borrowers) into `reclaimed` audit metadata, while preserving modified checkouts as `sealed` until pruned via `galatea worktrees prune`, reclaimed in `/hub`, or deleted with the owning Session.
- `<parent>/<name>-tmp/<session-id>` (for example `~/.galatea-tmp/<session-id>`, or a hashed directory under system temp when `GALATEA_HOME` sits directly under `/`): owner-only `0700` Session private scratch and `.galatea-cache/` toolchain cache directory for writable sandboxes (the shared `<sibling>-tmp` root carries an owner-only `.galatea-session-temp` sentinel). Persists across writable sandboxed `shell` calls within the Session, clears `.galatea-cache/` when compaction appends a summary with no unfinished tasks on that Session, is removed on Session close/delete, and is swept for closed/orphan Sessions on host startup.

The first launch creates an empty `config.json` and a fresh store without overwriting existing data. If a store already exists without `config.json`, startup fails instead of installing defaults. Backend settings live in `config.json` here; workspaces can supply limited model defaults via [project configuration](#project-configuration).

### User and workspace instructions

Each ordinary model turn begins with an instruction prefix in this order:

1. The default persona and runtime guidance for the Session's selected tools.
2. The Session's working directory.
3. `<GALATEA_HOME>/AGENTS.md`, if present.
4. The Session's optional `instructions` text.
5. Readable workspace `AGENTS.md` files from the nearest Git root down to the working directory.
6. The workspace memory path and any loaded `MEMORY.md` notes.

A `.git` directory or file (including worktrees) marks a Git root. Galatea searches up to 128 parent directories from the working directory; without a Git root, it checks only the working directory's `AGENTS.md`. Instruction files must be valid UTF-8, are capped at 64 KiB each, and are read without following symlinks. Unreadable or skipped files are noted in the prefix.

The rendered workspace `AGENTS.md` section shares a total budget of 64 KiB of UTF-8 (including headers, separators, diagnostics, and pointer notes). Galatea prioritizes files from the working directory outward and emits the resulting entries from the nearest Git root down to the working directory. Valid files that exceed the remaining workspace budget downgrade to workdir-relative path pointers (suggesting `read` only when `read` is offered). `<GALATEA_HOME>/AGENTS.md`, Session `instructions`, and `MEMORY.md` stay outside this workspace budget.

The host freezes the prefix per Session on its first request. It refreshes the prefix on a new Session, a change to the working directory or selected tools, full compaction, rewind, or cache eviction of an idle Session. The bundled contract takes precedence. User and Session instructions guide the model ahead of workspace files. [Permissions](agent.md#permissions) enforce tool authority independently of the prefix. See [Session creation](client.md#messages) for the instruction field.

### Profiles

Profiles are reusable templates for creating root Sessions. Put a template in `<GALATEA_HOME>/profiles/<name>.md` or manage it through the [profile protocol](client.md#profiles). The host reads the latest file when creating a Session. The Session retains its selected prompt and settings when the template later changes or is deleted.

```markdown
---
name: reviewer
display_name: Code reviewer
provider: personal
model: example-model
reasoning_effort: high
permission_mode: plan
escalation: ask
tools: [read]
raw_prompt: false
---
Review the change and explain concrete risks.
```

The YAML frontmatter requires `name` to match the filename. Use 1–64 lowercase ASCII letters, digits, underscores, or hyphens, starting with a letter or digit. The name `all` is reserved. The host rejects linked profile files and a linked profiles directory. It accepts up to 256 profiles, 80 KiB per file, and 64 KiB of strict UTF-8 Markdown per prompt. The remaining frontmatter fields are optional. An absent `tools` uses the normal root tool set. `tools: []` creates a chat-only role.

The Markdown body replaces the built-in persona and retains environment and selected tool guidance. Set `raw_prompt: true` to send the Markdown body verbatim as the system prompt, without reading user or workspace `AGENTS.md` or `MEMORY.md`. Clients can override the profile's prompt, flags, and binding fields at creation. A Session without a named profile keeps the built-in persona when `raw_prompt` is false, and appends its Session instructions. Each spawned Session freezes its own resolved `profile` and `rawPrompt` independently of its root. Raw mode changes prompt assembly only. Tool selection and permissions still apply.

### Group presets

Group presets save reusable multi-agent teams as plain JSON under `<GALATEA_HOME>/groups/<name>.json` and are managed via the [Group preset protocol](client.md#groups) or `/hub` / Group editor. Each preset defines `name`, `title`, and a list of members (`handle`, `is_coordinator`, `workspace` `none`, `dir_ro`, `dir_rw`, or `worktree`, optional `profile`, `role_prompt`, `provider`, `model`, and `reasoning_effort`, where omitting `reasoning_effort` inherits defaults and `null` clears it). Groups containing borrowed read-only worktree members (`Worktree(_, ReadOnly)`) cannot be saved as presets so a blind reviewer is never silently turned into a writable checkout. Launching from a preset supplies a single target directory to spin up the entire team atomically.

### Workspace memory

Galatea exposes an optional `<GALATEA_HOME>/memory/<workspace>/MEMORY.md` path in the instruction prefix. The `<workspace>` directory name combines a slug of up to 32 ASCII characters (`A-Z`, `a-z`, `0-9`, `_`, `-`) with the first 12 lowercase hex digits of the canonical working directory's SHA-256 hash, so symlinked aliases share notes while distinct directories stay separate.

Galatea loads up to 200 lines and 16 KiB of UTF-8 from a regular file (skipping symlinks and directories) and notes truncation. For owned managed Git worktrees, project memory shares the repository root's bucket so notes survive worktree application and reclamation; borrowed blind-review mounts remain isolated. Outside Plan and child Sessions, root Sessions with a writable workspace can also maintain this file via the bounded `memory` tool (subject to `IsolatedWrite` permissions and escalation review, without invalidating the frozen instruction prefix), and TUI users can edit it directly with `/memory`. The `read` tool can inspect it under default permissions, while the shell sandbox masks the data directory.

## Commands

Run `galatea --help` for CLI usage and `galatea auth --help` for ChatGPT auth commands. Help neither initializes data nor contacts providers.

| command | behavior |
|---|---|
| `galatea` | In an interactive terminal, opens the TUI on a new chat in the background host (starting it if needed). Opens the setup wizard once per unconfigured launch (press `Esc` to skip). Supports `-w`/`--worktree`, repeatable `--add-dir <dir>` / `--add-dir-ro <dir>` (up to 16), `-n`/`--name <title>`, `--permission-mode plan|default|bypass`, and `--escalation auto|ask|deny`. |
| `galatea setup` | Opens the TUI like `galatea` (starting the background host if needed) with the four-step setup wizard open, even when a model is configured. Requires an interactive terminal. |
| `galatea attach [session]` | Attaches the TUI to an existing Session (by selector from `galatea list`), starting the background host if needed. |
| `galatea -p [prompt]` | Runs one turn on the shared host, starting it if needed. |
| `galatea new-command` | Generate a store-scoped key before a recoverable print submission. |
| `galatea result [--input] <store/key>` | Read the answer by command key or input ID. |
| `galatea resume-run <store/input>` | Release the oldest submission held after restart, restore or rewind. |
| `galatea pending-apply` | List the outstanding checkout apply with the host stopped. |
| `galatea reconcile-apply <claim-id>` | Release the claim after [manual inspection](#reconcile-an-interrupted-checkout-apply). |
| `galatea pending-edits` | List [outstanding edits](#reconcile-an-interrupted-edit) with the host stopped. |
| `galatea reconcile-edit <task-id> <expected>` | Confirm the inspected contents or absence of the target file offline. |
| `galatea -c` or `galatea --continue` | Opens the most recently active open root Session in the current working directory. Use `--workdir` to search another directory, and optional `--fork` (with optional `-n`/`--name`) to fork before attaching or submitting. |
| `galatea -r <selector>` or `galatea --resume <selector>` | Opens the selected Session. Use `--provider`, `--model`, `--effort` or `--workdir` to rebind it before attaching. Omitting `--workdir` preserves its workspace, including no workspace. Use `--fork` to make a copy and optionally `-n`/`--name` to name it. |
| `galatea list` | Prints each Session's selector, state, title, and working directory, starting the background host if needed. |
| `galatea worktrees [list] [--json]` | Lists managed Git worktrees with ID, state, cleanliness/merge status, owner Session, open borrower count, and checkout path, starting the background host if needed. |
| `galatea worktrees apply <id> [--workdir <dir>] [--reclaim] [--json]` | Applies a `sealed` managed worktree's non-ignored changes (including commits, force-staged files, and untracked files) cleanly as unstaged working-tree edits into a clean same-repository target working tree at the recorded base commit (defaulting to the current directory), refusing dirty targets, conflicts, managed worktree targets, and submodule gitlink changes. `--reclaim` reclaims the checkout afterward when unborrowed. |
| `galatea worktrees prune [--id <id>] [--all-sealed] [--json]` | Reclaims sealed managed worktree checkouts without deleting Session history. Default prunes clean/merged checkouts with no open borrowers; `--id <id>` reclaims one worktree explicitly; `--all-sealed` reclaims all unborrowed sealed checkouts (including dirty or unmerged ones). |
| `galatea status [--watch] [--json]` | Prints live facts and the open Session tree from an already running host. |
| `galatea delete <session> [--force]` | Deletes a Session and its descendants by ID or root selector (starting the host if needed). `--force` closes and stops an open or active subtree first. |
| `galatea stop [session]` | With a Session, interrupts its current model step while keeping the Session open and background tasks running. Without a Session, stops the background host and all its work. Never starts a host. |
| `galatea host [--background]` | Runs the shared host in the foreground (or detached with `--background`) until `Ctrl+C`, `SIGTERM`, `SIGHUP`, `galatea stop`, or `/stop-host`. |
| `galatea backup <destination>` | Creates a consistent store backup while no host has the store open. |
| `galatea restore <source>` | Restores a backup into a data directory that has no store. |
| `galatea migrate <old-dir> <new-dir> [--dry-run]` | Updates Session workspace paths (including matching `extra_dirs`) and copies workspace `MEMORY.md` from `<old-dir>` (and its subdirectories) to `<new-dir>` while no host runs. |
| `galatea auth <action> [auth-file]` | Manages a ChatGPT registration: `login`, `consent`, `status`, `models`, `logout`. |

`galatea status --watch` refreshes every second on one connection until `Ctrl+C` or `SIGTERM` (clearing an interactive terminal each tick). Both text and `--json` modes follow `host.status` continuation pages so large hosts stay within the 1 MiB socket line limit. `--json` emits one merged compact [status object](client.md#host-status-and-deletion) per refresh. The client count includes the status connection. The first page measures regular files under `agent/sessions` and the owned `<sibling>-tmp` root, skipping symlinks. When the scan exceeds 50 ms, 1,000,000 entries, or 64 levels, Session directory usage is unavailable.

`galatea delete` commits removal of the Session subtree's database records together with directory cleanup intent, leaving workspace files and other Session trees untouched, and prints the count of deleted Sessions. Session directory removal runs after commit and retries on host restart or later deletions; see [Store](agent.md#store).

### One-shot execution

Interactive launches require a terminal on both stdin and stdout; use print mode (`galatea -p [prompt]` or `galatea --print [prompt]`) for redirected input or output. Redirected stdin must be valid UTF-8 and precedes the positional prompt when both are supplied. Combined input must be non-whitespace within 64 KiB; pass `--` before a positional prompt starting with a dash.

By default, print mode creates a new root Session. Pass `--continue` (`-c`) to reuse the most recently active open standalone root in the canonical working directory. The host skips grouped roots and the command exits with code 2 if none matches. Use `--resume <selector>` (`-r`) to target a specific open Session. In print mode, explicitly naming a grouped Session returns a refusal directing input to the Group. The two flags are mutually exclusive. Interactive continuation resolves the target and attaches on the same connection.

In print (`-p`) mode, `--workdir` selects an existing directory, `-w`/`--worktree` creates a managed Git worktree for a new root Session (mutually exclusive with `-c`/`-r`), `--add-dir <dir>` and `--add-dir-ro <dir>` attach up to 16 extra directories (replacing saved extra directories on `-c`/`-r` when specified), `-n`/`--name <title>` names a new Session or fork, `--fork` forks the `-c`/`-r` target before submitting (cleaning up the new fork if admission fails), `--max-budget` sets a positive token budget, `--provider`, `--model`, `--effort`, `--tools <comma-list>` (empty string disables all tools; for example `--tools read,apply_patch` for shell-free edits), `--permission-mode plan|default|bypass`, `--escalation auto|ask|deny`, `--json-schema <json>` (up to 64 KiB JSON Schema object; validates final replies locally with up to one correction retry and exits `2` on mismatch), and—for new Sessions—`--profile <name>`, `--system-prompt <text>`, and `--append-system-prompt <text>` configure execution. Value options accept either `--opt value` or `--opt=value`. Every print submission sends `non_interactive: true`, suppressing interactive prompts for that turn (still allowing `Auto` classifier approvals while omitting `ask_user` and denying final prompts without suspending or mutating a resumed Session's persisted `escalation`; an explicit `--escalation` override on `-c`/`-r` updates the stored Session binding as usual). For resumed Sessions, print mode submits `require_idle: true` and any overrides atomically on the `message` request (`idle_overrides`) so a busy Session is refused without altering its settings or budget.

| `--output-format` | stdout |
|---|---|
| `text` (default) | The final answer after the host commits it. A successful empty answer writes no bytes. |
| `json` | One result built from the final committed answer (including `record_text` reads when chunked) with `session_id`, `selector`, `status` (`ok` or `error`), `text`, cumulative root `tokens_charged`, `error`, and—when `--json-schema` is supplied—`structured_output`. |
| `stream-json` | Live [protocol frames](client.md#synchronization) including provisional output. A replay can finish without receiving any new events. |

For a recoverable script, save the command identity before sending anything. Use a fresh identity for each distinct submission.

```sh
key=$(galatea new-command)
galatea -p --command-id "$key" "Summarize the repository"
# In a later process, read the answer even after other turns have finished.
galatea result "$key"
```

A lookup never starts a model request. An unavailable answer returns a nonzero exit code with a diagnostic. A missing command can still be racing admission. Retry the same command with the same prompt, target and options. Use a fixed `--resume` target if another Session may become the latest one. Create a fork separately before using a command ID. If the input ID is known, use `galatea result --input <store/input>`. After restart, restore or rewind, `galatea resume-run <store/input>` explicitly releases the oldest held input and prints its scoped ID. An interrupted run stays interrupted. [Root forks](agent.md#store) can keep an answer readable by the same key after deletion of its original Session. Deleting the final copy removes access to the answer. Restoring a backup creates a new store identity and invalidates old retry keys. Use the restored store ID with the original input ID for lookup. Re-reading an answer can repeat bytes a previous process already wrote.

Diagnostics write to stderr. A selected Session that is already running a turn, queued, or waiting for input is refused atomically with exit code 2 without modifying settings or cancelling another client's turn. After admission, print checks its own run when the matching completion arrives or the refresh interval expires. A print turn that opens a question or approval prompt cancels its own receipt and exits with code 2 once attached. `Ctrl+C` and `SIGTERM` request receipt-scoped cancellation once the host acknowledges the submitted receipt. Print mode leaves the shared host running.

### Reconcile an interrupted edit

If an edit has an unknown outcome, do not retry it blindly. The file may already have changed.

1. Run `galatea stop`, then `galatea pending-edits`. Each line gives a task ID and the JSON-escaped absolute path separated by a tab. Both maintenance commands take the exclusive supervisor lock, so the previous in-process patch worker must have exited.
2. Inspect the file and its diff. Once satisfied with the observed contents, obtain the SHA-256 of those bytes with `sha256sum` or `shasum -a 256`. Run `galatea reconcile-edit <task-id> <hex-digest>`. Use `missing` in place of the digest only if you verified that the target is absent. A mismatch leaves the claim in place.
3. Use `galatea resume-run <store/input>` for a held follow-up. Reconciliation alone runs no tools and does not complete or repeat the interrupted request.

### Reconcile an interrupted checkout apply

A stopped host can leave a Git write in progress. Galatea preserves the source checkout and blocks new applies and write-capable adapter grants in that store.

1. Run `galatea stop` and `galatea pending-apply`. A pending row gives the claim ID, source worktree ID and JSON-escaped target path, separated by tabs.
2. Verify that the previous Git process has exited. Inspect the source checkout, the target commit, the working-tree diff and untracked files. Resolve any partial changes before releasing the claim. Leave the claim in place if the outcome remains unclear.
3. Run `galatea reconcile-apply <claim-id>` to acknowledge that inspection. The ID must match the current claim. This command only releases the claim. It cannot verify your inspection, run Git, retry the patch or reclaim the checkout.

### External editor and clipboard helpers

The terminal client resolves its external editor from the launch environment in order: `VISUAL`, `EDITOR`, then `vi`. A bare executable name runs directly, whereas a command with arguments runs through `/bin/sh` with the draft path as a positional argument. The editor inherits the live terminal and receives a private temporary UTF-8 file ending in `.md` (or `.sh` in Shell mode). Panel prose uses `.md`, while rule, argument, and environment lists use `.txt`. See [External editor](terminal-client.md#external-editor) for panel recovery and revision guards.

Text copy reads the terminal client's environment. A nonblank `SSH_TTY`, `SSH_CONNECTION`, `SSH_CLIENT`, or `MOSH_IP` sends text exclusively through OSC 52 to the originating terminal. In a local session, Galatea uses `pbcopy` on macOS. Elsewhere it tries `wl-copy` for Wayland, `xclip` for X11, then `powershell.exe` for WSL when those environments are present. If a local session has no candidate or none of the candidate executables are installed, Galatea falls back to OSC 52. If any installed candidate fails, the footer reports the helper errors.

Native helpers accept up to 1 MiB of UTF-8 text. OSC 52 accepts up to 74,994 UTF-8 bytes. Both routes reject NUL. Enable clipboard writes in the receiving terminal. Inside tmux, configure `set -s set-clipboard on` or `set -g allow-passthrough on`. Inside GNU screen, Galatea splits the clipboard request into passthrough packets.

Image paste invokes `powershell.exe` on WSL2, `osascript` on macOS, `wl-paste` on Wayland, and `xclip` on X11 (falling back to `xclip` if `wl-paste` cannot start while `DISPLAY` is set). Reads time out after five seconds, and validated images are staged in an owner-only temporary directory. See [Image attachments](terminal-client.md#image-attachments) for the composer workflow.

### Background host

One host serves each application data directory. The host acquires `supervisor.lock` before opening the store and runs [startup recovery](agent.md#host-startup-and-recovery) on flagged Sessions.

When no shared host is running, interactive launches, `-p`, `list`, `worktrees`, and `delete` start `galatea host --background`. The host detaches from the terminal session and logs to `supervisor.log`. After an initial startup grace period for the first client connection, it exits as soon as no admitted clients remain and all running Sessions, unfinished tasks, worktree seals/reclaims, and Group work have drained, or immediately on `galatea stop`. An explicit foreground `galatea host` stays alive until stopped.

The background host inherits its environment at launch. Closing the last idle client stops the background host automatically so the next launch picks up updated environment variables. If background work is still running, run `galatea stop` or choose **Stop tasks & exit** before relaunching. Stop the running host before installing a build with a different wire version.

When leaving an interactive client with running work, `/exit` offers **Leave running** (disconnect and keep work alive) or **Stop tasks & exit** (shut down the host and all its Sessions). Running `/stop-host` also shuts down the host.

### Shared host connections

The shared host listens at `$GALATEA_HOME/host.sock` (mode `0600` inside a `0700` directory owned by the host user). Neither the data directory nor the socket path may be a symlink, and the absolute socket path must fit within 104 UTF-8 bytes.

Startup waits until the socket accepts connections and sends the host greeting. Normal shutdown unlinks `host.sock`; after a crash, the next host holding `supervisor.lock` cleans up the stale socket.

| bound | value |
|---|---|
| attached connections | 32 |
| queued requests per connection | 8 |
| socket line size | 1 MiB |
| socket output queue | 8 MiB (including active write) |
| socket write/flush timeout | 10 seconds |
| unread standalone notifications | 4,096 |

The host refuses excess live connections. When a peer has closed, the host finishes that connection's teardown before reusing its slot. The client reconnects directly to a verified socket and starts host discovery only when the listener is absent. Slow clients that exceed the output queue or write timeout are disconnected. See [Client protocol](client.md#local-access) for framing details.

## Backend configuration

`config.json` is a UTF-8 JSON object up to 1 MiB. The host rejects duplicate and unknown keys. All sections are optional. The sections are `providers`, `model`, `classifier_model`, `permissions`, `shell`, `mcp`, and `hooks`.

```json
{}
```

The interactive client opens the setup wizard automatically once per unconfigured launch (press `Esc` to skip to the Landing Canvas). You can also run `galatea setup`, press `Enter` on an empty unconfigured composer, or run `/setup`.

### Setup wizard

The four-step setup wizard configures an optional 2D companion, provider, credentials, and default model in one flow shared by `galatea setup` and `/setup` (also reachable from the **Setup** section of `/config` and an empty `/model` picker):

1. **Choose a companion (optional)**: Automatically skipped when a 3D PMX avatar is configured. While checking local packs, setup displays a compact scan state without flashing a download prompt. On a fresh install with no local packs, opens an awakening card showing archive size (~26.4 MiB), the eight included companions, artist attribution, and license terms before asking whether to download all eight pinned `companions-v1` release packs (up to four concurrent downloads, aggregated progress bar, progressive tile-by-tile silhouette unlocking with live hover color preview on installed tiles in grid (≥ 60×26) or strip (≥ 180×14) viewports, SHA-256 verification, and `Esc` cancellation) or skip straight to text-only setup. Once packs are installed, renders an interactive silhouette roster (`3×3` grid on standard and portrait terminals ≥ 60×26, `1×9` vertical strip at ≥ 180×14, or a compact picker on shorter screens) with **Other / Custom model** at the center surrounded by the eight character tiles. Unselected tiles render as dark silhouettes; hovering or focusing a tile lights it up in full color, updates the center dossier, and supports live `chars`/`pixel`/`braille` (`m`) and `color`/`mono` switching plus **Text only**. Companion preferences save independently to `tui.json`; selecting a character pre-fills its matching provider, official endpoint, and starter model, while selecting **Other / Custom** leaves companion matching on `auto`.
2. **Choose provider**: Reuse a saved provider or select **Anthropic**, **ChatGPT**, **DeepSeek**, **Gemini**, **GLM**, **Grok**, **Kimi**, **OpenAI**, **Qwen**, or **OpenAI-Compatible**, even if you skipped the companion. With 2D companions enabled, highlighting a provider previews its installed character immediately. If there is no match, setup keeps your pinned character or uses automatic matching. Continuing with a different matched character updates your pinned choice in `tui.json`. **Other / Custom** stays automatic and **Text only** keeps the stage hidden. Every API-key preset shows an editable **Base URL** below the list. DeepSeek, Gemini, GLM, Grok, Kimi, and Qwen prefill their official URL. For Qwen, Kimi, and GLM, the **Region** button switches **Base URL** between China and International. Editing the URL to point to a proxy shows **Custom**. Anthropic and OpenAI show their default URLs as placeholders. Leave these fields empty to omit `base_url` and retain default-endpoint features. For a custom server, select OpenAI-Compatible and enter its URL. ChatGPT uses browser OAuth and needs no API key. Select **Custom provider name** to name a new provider. To use separate ChatGPT accounts, set each provider’s `auth_file` in `config.json` or under **Providers** in `/config`. Setup reuses the path of a saved provider.
3. **Configure credentials**. Paste an API key into the masked field. Setup writes it to an owner-only (`0600`) file under `<GALATEA_HOME>/keys/` and stores its path in `key_file`. For a saved provider, setup shows whether its existing `key_file` or `key_env` is ready. Keep it to change only the model, or replace it with a pasted local key. To configure an environment variable (`key_env`), use `config.json` or **Providers** in `/config`. ChatGPT sign-in and plan consent keep the wizard and companion visible. Step 3 shows the sign-in link for five minutes and opens your browser when available. Drag to copy part of the link or SSH command, or double-click either to copy it in full. Terminals with OSC 8 support can open the link directly. Over SSH or on a headless Linux host, copy the tunnel command to your local machine, replace `user@server` with your SSH destination, and keep the tunnel open while you follow the link.
4. **Select model & launch**: All provider kinds query available models. Step 4 uses a single-focus combobox: focus starts in the **Filter or custom Model ID** field with the candidate list directly below it (starter and configured suggestions appear alongside discovered models). Type immediately to filter by ID or display name; use `Up`/`Down` (and `PageUp`/`PageDown` or the mouse wheel) to move through matching models and—when the query does not exact-match a catalog slug—the **Use custom ID** entry, or click a row to select it and keep focus in the field. Press `Enter` or `Ctrl+S` (or select **Save & launch**) to save the highlighted candidate (or the trimmed field value when no catalog models exist). When the highlighted model offers reasoning levels, Step 4 selects its saved or recommended level; press `Left`/`Right` on an empty query (or `Tab` to the **Reasoning** control) to change it, and saving records the displayed level with the model. Press `Ctrl+R` anywhere on Step 4 (or `r` outside the model field) to refresh the list; if discovery fails or returns no models, choose **Refresh models** to retry. Saving writes `providers` and `model` atomically via versioned `Settings.Update` on the host (auto-binding the active TUI Session or draft). Pending key files are cleaned up on confirmed refusal, and external changes to a provider's endpoint or credential reference require fresh review before retry. Completing setup pre-warms the full-screen `Proud`/`Sparkle` backdrop frame and drops directly into the focused composer.

With a companion preview, tall and narrow terminals with at least 26 rows show the avatar above a centered form. Wide landscape terminals show the preview beside the form.

Use `Esc` to clear an active Step 4 filter when catalog models exist, go back one step, or skip setup at the first available step. On a companion download confirmation, `Esc` returns to the roster. `Alt+Left` goes back from lists, buttons, and an empty Step 4 filter. Inside a non-empty text field it moves the cursor one word left. `Ctrl+C` exits directly from any editable step. During downloads, either `Esc` or `Ctrl+C` cancels the active transfers and waits for cleanup. During ChatGPT sign-in, press `Esc` or choose **Cancel sign-in** to return to the credential step. If the exchange has already succeeded, setup continues with the signed-in account.

Host credential indicators perform local checks without contacting remote endpoints. For API-key providers, `provider_readiness` reports whether `key_env` is nonblank in the host or whether `key_file` is a valid owner-only (`0600`/`0400`) regular file without links. For ChatGPT providers, `provider_readiness` performs a bounded read-only check of the registration file (without following symlinks or exposing tokens) to distinguish missing, signed-out, missing-consent, refreshable, expired, refresh-in-progress-or-interrupted, invalid, and locally ready registrations (with a next-step `galatea auth` command). Export missing `key_env` variables before restarting the host with `/stop-host` and relaunching; `key_file` updates take effect immediately on the next request without restarting the host.

Config organizes settings into one scrollable grouped list: **Session**, **Setup** (shown whenever host settings are usable), **Providers & extensions**, and **Client**. In **Providers**, opening a saved ChatGPT provider offers **Manage ChatGPT sign-in**, and creating or editing a ChatGPT provider offers **Save and sign in** to run the guided browser OAuth flow without overwriting the active Session or default model. [Terminal client](terminal-client.md#panels-and-drawers) owns list filtering, `ChoicePicker` docks, covered collection views and forms, and unified model and permission pickers.

### Model providers

```json
{
  "providers": {
    "primary": {"kind": "openai", "key_env": "OPENAI_API_KEY"},
    "review": {"kind": "anthropic", "key_file": "/home/user/.galatea/keys/anthropic-0123456789abcdef.key"}
  },
  "model": {"provider": "primary", "model": "your-model-id"},
  "classifier_model": {"provider": "review", "model": "your-review-model-id", "max_tokens": 1024}
}
```

`provider_models` suggestions come from explicitly configured default, classifier, and project model bindings. Custom model IDs stay verbatim. The embedded model registry supplies fallback image capabilities, context windows, and reasoning levels for matching model IDs when live discovery metadata is absent. All provider kinds can supply model IDs and effort tiers through live discovery. The setup wizard supplies small dialect-specific starter suggestions. `openai-compat` does not inherit OpenAI model IDs.

Provider names use 1 to 64 ASCII letters, digits, underscores, or hyphens. Each provider defines its dialect, endpoint, and credential reference. Multiple names can use the same dialect.

| `kind` | credential | default endpoint |
|---|---|---|
| `anthropic` | `key_env` or `key_file` (mutually exclusive) | `https://api.anthropic.com` |
| `openai` | `key_env` or `key_file` (mutually exclusive) | `https://api.openai.com/v1` |
| `openai-compat` | `key_env` or `key_file` (mutually exclusive) | `https://api.openai.com/v1` |
| `chatgpt` | `auth_file` (optional absolute path) | `https://api.openai.com/v1` |

`key_env` accepts any valid environment variable name. Standard starter names are `ANTHROPIC_API_KEY`, `DASHSCOPE_API_KEY`, `DEEPSEEK_API_KEY`, `GEMINI_API_KEY`, `MOONSHOT_API_KEY`, `OPENAI_API_KEY`, `XAI_API_KEY`, and `ZHIPU_API_KEY`.

API keys come from either the environment variable named in `key_env` or an absolute owner-only (`0600` or `0400`, ≤ 16 KiB UTF-8, no symlinks) regular file named in `key_file` (the two fields are mutually exclusive, and `key_file` is read live per request). ChatGPT uses a registration file and defaults to `chatgpt/default.json` under application data. API-key providers accept `base_url` with HTTP or HTTPS and without user information, query, or fragment; endpoints are normalized once (trimmed whitespace, lowercase host, default port omitted, trailing slash removed) for endpoint matching, request URLs, and replay scope. ChatGPT uses its default endpoint. Use `openai-compat` for Chat Completions endpoints and include any required path prefix in `base_url`. The default Anthropic endpoint (and DeepSeek’s `https://api.deepseek.com/anthropic` base) posts to `/v1/messages`. Other custom Anthropic endpoints need the path prefix before `/messages`. See [Providers](providers.md#dialects).

Each model section requires a configured `provider` name and a nonblank `model` ID. Optional `max_tokens` defaults to 8192 and must be below `context_window`. When `context_window` is omitted, the host resolves it in order from an explicit config override, live `/models` discovery total for that exact provider and credential, verified official endpoint/model defaults (including product-specific ChatGPT defaults), and finally `128000` for unknown models or custom gateways, freezing the resolved value in the Session binding and recalculating it on automatic model or provider switches. API adapters send the output limit. ChatGPT applies its own limit. `reasoning_effort` is optional and interpreted by the provider. Optional `reasoning_summary` is validated per provider kind: `openai` and `chatgpt` accept `auto`, `concise`, `detailed`, or `none` (omitted by default on `openai`, `"auto"` on `chatgpt`; `none` also hides visible summary display while retaining encrypted replay), `anthropic` accepts `summarized` or `omitted` (sending adaptive thinking with that display mode on both default and custom endpoints), and `openai-compat` requires omitting it. Automatic [compaction](agent.md#context) runs when estimated input reaches the smaller of the published input ceiling and total window minus reserved output.

`model` supplies the default main binding for new Sessions. `classifier_model` supplies the review model for subsequent [Auto permission decisions](agent.md#decision-order-and-modes). Omitting it reuses the Session's main model while clearing `reasoning_effort` and suppressing extra thinking and summary overhead (omitting `reasoning.summary` on Responses and sending `output_config.effort: "low"` without `thinking` on known default-endpoint Anthropic adaptive models). The host stores each Session's resolved main binding (including `reasoning_summary`) and permission mode. Explicitly binding a provider resolves its current definition. Changing other Session fields keeps the stored provider definition.

`/config` opens the unified model picker (including **Model limits & advanced…**) from **Session**, manages named providers and starter presets in its **Providers** collection, and edits classifier limits separately. These forms use the [settings protocol](client.md#settings).

The host publishes provider, model, classifier, permission, shell, and hook changes after validating a settings write. Manual file edits are reloaded on a settings read or write, new Session creation, or an explicit provider bind. An invalid file refuses that operation. The running host keeps its last valid snapshot. Saving the MCP section in Config also reloads mounts and rescans user Skills. Use `/reload` to apply manual configuration edits to mounts or to rescan Skills. Changing `permissions.allow_unsandboxed` through a settings update or `/reload` refreshes the root `shell` schema and invalidates frozen instruction snapshots for active root Sessions, even if a required MCP mount fails to reload (leaving the previous MCP mounts active).

### Permissions

```json
{
  "permissions": {
    "mode": "default",
    "escalation": "auto",
    "allow": ["web_fetch(https://docs.example.com)", "mcp__docs__*"],
    "ask": ["shell(network)", "apply_patch(//etc/**)"],
    "deny": ["read(~/secrets/**)", "shell(unsandboxed)"],
    "classifier_environment": ["Internal package registry: packages.internal.example"],
    "classifier_allow": ["Allow read-only queries against staging metrics"],
    "classifier_block": ["Block any modification to production namespaces"]
  }
}
```

`mode` accepts `default` (the default), `plan`, or `bypass`. `escalation` accepts `auto` (the default), `ask`, or `deny`. Optional `classifier_environment`, `classifier_allow`, and `classifier_block` each accept up to 64 trimmed nonblank UTF-8 strings (at most 1,024 bytes each, no NUL) that steer `Auto` classifier reviews live without restarting the host. New Sessions inherit the latest saved `mode` and `escalation` unless creation settings or the selected profile override them. Rules come strictly from this file—project config cannot grant permissions. See [Agent core](agent.md#permissions) for rule matching, decision order, and mode/escalation defaults.

`permissions.allow_unsandboxed` accepts a JSON boolean and defaults to `true`. When `true`, a root Session outside `Plan` with an ordinary writable directory (`Workspace.Dir(_, ReadWrite)`) offers `unsandboxed: true` in its `shell` schema for host execution. Setting it to `false` removes `unsandboxed` from that schema on settings update or `/reload` and refuses unsandboxed commands at admission and right before launch. Edit this toggle from the **Allow unsandboxed** row in `/config`. See [Shell](execution.md#shell) for execution behavior.

`shell` scope rules (`shell(offline)`, `shell(network)`, `shell(unsandboxed)`) are accepted only in `ask` and `deny`; `permissions.allow` rejects patterned `shell(...)` rules, and bare `shell` in `allow` matches only offline sandboxed commands. Choosing **Always allow** on a Path, URL, or MCP permission prompt atomically appends suggested rules to `permissions.allow` under `config.lock` (serializing cooperating Galatea writers and returning a version conflict if `config.json` changed before the locked check; independent external editors that do not take `config.lock` can still race between that check and rename) and applies them immediately without restarting the host. `shell` escalations always use one-time approval (`Permissions.suggest` proposes no persistent rule).

### Shell environment

`shell.pass_env` lists host variable names for the sandboxed tool. For example, `{"shell":{"pass_env":["BUILD_CACHE_URL"]}}` opts in to `BUILD_CACHE_URL` if the host has it. The list accepts unique names using ASCII letters, digits, and underscores, beginning with a letter or underscore. Galatea adds the selected values inside the sandbox and sets the temporary directory variables. Unsandboxed shell commands ignore `shell.pass_env`. See [Shell](execution.md#shell) for the default environment.

### Skills

At startup and on reload, Galatea scans `<GALATEA_HOME>/skills/` for directories containing UTF-8 `SKILL.md` files with YAML `name` and `description` frontmatter. The `skill` tool lists available Skills (including the built-in `galatea-guide`, which takes precedence over same-name user Skills) and loads one by name. Invalid individual Skills emit notices, while a symbolic link at `skills/` refuses startup or reload. See [Skills](execution.md#skills).

### MCP mounts

```json
{
  "mcp": [
    {"prefix":"repo","command":"/absolute/server","args":["--root","/absolute/workspace"],"env":["REPO_TOKEN"]},
    {"prefix":"docs","url":"https://docs.example.test/mcp","read_only":true,"auth":{"env":"DOCS_TOKEN"},"headers":[{"name":"X-Tenant","value":"acme"}]}
  ]
}
```

Each mount specifies either `command` (with optional `args` and `env`) or `url` (no user information, query, or fragment), optional `required` and `read_only` booleans (both default `false`), plus a unique `prefix` of 1–32 ASCII letters, digits, or underscores. Up to 32 mounts activate, publishing tools as `mcp__<prefix>__<server_tool>`. Setting `read_only: true` marks the mount's tools as `ToolEffect.ReadOnly` based solely on user configuration (never inferred from MCP server metadata).

- **Stdio mounts**: Use MCP revision `2025-11-25`. The optional `env` list follows the same variable-name rules as `shell.pass_env` and applies only to that mount; use `env` for any credentials the subprocess requires.
- **HTTP mounts**: Negotiate Streamable HTTP with legacy SSE fallback and accept optional static bearer `auth` (`{"env": NAME}` or `{"file": "/absolute/path"}`, re-read per request, trimmed to 1–16,384 visible ASCII chars) plus up to 32 optional `headers` (`name` plus one of literal `value`, `env`, or owner-only `0600`/`0400` `file`; transport headers, `Content-*`/representation headers, and conflicting `Authorization` are refused).
- **Timeouts and bounds**: Discovery allows 30 seconds; optional failures emit notices, while a failed required mount refuses startup or reload. Calls allow 120 seconds, and each stdio message or HTTP response body is capped at 4 MiB.

See [Execution](execution.md#mcp) for discovery limits, reconnection, and media handling.

### Lifecycle hooks

Declare hooks in user `config.json` under `pre_tool_use`, `post_tool_use`, or `stop`. Hooks within each list run in order:

```json
{
  "hooks": {
    "pre_tool_use": [{"matcher": "shell", "command": "/absolute/path/to/check-command", "timeout_ms": 5000}]
  }
}
```

Each entry requires a nonblank `command` (no NUL bytes) and optional `timeout_ms` (default `15000`, range `1`–`300000`). Tool hooks (`pre_tool_use`, `post_tool_use`) also accept an optional `matcher` of `|`-separated tool names or globs such as `read|shell` or `mcp_*`. See [Execution](execution.md#lifecycle-hooks) for payloads and exit codes.

## Project configuration

A workspace may provide `.galatea/config.json` with default model settings for new Sessions in that directory:

```json
{"provider":"primary","model":"your-model-id","reasoning_effort":"high"}
```

The three fields are optional nonempty strings up to 256 UTF-8 bytes. `provider` selects a name from the user configuration. The file is capped at 64 KiB, rejects duplicate or unknown fields and symlinks, and is read only from the Session's exact working directory (parents are not searched). Invalid project config refuses new Session creation. Explicit message or draft overrides win over project defaults, and existing Sessions keep their bindings.

Project configuration has only these three fields. The host gets endpoint and credential references, limits, permissions, MCP, hooks, and environment opt-ins from user configuration.

## Terminal client preferences

`tui.json` stores client-local presentation preferences: the optional `theme` string (`auto` by default and omitted when `auto`; built-in `dark` and `light`, or a custom theme ID matching `<GALATEA_HOME>/themes/<id>.json`), the optional `avatar` object (`model` and optional `display` and `color`), the optional `companion` object (automatic local pack matching by default), the optional `notifications` mode (`desktop` by default, `bell`, or `off`), and the optional integer `backdrop_dim` (`0`–`100`, default `60`, omitted when `60`; `0` disables frosted scrims behind occupied UI surfaces). Edit these under **Client** in `/config` or switch themes directly with `/theme`. See [Terminal avatar](avatar.md) and [Terminal client](terminal-client.md#panels-and-drawers).

Custom themes live under `<GALATEA_HOME>/themes/*.json` (beside `tui.json`; workspace `.galatea/` directories are never searched). Galatea parses VS Code Color Theme JSONC files (`colors`, `tokenColors`, `semanticTokenColors`, `#RGB`/`#RGBA`/`#RRGGBB`/`#RRGGBBAA`, and same-directory `"include"` up to depth 4) with a 64-file scan cap and 512 KiB per-file limit, rejecting symlinks, path traversal, duplicate case-insensitive IDs, and reserved names (`auto`, `dark`, `light`). Files whose names start with `_` are skipped silently so shared base files can be included without appearing in the picker. If a saved custom theme file is missing or invalid, Galatea falls back to `auto` without overwriting `tui.json` and marks the row as missing in `/config`.

## ChatGPT plan

Sign in to register an account and list its available models:

```sh
galatea auth login
galatea auth models
```

`auth login` opens a browser when available (or prints manual instructions over SSH), listens on `127.0.0.1` for up to 5 minutes, and verifies the signed OIDC identity token against OpenAI's JWKS before saving. After a successful sign-in with `chatgpt.tokens.use.direct` enabled, the command prints a hint to choose a model with `/model` in the TUI or `galatea setup`; `auth models` lists the visible models for scripts.

First sign-in, same-account re-login, consent, and separate registration files work with a running host. Stop the host (`/stop-host` or `galatea stop`) only when changing the account behind a registration path already pinned by that host. See [Providers](providers.md#chatgpt-oauth-and-credentials) for verification and pinning details.

Other auth actions include `auth status` for account, plan consent, and expiry state, and `auth consent` to request plan permission. `auth logout` revokes the session and clears local tokens. It reports unconfirmed remote revocation.

Pass an absolute registration path to manage another account. Without a path, the command uses `providers.<name>.auth_file` for the provider selected by `model.provider`, or falls back to `chatgpt/default.json`. The command rejects Codex credential files.

`galatea auth login` and `galatea auth consent` print browser instructions to stderr. For a remote server without a browser:

1. Run `galatea auth login` on the server.
2. On your local machine, run the printed `ssh -o ExitOnForwardFailure=yes -N -L 127.0.0.1:<port>:127.0.0.1:<port> user@server` command with matching ports.
3. Open the login URL in your local browser.
4. Stop the SSH forward once the server reports success (rerun `auth login` if the port expires or conflicts).

## Store and backup

Galatea uses a single SQLite WAL database (`agent/galatea.sqlite`, schema `user_version` 10, see [Agent core](agent.md#store) and [Store compatibility](../AGENTS.md#store-compatibility)). Opening a data directory that contains legacy `agent.sqlite` or `channels.sqlite` without `galatea.sqlite` is refused so legacy Session files are never overwritten or deleted. Backup and restore stage `galatea.sqlite` and `agent/sessions/` together. The destination becomes visible once the whole copy succeeds. Backup omits Session directories queued for deletion and unfinished work in `sessions/.staging`. Both operations copy only regular files and directories. A symbolic link or special file aborts the copy. Restore validates the staged database with the store’s compatibility and integrity checks before creating the target configuration and publishing the store.

Keep `manifest.sha256` with the database and Session files. Each entry pairs the SHA-256 of one file with its Base64-encoded relative UTF-8 path. Restore requires an exact match for the database and all files under `sessions/`. Missing, extra or modified files, a missing manifest and live SQLite sidecars prevent publication. This checks for corruption. Store the archive in a trusted location because the manifest is unsigned.

If a copy stops before publication, the original store and backup remain usable. Retry the same command with the same empty or absent destination. A hard kill can leave a private `.galatea-copy-*` directory beside the destination. After verifying that no copy is running, discard only the abandoned stage.

- **Backup**: Stop all hosts and run `galatea backup <destination>`. Uses the SQLite backup API to copy `galatea.sqlite` (including committed WAL data) and copies all non-queued Session directories into an empty or absent destination. Workspace files, managed worktree checkouts, Session private temporary directories (`<sibling>-tmp`), config, credentials, `provider-scope.key`, Skills, profiles, Group presets, `AGENTS.md`, and memory stay outside the backup.
- **Restore** into a data directory with no store using `galatea restore <source>`. Restore installs a credential-free default `config.json` only if absent. [Restored Sessions](agent.md#host-startup-and-recovery) have no provider or workspace. History and results remain readable. Configure the destination provider, then run `galatea -r <selector> --provider <name>` for each Session you want to use. Add `--workdir <path>` for a root workspace. An idle standalone root also accepts these options with `-p`. Release held client inputs separately with `galatea resume-run <store/input>` and held Group deliveries with `Continue`. Active client runs become interrupted. Startup recovery settles interrupted work as `Cancelled` or `Unknown` and seals any restored worktree whose recorded path lies outside the new host's managed worktree root so restored instances cannot write to another host's checkout. Because `provider-scope.key` is bound to its canonical data directory and stays outside `agent/` backups, restored API-key Sessions fall back cleanly to neutral rendering for prior turns.
- **Migrate**: Stop all hosts and run `galatea migrate <old-dir> <new-dir>` (or pass `--dry-run` to preview without writing) after moving or renaming a project directory. Updates matching directory-backed Sessions in one SQLite transaction, copies workspace `MEMORY.md` files without overwriting existing destinations (preserving the originals), and prints a read-only reminder for any `config.json` permission rules referencing `<old-dir>`. Refuses when `<new-dir>` is not an existing directory, when matching Sessions have unfinished tasks or pending recovery, when non-reclaimed managed worktrees reference `<old-dir>` (apply or prune them first), or when target paths overlap a managed worktree checkout.

Inspect a closed store read-only with:

```sh
sqlite3 -readonly ~/.galatea/agent/galatea.sqlite '.schema'
```

## Limits

Summary of fixed code limits (each owning document defines exact behavior):

| bound | value | owner |
|---|---|---|
| concurrent leaf tasks per host | 16 (built-ins exempt, bounded queue) | [Agent core](agent.md#host-configuration) |
| child agent nesting depth | 1 (root Sessions only; no grandchildren) | [Agent core](agent.md#delegation) |
| inline tool result | 30,000 chars (saved with 2,000-char preview) | [Agent core](agent.md#loop) |
| provider SSE event | 4,194,304 UTF-16 code units | [Providers](providers.md#response-limits) |
| provider response body | 4 MiB + 512 B per output token | [Providers](providers.md#response-limits) |
| MCP tool discovery | 256 pages or 4,096 tools | [Execution](execution.md#mcp) |
| local attached clients | 32 socket connections | [Shared host connections](#shared-host-connections) |
| queued and active work, including reserved reports | 64 per Session and 4,096 per store | [Agent core](agent.md#store) |

Within a budgeted root subtree, charged provider operations serialize across Sessions sharing that root (child spend counts toward its root); at most one admitted charged operation can overshoot.
