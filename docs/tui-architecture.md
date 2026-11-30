# Terminal and TUI architecture

Galatea's terminal interface splits into two layers inside `Galatea.App`:

- **`Galatea.Terminal`** (`src/Galatea.App/Terminal/`): Generic terminal UI runtime—raw-mode I/O, input decoding, grapheme-aware editing, layout, focus routing, and differential frame output. Has no dependency on `Galatea.Agent`, `Galatea.Protocol`, or conversation policy.
- **`Galatea.Tui`** (`src/Galatea.App/Tui/`): Interactive client state, panels, transcript formatting, and local shell integration with bounded subprocess output capture. Depends on `Galatea.Protocol`, `Galatea.Terminal`, `Galatea.Avatar`, and `Galatea.App.Common`. App injects typed backend operations and owns host lifetime.

See [Terminal client](terminal-client.md) for user interactions, [Client protocol](client.md) for wire synchronization, [Avatar architecture](avatar-architecture.md) for the optional GPU worker, and `src/Galatea.App/Galatea.App.fsproj` for the authoritative file list and compile order.

## MVU state and data flow

`Galatea.Tui` follows Model–View–Update over one immutable `ClientSnapshot`, owned exclusively by the `UiApp` event loop:

```text
User input / backend notification
               |
    ClientTransition.update
          /         \
  new snapshot     effects (async I/O via injected ops)
       |               |
  TerminalClientView   +--> result events -> update
       |
  Terminal.UiApp -> UiLayout -> CellBuffer -> FrameOutput -> TerminalWriter
```

Start reading with `ClientTransition.update` and `TerminalClient.runWith` (or `UiApp` and `TextEditor` in `Galatea.Terminal`).

- **Pure transitions (`ClientTransition.update event state`)**: Decides navigation, editing, admission, and response handling, returning `(updatedState, effects)` with no device, socket, or process access. Terminal dimensions are supplied only to `TerminalClientView.render` and `ClientPresentation.prepareReaderLayouts`.
- **Explicit layout commits**: Frame preparation returns updated viewport and reader geometry committed via `ClientTransition.commitTerminal` and `commitReaders`. Layout commits run no reducer, emit no effects, and schedule no extra frames.
- **Effect isolation**: `TerminalClientRuntime` runs host requests, local commands, filesystem reads, clipboard helpers, and preference saves off-loop. It delivers callbacks to the loop through `UiMailbox`.

## State ownership and invariants

| state | owner |
|---|---|
| Execution facts, committed message order, permissions, budgets | Host (clients hold synchronized display copies) |
| Active Session or Channel, active panel stack, pending requests, local shell processes | Client (`ClientSnapshot` and runtime) |
| Message/shell drafts, cursor/selection/undo, scroll anchors, retained reads | Originating conversation or panel inside `ClientSnapshot` |

Key invariants across `Galatea.Tui`:

