# Galatea.Tui

Tui presents conversations and handles client-side interaction. It depends on
[Protocol](../Galatea.Protocol/README.md) for backend communication and
[Terminal](../Galatea.Terminal/README.md) for input, output, layout, focus, and
text editing. It builds transcripts and panels as Terminal elements. The shared
backend owns agent execution. Each client owns its interaction state and local
commands.

## Source map

| files | responsibility |
|---|---|
| [ClientTransition.fs](ClientTransition.fs) | Combine event handling, navigation, Git refresh decisions, and presentation updates in one pure transition. |
| [ClientState.fs](ClientState.fs), [ClientFeedback.fs](ClientFeedback.fs) | Define client state and event rules. Track pending request recovery, commands, and unresolved conditions. Return effects for I/O. |
| [ClientNavigation.fs](ClientNavigation.fs) | Manage focus, nested return paths, and restoration of browser scroll positions. |
| [ClientPresentation.fs](ClientPresentation.fs), [ClientChrome.fs](ClientChrome.fs) | Update transcript projections and prepare reader layouts. Derive shared context and status. |
| [Connection.fs](Connection.fs), [ClientEffects.fs](ClientEffects.fs) | Connect and perform the handshake. Exchange bounded JSON Lines. Serialize sends and preference saves. Execute clipboard operations. App supplies the backend launch command. |
| [ClientGit.fs](ClientGit.fs), [UserShell.fs](UserShell.fs) | Read local branch metadata and run client-owned noninteractive commands with bounded capture and cancellation. |
| [Transcript.fs](Transcript.fs), [CodeHighlight.fs](CodeHighlight.fs), [ToolPresentation.fs](ToolPresentation.fs) | Lay out Markdown and highlight code. Track source-based selection and reading positions. Present tool results. |
| [ConversationView.fs](ConversationView.fs), [TerminalPanels.fs](TerminalPanels.fs) | Compose conversation, browser, reader, Settings, and preference elements and their actions. |
| [CommandAvailability.fs](CommandAvailability.fs), [CommandCompletion.fs](CommandCompletion.fs), [ConversationLinks.fs](ConversationLinks.fs) | Define command prerequisites and suggestions. Interpret external and workspace links. |
| [TerminalLayout.fs](TerminalLayout.fs), [TerminalTheme.fs](TerminalTheme.fs), [ElementExtensions.fs](ElementExtensions.fs) | Define screen geometry, styles, and fluent element configuration. |
| [ClientPreferences.fs](ClientPreferences.fs), [TerminalKeys.fs](TerminalKeys.fs), [TerminalInput.fs](TerminalInput.fs) | Manage preferences, clipboard helpers, and editing bindings. Normalize terminal key aliases. |
| [TerminalClient.fs](TerminalClient.fs) | Own the current snapshot and host resources. Compose and prepare frames. Commit transitions and execute effects. Provide the single-request client. |

```text
User action / backend notification
                 |
         ClientTransition.update
            /          \
     updated state    effects
           |             |
    Terminal elements  host executes I/O
           |             |
    Terminal.UiApp     result events -> update
           |
     terminal frames
```

Start with `ClientTransition.update`, then `TerminalClient.runWith`. The host
commits each transition under one gate before executing its effects. Editor and
reader snapshots survive redraws and Session changes. Closing a client stops its
local commands. Admitted agent work remains with the backend.

Read the [client architecture](../../docs/client-architecture.md) for state,
effects, and rendering, and the [terminal client](../../docs/terminal-client.md)
for interaction rules. The [client protocol](../../docs/client.md) defines wire
messages. [Client testing and acceptance](../../docs/client-acceptance.md)
defines the required regression cases and terminal checks. [Implementation
status](../../docs/status.md#client-architecture) records verification and
remaining gaps. [Galatea.Tui.fsproj](Galatea.Tui.fsproj) lists compilation order
and dependencies.
