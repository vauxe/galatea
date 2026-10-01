# Galatea.Tui

Tui presents conversations and handles client-side interaction. It depends on
[Protocol](../Galatea.Protocol/README.md) for backend communication and
[Terminal](../Galatea.Terminal/README.md) for terminal input, output, layout,
focus, and text editing. The shared backend owns agent execution, so multiple
clients can read the same Session independently.

Tui builds its transcript and panels as `Galatea.Terminal` elements and renders
them through that project's terminal host. It has no Hex1b dependency. Tui owns
conversation presentation and the interaction model; Terminal owns the generic
terminal controls and drawing primitives.

## Files and flow

| file | responsibility |
|---|---|
| [ClientTransition.fs](ClientTransition.fs) | Complete pure transition: event handling, navigation, Git refresh decisions, and affected presentation reconciliation. Shared by the host and interaction scenarios. |
| [ClientFeedback.fs](ClientFeedback.fs) | Retain owned unresolved conditions and derive stable, dismissible announcements without a notification history. |
| [ClientState.fs](ClientState.fs) | Pure transitions for messages, notifications, history, references, reader and Settings visibility, picker fields, capability paging, goal edits, and per-message admission recovery. Keeps each pending submission's draft and recovery status together; returns effects instead of performing I/O. |
| [ClientNavigation.fs](ClientNavigation.fs) | Restore nested and cross-Session source pages, controls, and per-Session browser scroll, including accepted replies while the page is hidden; Terminal resolves available controls. |
| [ClientPresentation.fs](ClientPresentation.fs) | Reconcile affected transcript projections and prepare reader layouts from immutable snapshots. |
| [ClientChrome.fs](ClientChrome.fs) | Derive compact Session identity, reserved attention, activity, and complete Status details shared by the conversation and browsers. |
| [ClientEffects.fs](ClientEffects.fs) | Execute bounded ordered connection writes, single-flight clipboard operations, and serialized background preference saves, with correlated results and bounded shutdown. |
| [ClientGit.fs](ClientGit.fs) | Read optional local branch metadata with bounded output and cancellation; ClientState correlates results with their conversation and directory. |
| [CommandAvailability.fs](CommandAvailability.fs) | Explain local command prerequisites without predicting backend admission. |
| [ConversationLinks.fs](ConversationLinks.fs) | Distinguish HTTP(S) links from workspace file locations and parse source line numbers. |
| [Connection.fs](Connection.fs) | Connect, perform the readiness handshake, send and read bounded JSON Lines, and explicitly reconnect. App supplies the backend launch command. |
| [Transcript.fs](Transcript.fs) | Parse and lay out Markdown, code, diffs, and tables while preserving source positions, reading positions, and separate body and generated-summary selections through wrapping and updates; bound folded command previews by screen rows. |
| [ToolPresentation.fs](ToolPresentation.fs) | Project readable structured content and result-first tool output; keep arguments, metadata, and ordered source records in explicit diagnostics. |
| [CodeHighlight.fs](CodeHighlight.fs) | Tokenize supported code and diff lines for display. This is a lightweight highlighter, not a language parser. |
| [ConversationView.fs](ConversationView.fs) | Turn transcript rows and per-cell styles into terminal elements and translate pointer and reader-key actions. |
| [ElementExtensions.fs](ElementExtensions.fs) | Add fluent sizing and event bindings to Terminal elements. |
| [CommandCompletion.fs](CommandCompletion.fs) | Filter command suggestions from editor text and retain selection and token-scoped dismissal state. |
| [TerminalPanels.fs](TerminalPanels.fs) | Build Session selection, search, file and Git pickers, reader controls, Settings and interface preference forms. Own panel editing and dismissal bindings; read preferences and drafts from the client snapshot. |
| [TerminalLayout.fs](TerminalLayout.fs) | Derive composer, picker, and conversation/reader arrangement from terminal rows and columns. |
| [TerminalTheme.fs](TerminalTheme.fs) | Define shared text, surface, focus, and selection styles for Auto and explicit high-contrast appearances; preserve terminal defaults when its background is unknown. |
| [TerminalClient.fs](TerminalClient.fs) | Run the client, hold its current snapshot and resources, compose the screen, commit transitions, execute effects, and run noninteractive local commands and the single-request client. |
| [UserShell.fs](UserShell.fs) | Run and interrupt client-owned local commands, capture bounded output, and clean up child processes. |
| [ClientPreferences.fs](ClientPreferences.fs) | Validate and save local display and key preferences, and access the clipboard. |
| [TerminalKeys.fs](TerminalKeys.fs), [TerminalInput.fs](TerminalInput.fs) | Apply TUI key bindings, normalize legacy key chords, and keep wheel scrolling from changing keyboard focus. |

```text
User action / backend notification
                 ↓
         ClientTransition.update
            ↙          ↘
     updated state    effects
           ↓             ↓
    Terminal elements ClientEffects / host resources
           |             ↓
           ↓          result events → update
    Terminal.UiApp
           ↓
     terminal frames
```

Start with `ClientTransition.update`, then `TerminalClient.runWith`. Editor and
reader state survive redraws and Session changes. The full-width composer and
footer follow the [screen layout](../../docs/client.md#screen), keeping context,
action hints and bottom spacing stable in ordinary windows. Empty conversations show brief
guidance near the top; welcome text stays separate from Session transcripts.
A Session retains its last inspected item when the reader closes. Settings
occupies the work area. Files and Changes temporarily fill the terminal;
compact pickers appear over the current view. Esc and Ctrl+C dismiss pickers
without interrupting agent work. Slash-command suggestions stay above the
composer and keep editing focus there. Workspace queries update only their
originating request and Session, so a late reply cannot reopen a dismissed
picker. Closing a client stops its own user commands; admitted agent work
belongs to the backend.

Interaction and wire contracts belong to [Client](../../docs/client.md).
The [responsibility boundaries](../../docs/client.md#state-and-module-responsibilities)
describe the state, presentation and effect modules; [status](../../docs/status.md#client-architecture)
records implementation and verification scope.
[The project file](Galatea.Tui.fsproj) lists compilation order and dependencies.
