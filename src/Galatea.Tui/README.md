# Galatea.Tui

Tui presents conversations and runs user interaction with Hex1b. It depends
only on [Protocol](../Galatea.Protocol/README.md); the shared backend owns agent
execution. Multiple clients can read the same Session independently.

## Files and flow

| file | responsibility |
|---|---|
| [ClientState.fs](ClientState.fs) | Pure transitions for messages, notifications, history, references, reader and Settings visibility, temporary pickers, and uncertain admission. Returns effects instead of performing I/O. |
| [Connection.fs](Connection.fs) | Connect, perform the readiness handshake, send and read bounded JSON Lines, and explicitly reconnect. App supplies the backend launch command. |
| [Transcript.fs](Transcript.fs) | Lay out Markdown and preserve reading positions and source-based selections through wrapping and updates. |
| [ConversationView.fs](ConversationView.fs) | Draw the transcript with Hex1b and translate pointer and reader-key actions. |
| [ComposerRenderer.fs](ComposerRenderer.fs) | Size, wrap, and scroll the message editor, map pointer positions to the draft, and render text with Hex1b. |
| [CommandCompletion.fs](CommandCompletion.fs) | Filter command suggestions from the editor text and retain selection and dismissal state. |
| [TerminalPanels.fs](TerminalPanels.fs) | Session selection, search, file and Git pickers, reader controls, Settings forms, and actions. |
| [TerminalLayout.fs](TerminalLayout.fs) | Derive composer, picker, and conversation/reader arrangement from terminal rows and columns. |
| [TerminalTheme.fs](TerminalTheme.fs) | Derive readable colors from the terminal background and share text, surface, border, focus, and selection styles. |
| [TerminalClient.fs](TerminalClient.fs) | Own editors, render the screen, dispatch events, execute effects, and hand the terminal to interactive programs. Also implements the single-request client. |
| [UserShell.fs](UserShell.fs) | Run and interrupt client-owned local commands, capture bounded output, and clean up child processes. |
| [ClientPreferences.fs](ClientPreferences.fs) | Validate and save local display and key preferences, and access the clipboard. |
| [TerminalKeys.fs](TerminalKeys.fs), [TerminalInput.fs](TerminalInput.fs) | Apply key bindings, preserve Ctrl+_ outside pasted text, and keep wheel scrolling from changing keyboard focus. |

```text
User action / backend notification
                 ↓
         ClientState.update
                 ↓
       updated state + effects
                 ↓
TerminalClient renders and executes effects
     ↙             ↓              ↘
Connection     Clipboard       User shell
```

Start with `ClientState.update`, then `TerminalClient.runWith`. Editor and
reader state survive redraws and Session changes. The full-width composer stays
at the bottom above one read-only status row. Empty conversations show brief
guidance near the top; welcome text stays separate from Session transcripts.
A Session retains its last inspected item when the reader closes. Settings
occupies the work area.
Files and Changes temporarily fill the terminal; compact pickers appear over
the current view. Esc and Ctrl+C dismiss pickers without interrupting agent work.
Slash-command suggestions stay above the composer and keep editing focus there.
Workspace queries update only
their originating request and Session, so a late reply cannot reopen a
dismissed picker. Closing a client stops its own user commands; admitted agent
work belongs to the backend.

Interaction and wire contracts belong to [Client](../../docs/client.md).
[The project file](Galatea.Tui.fsproj) lists compilation order and dependencies.