- **Record synchronization (`SessionRecords`, `RecordProjection`)**: Subscribes to the selected Session (or root selector before first turn), merges live `message`/`task` records with paged history, derives display `ClientItem`s and `Call`s via `RecordProjection`, and repairs gaps or rewinds from `head` changes per [Client protocol](client.md#synchronization). Provisional `delta` events append directly to the open step and are replaced cleanly by the committed assistant turn.
- **Channel synchronization**: `ActiveSurface` selects a Session or Channel. The runtime tracks Session and Channel subscriptions independently and resets both on disconnect. `ChannelReturn` keeps the subscription and a transcript bookmark while viewing a member's private Session. Opening a channel or receiving its subscription snapshot starts forward history reads after `syncedThrough` when the snapshot is ahead. Page cursors advance coverage while concurrent live messages merge by sequence. After catch-up, live messages advance coverage directly. The host allocates sequences across all channels, so sparse sequences are expected.
- **Channel presentation**: Channel editors and readers have their own typed keys. Channel messages reuse the conversation transcript with sender summaries. Provisional streams are scoped by member Session ID, capped at 16 KiB, and cleared on a matching commit or when the member can no longer continue streaming. The question dock uses the active channel snapshot and scopes answers and cancellation to the named member. Channel management uses the same covered-panel stack, detail fields, and folder picker as Config and Profiles. Typed member controls select a draft coordinator or update the live assignment. Channel snapshots drive the mode label, coordinator badge, and member actions. The host sends coordinator text through the private Session stream.
- **Typed identities and origins**: Panel kinds, setting fields, focus keys (`PanelControlKey`), record IDs (`RecordId`), and operation keys use discriminated unions mapped to terminal widget keys only at presentation boundaries. Pending requests carry target, origin (composer vs shell share entry), and revision so late replies retire without overwriting newer state.
- **Draft admission and recovery**: Sending captures the active Session or Channel and editor revision. Local admission clears that revision. Global Session admission capacity spans all conversations and releases on receipt or refusal. Failed or unconfirmed Session prompts restore into an unchanged empty composer or move into Alerts without clobbering newer typing, and disconnected pending channel posts remain retryable with their original request ID to leverage host channel-post idempotency. Alerts also retain drafts from deleted channels and support copying or restoring them into an empty composer. Ordinary exit waits for pending channel posts to receive admission replies. An attached client also waits for pending Session messages.
- **Draft images**: A Session conversation owns its pending images. Submission moves them into the submitted prompt, and recovery moves them back to the composer or into a recovered draft. The runtime owns clipboard staging files until removal, host acceptance, or shutdown. It keeps a file available while another retained draft or pending send still references it. A copied file follows the same staging lifecycle as a bitmap.
- **Retained text reads (`ClientReads`)**: Full content reads (`record_text`) match on `(target, RetainedEntry { record; entry }, field)` and UTF-8 byte offsets to page large outputs and finish deferred copies even after switching Sessions.
- **Panels and covered stack**: `ClientSnapshot` holds one active `PanelState` and a stack of covered panels preserving filters, editors, scroll, and `FocusReturn`. Config renders one scrollable grouped list (`Setup` when unconfigured, `Session`, `Providers & extensions`, and `Client`) and covers itself with `ChoicePicker`, `BackdropDim`, `ModelPicker`, `Tools`, compact collection views (`Providers`, `MCP mounts`, `Lifecycle hooks`), or detail forms. Profiles cover their list with a profile form. Path pickers can cover an editor, and clicking the footer working directory opens a picker from the composer. Inline `Ctrl+R` history search reuses the composer editor directly (stashing the original draft and rendering a compact chronological tray above the composer) without a modal panel. The shared multiline editor uses the terminal editor widget with wrapping and standard Enter newline handling. `PathPicker` bounds listings to 512 entries per folder and 12 inline expansions, cancelling superseded reads in one dedicated worker.
- **Session creation**: The client keeps a valid last Session even when a Channel is active. A new draft holds creation options until the first message sends a `SessionSetup` with its selector. Host snapshots provide the facts used for later Session bindings. Confirmed deletion evicts the known subtree from conversation and panel caches and moves a deleted selection to a fresh draft.
- **Management replies**: Profile replies update the originating page. Independent Status and Context sheets request host status or a Session context breakdown when opened. A context reply belongs to the requesting panel and Session.
- **Rewind**: The picker identifies an earlier user prompt, scrolls the conversation reader live to the highlighted prompt above the Compact Dock (stashing the prior scroll bookmark on `PanelState.Rewind` and restoring it on cancel, fork, or conversation switch, while retiring covered Rewind panels without restoring on `Accepted`), and reads the prompt's exact text. The draft reply applies only to the originating panel, Session, and editor revision. The client sends the rewind control and restores the prompt after the host acknowledges it.
- **Waiting turns**: The client renders open questions from the Session snapshot and task progress from task records. A parked question can stay visible without an active model step.
- **Settings writes**: Global edits build full typed sections and submit one versioned write at a time for host configuration validation, refreshing defaults for unbound drafts and retiring stale reads on success. Failed writes keep edits open. The `/reload` command sends a typed settings request. The reply refreshes configuration views and shows confirmation or a notice in the footer. Session tool selections arrive independently in Session snapshots.
- **Client preferences** save atomically to `tui.json` off-loop. Config and hidden-stage shortcuts share one pending save. The matching success commits preferences and merges the shortcut display into the current stage interaction, preserving camera and overlay changes. A PMX shortcut keeps the live preferred graphics backend. Config display edits and graphics-capability changes can recompute it. Stale replies leave state alone. A failed save releases admission and displays its notice in Config or the hidden-stage hint bar.
- **Generic tool presentation**: Tool items render host `summary` text through one generic argument/result formatter; no TUI code branches on tool names.

## Event processing and transcript layout

Events commit strictly in order on the `UiApp` loop:

1. Decoded key batches apply focus, dismissal, and mode changes between keys, coalescing only adjacent plain grapheme insertions.
2. Each event reconciles only affected conversations/controls, commits the new snapshot, and schedules effects (queueing synchronous effect results until all triggered effects are scheduled).
3. `TerminalClientRuntime` uses `AfterUpdate` and `BeforeFrame` to publish in-app activity to both character views and latch completed avatar frames. Terminal focus reports update desktop notification suppression. Mouse releases and passive movement leave the character's idle timestamp alone.
4. Exiting a standalone client stops its host; exiting an attached client leaves the shared host running unless the user chooses **Stop tasks & exit** (or `/stop-host`). Local `!` commands always stop on client exit (via `UserShell` and `CommandProcess`, using `/usr/bin/setsid` process-group termination on Linux/WSL2 when available and process-tree fallback on macOS).

An external edit suspends terminal I/O. `UiApp` stops its reader, finishes terminal cleanup, and then starts the editor with inherited terminal I/O. The loop continues dispatching posted callbacks through the bounded mailbox while the editor owns the terminal. Attention notifications coalesce until output resumes. On resume the loop restores UI terminal modes and dispatches pending callbacks before applying the edit result, redrawing, and processing new input. `ExternalEditTarget` distinguishes a composer `EditorKey` from a panel scope and `PanelField`. Results carry their base revision. A stale or concurrently changed panel result moves into Alerts instead of overwriting the form.

`TerminalClientView` composes the optional avatar backdrop, full-width transcript or Landing Canvas, native-canvas Composer Dock, and the active sheet or dock. `InlineTray` renders slash commands above the composer. `ShortcutTray` renders one scrollable shortcut list below it. A strip above the transcript links parent, child, and channel member views through the same typed navigation actions as the browsers. `OmniModal` uses a centered `Ui.scrimModal` for `Ctrl+P`. These surfaces have separate contents and focus policies.

`TerminalLayout` classifies Standard Sheets and Compact Docks. Standard Sheets keep a fixed viewport share across filtering and covered views. Compact Docks shrink to bounded content. `TerminalPanels` owns the embedded top rule, focusable `PanelScroll.Content` fallback, pinned actions, bottom keybar, and scroll range. `Ui.focusScope` traps focus and the transition layer blocks composer submission while either surface is open. Keybar Escape and filter controls dispatch scoped panel gestures, so callbacks from a covered or replaced panel cannot act on its successor.

`ClientNavigation` opens browsers on their list and restores focus after covered views. Profiles and Channels retain a focusable list target while empty or loading. Inline filters replace the top rule without moving list rows. `/` or `Up` from row zero opens the filter, and `Enter` or `Down` returns to the list. Profiles filter loaded names; Channels filter loaded titles and IDs. `FocusPanelFilter` and `FocusPanelList` express focus changes. Single-letter shortcuts bind on the `ListBox` or its empty-list target, using distinct case-insensitive keys. Scalar fields and inline filters therefore receive ordinary typing without invoking list operations. Channel draft and live members share this list grammar. `ClientChannelDetails` owns eligibility checks. List hit zones resolve the clicked row through the displayed scroll position before stepping a Config choice or toggling a Session tree.

`QuickSetup` and the Config **Providers** collection share `ProviderPresets` (`Anthropic`, `OpenAI`, `DeepSeek`, `OpenAI-Compatible`, `ChatGPT`) and host credential presence metadata. The unified `ModelPicker` and `ChoicePicker` permission mode toggle apply the Session or draft binding before saving the global default, keying partial-success warnings by configuration section so unrelated saves do not clear an unresolved default-save failure. Draft `/tools` queries pass optional `profile` and refresh the unfiltered inherited baseline before applying filtered toggles. [Terminal client](terminal-client.md#panels-and-drawers) owns the user-facing keys and workflow.

- **Markdown and selections**: Markdig parses Markdown with source ranges at a 74-column prose measure. The transcript renders horizontal rules, task lists, GFM alerts, transparent code and diffs, and full-width tables with multi-line `<br>` cells over the native canvas without opaque fills blocking optional avatars. User messages render with a non-selectable left bar (`▐ `) and top and bottom divider rows; scrolling up pins a clickable transparent top row for the nearest preceding user prompt while `Follow` is false (staying hidden during live follow and keeping mouse-down press targets stable until drag movement starts). LaTeX formulas display as Unicode and copy as raw LaTeX. Conversation prose loads in full via background `record_text` slices while preserving streamed text across turn commits. `Reasoning` and `Tool` blocks render as independent blocks separated by a blank row with a non-selectable `┆ ` rail on body lines only; they default to a 1-line clipped header plus up to three lines of tail preview without collapsing on completion or auto-expanding on error, highlight the whole block (header, icon, rail, and collapsed preview body) on hover, and toggle full expansion on stationary clicks outside **Copy** and links. Expanding a `Tool` block uses an unclipped action/status header and displays formatted full arguments, output, and diff, tracking completeness for `Arguments`, `Text`, and `Diff` independently so chunked fields fetch on demand. Semantic read-only runs fold into tool trees. Code copies retain source ranges without gutters, and mouse wheel scrolling extends active reader drag selections across viewports. Expandable compacted seams stay out of copies. Source-based selections and scroll anchors survive appends and resizes independently of layout caches.
- **Activity and avatar**: The Composer Dock embeds the `horizon` rule (with a visual-only context progress track and clickable model and context buttons), input-mode prompt glyph (`❯` / `!`) sharing its semantic color with the bottom-left permission mode label (`auto`, `ask`, `plan`, `bypass`), and `datum` telemetry rule (with 2.5-second auto-dismissing confirmation toasts). When a private Session snapshot carries non-empty `todos`, `ClientBottomPane` renders a compact checklist strip above `horizon` with per-conversation expanded state (1 row collapsed, up to 8 scrollable rows expanded, auto-collapsing on switch or clear, hidden while `InlineTray`, `ShortcutTray`, `DockedGate`, or any panel is open, and shrinking or hiding first so the work pane keeps at least 4 rows; independent of Channel views and the subagent strip). The top strip displays only the parent link and active (`Running` or `Waiting`) direct children using their backend delegated task summaries. A single spinner runs at a time: on the latest visible active reasoning/tool header, on a transcript wait line only when no prose has started yet and no active header is visible, or beside `↓ N new lines · End` when scrolled up. The avatar view maps Session and streaming state to avatar expressions and gaze.
- **Avatar scrims**: Occupied UI surfaces pass frosted scrim bounds scaled by `backdrop_dim` (`0`–`100`, default `60`; `0` skips dimming) to `CellBuffer.DimRect` (Chars/Braille) or to the graphics worker (Kitty/Sixel) so empty landing areas stay full brightness while overlaid text stays readable.

Logical stage visibility selects the root before deciding whether a backdrop can be rendered. While hidden, the transition admits stage controls and runtime updates, and the stage consumes composer and palette input. `ClientNavigation` retains the covered view's focus and restores it when the stage closes. The fallback view retains the same restore action through resize, missing assets, and rendering failures.

## Terminal runtime (`Galatea.Terminal`)

### Input decoding and pointer capture

- `InputDecoder` consumes OSC, DCS, and Kitty graphics APC replies (`ESC _ G … ST`), emitting events only for recognized replies (`a=q`, DA1, `CSI 16 t`). `ESC` followed by any other printable byte (including `_` and `^`) decodes as `Alt+<key>`.
- Ambiguous prefixes (`ESC`, `ESC [`, `ESC O`, `ESC _`) flush as `Esc`, `Alt+[`, `Alt+O`, or `Alt+_` after a 30 ms quiet period so subsequent keys are not swallowed.
- Elements opt into right-button dragging via `Bindings.RightDrag`. Accepted drags capture that button across movement, redraw, and resize until release (or removal/covering of the control), suppressing `RightClick`; stationary releases invoke `RightClick`.
- Left-button input gives element `Drag` bindings first refusal, including readers, editors, and the PMX stage. A stationary release resolves the committed hit target. Moving to another cell latches a frame range and suppresses clicks and outside-modal dismissal. Passive text supports release-based double-click word selection.
- Frame gestures snapshot text and selection metadata from the last successful presentation. Release compares the selected text and `NoSelect` mask against the current presentation. `CellBuffer` excludes decorative cells, rejoins `Ui.wrapped` soft breaks, and styles complete graphemes before `FrameOutput` diffs them. Foreground writes replace the backdrop's cell metadata. Reader and editor selections expose a `[Copy selection]` action. Clipboard delivery shares one in-flight operation across copy sources, and failed frame copies retain their text for retry.

### Event loop and mailbox (`UiApp`, `UiMailbox`)

Each `UiApp.RunAsync` atomically claims exclusive ownership of the terminal device until the run ends, including while suspended for an external editor. Concurrent calls fail, and already-cancelled tokens exit without touching the device. Cleanup always runs if `Start` was attempted, waiting for reader, writer, subscriptions, and cancellation callbacks before releasing ownership.

- **Bounded admission (`UiMailbox`)**: Input and posted actions share an ordered queue. Input allows 32 batches and 1 MiB of accounted payload (2 bytes per UTF-16 code unit plus 64 bytes per event), pausing reads when full without dropping input. Oversized pastes wait for exclusive admission up to a 33 MiB hard cap (covering the 16 MiB paste limit), and device reads cap at 8,192 bytes.
- **Posted actions**: Reserve 256 slots separate from input (`TryPost` returns `false` when full/closed; `Post` throws; `PostAsync` awaits capacity). Repaint, resize, and output-ready signals coalesce outside the queue and are checked between bounded input slices.
- **Frame pacing and hooks**: `UiApp` coalesces invalidations on `frameInterval` (default 16 ms; `0` disables pacing) and draws nothing while idle. `AfterUpdate` runs after input/action/resize batches; `BeforeFrame` runs before frame composition; `FrameCompleted` reports monotonic write-completion timestamps.

### Differential output and capability probing

`TerminalWriter` serializes all startup, capability-query, frame, and cleanup bytes with at most one write in flight. While output is busy, input processing continues and marks state dirty for the next deadline. `TerminalPresentation` tracks the last successfully written baseline, repaint generation, and hit-test layout so partial writes never commit and stale deltas are rejected. `ITerminalDevice.Write` honors cancellation; cleanup closes incomplete escape sequences and restores modes within a 250 ms write budget, falling back to OS terminal restoration if blocked. Repeated glyphs can pre-validate segmentation via `PreparedGlyph`.

The UI loop captures the current terminal occupancy before dispatching clipboard work. The worker reads the environment and encodes the control sequence outside the locks, then rechecks the occupancy and queues the request in the single-slot mailbox.

When the writer is idle, the loop takes the request under the mailbox lock and submits it after releasing the lock. Caller cancellation withdraws a queued request until the loop takes it; an in-flight write waits for the device while the terminal stays owned. Copies have no cooldown. If a clipboard write fails, the writer sends CAN and ST before a full repaint; a failed recovery write triggers terminal cleanup.

Opening an external editor discards any copy intent still waiting for record text. Suspension and shutdown close clipboard admission and settle outstanding receipts, cancelling and joining active output before releasing the device. Resume creates a fresh occupancy so delayed workers cannot write to the restored terminal.

At startup, `TerminalCapabilities` enters raw mode and the alternate screen, enables mouse, bracketed paste, and focus reporting, and runs one bounded capability probe before the first frame:

| capability | when reported | fallback |
|---|---|---|
| foreground/background colors (`OSC 10/11`) | Derive dark/light semantic foregrounds on native canvas | Default canvas with named ANSI 16 semantic colors |
| color depth | 24-bit TrueColor | 256-color or 16-color palette |
| synchronized output (`DEC 2026`) | Wrap cell updates as one atomic write | Write changed cells directly |
| enhanced keyboard reporting | Distinguish chords like `Shift+Enter` | Standard documented bindings |
| color-scheme change notifications | Live light/dark palette updates | Keep startup colors until restart |

Known-broken capabilities in specific terminals or multiplexers are disabled automatically, and all changed modes are restored on exit or fatal error. See [Testing](testing.md#client-acceptance) for terminal and client test coverage.
