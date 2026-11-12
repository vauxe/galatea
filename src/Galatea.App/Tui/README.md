# Galatea.Tui

Tui is an App module group that presents conversations and handles client interaction. It depends on
[Protocol](../Protocol/README.md) for backend communication and
[Terminal](../Terminal/README.md) for input, output, layout, focus, and
text editing. It builds transcripts and panels as Terminal elements. The shared
backend owns agent execution. Each client owns its interaction state and local
commands.

## Source map

`ClientWorkspaceReads` validates workspace replies against their pending requests before state and navigation updates.
Pagination comes from each saved request. Response handlers update accumulated entries and their cursor together; navigation restores existing state.
Directory reads use pending requests and page identities, without a second request index.
Panels and readers retain typed workspace text through rendering and capture actions.
Open page results live in one table; navigation and pending requests retain page identities.
Each page owns its directory tree and continuation cursors.
Closed browser snapshots transfer to new page identities when reopened; they receive no late responses.
Request supersession and feedback use typed operation keys. History and workspace searches have independent owners.
Field editors own text and editing history. Configuration drafts identify edited fields and their reviewed version.

| files | responsibility |
|---|---|
| [ClientTransition.fs](ClientTransition.fs) | Combine event handling, navigation, Git refresh decisions, and presentation updates in one pure transition. |
| [ClientIdentity.fs](ClientIdentity.fs) | Define page kinds, setting fields, and local states. Keep display labels separate from their identity. |
| [ClientModel.fs](ClientModel.fs) | Define the client snapshot, actions, effects, and local value rules. Share exact output selection between display and copy. |
| [ClientEditors.fs](ClientEditors.fs) | Own the shared editor store, typed field scopes, panel actions, saved-default confirmation, and page-editor lifetime. |
| [ClientConversations.fs](ClientConversations.fs) | Own conversation lookup and merging of local, delivered, and retained items. Preserve exact content under source identity. |
| [ClientShell.fs](ClientShell.fs) | Project shell output into display entries and sourced message content without accessing global client state. |
| [ClientRequests.fs](ClientRequests.fs) | Allocate request identities, match responses, supersede requests, and assign feedback ownership. |
| [ClientReads.fs](ClientReads.fs) | Own retained reads, chunk progression, source validation, and deferred copying. |
| [ClientState.fs](ClientState.fs), [ClientFeedback.fs](ClientFeedback.fs) | Coordinate client events and delivery recovery. Track unresolved conditions and derive displayed notices. Return effects for I/O. |
| [ClientNavigation.fs](ClientNavigation.fs) | Manage focus, nested return paths, and restoration of browser scroll positions. |
| [ClientComposer.fs](ClientComposer.fs), [ClientBottomPane.fs](ClientBottomPane.fs) | Share composer eligibility and geometry across input and presentation. Select contextual hints and compose the bottom pane without host resources. |
| [ClientPresentation.fs](ClientPresentation.fs), [ClientChrome.fs](ClientChrome.fs) | Consume explicitly changed conversation targets and prepare the current frame's reader layouts. Derive shared context and status. |
| [ClientEffects.fs](ClientEffects.fs) | Use App's injected communication interface. Serialize connection sends and report completion. |
| [ClientGit.fs](ClientGit.fs), [UserShell.fs](UserShell.fs) | Read local branch metadata and run client-owned noninteractive commands with bounded capture and cancellation. |
| [TranscriptTypes.fs](TranscriptTypes.fs), [TranscriptSummaryLayout.fs](TranscriptSummaryLayout.fs) | Define transcript entries, source positions, row geometry, and semantic summary layout. |
| [TranscriptMarkdown.fs](TranscriptMarkdown.fs), [TranscriptLayout.fs](TranscriptLayout.fs), [CodeHighlight.fs](CodeHighlight.fs) | Classify Markdown, highlight code, and lay out complete or appended content. |
| [Transcript.fs](Transcript.fs), [ToolPresentation.fs](ToolPresentation.fs) | Track source-based selection and reading positions. Present tool results. |
| [ConversationView.fs](ConversationView.fs), [TerminalPanels.fs](TerminalPanels.fs) | Compose the conversation and dispatch panel variants to their views. |
| [PanelContracts.fs](PanelContracts.fs), [PanelControls.fs](PanelControls.fs) | Define frame inputs, navigation-safe controls, source readers, and the owned tool-details cache. |
| [SessionsPanel.fs](SessionsPanel.fs), [WorkspacePanel.fs](WorkspacePanel.fs), [HistorySearchPanel.fs](HistorySearchPanel.fs), [ReferencePanel.fs](ReferencePanel.fs), [ReaderPanel.fs](ReaderPanel.fs) | Present independent browsers and readers under their page identities. |
| [QuestionPanel.fs](QuestionPanel.fs), [ItemPanel.fs](ItemPanel.fs), [SettingsPanel.fs](SettingsPanel.fs), [ModelPanel.fs](ModelPanel.fs), [SetupPanel.fs](SetupPanel.fs) | Present typed question, retained-item, and configuration state without owning editor storage. |
| [GoalPanel.fs](GoalPanel.fs), [BudgetPanel.fs](BudgetPanel.fs), [ToolsPanel.fs](ToolsPanel.fs), [CallPanel.fs](CallPanel.fs) | Present Session controls and execution facts. The other focused panel modules present preferences, references, notices, and navigation. |
| [CommandAvailability.fs](CommandAvailability.fs), [CommandCompletion.fs](CommandCompletion.fs), [ConversationLinks.fs](ConversationLinks.fs) | Define command prerequisites and suggestions. Interpret external and workspace links. |
| [TerminalLayout.fs](TerminalLayout.fs), [TerminalTheme.fs](TerminalTheme.fs), [ElementExtensions.fs](ElementExtensions.fs) | Define screen geometry, styles, and fluent element configuration. |
| [ClientPreferences.fs](ClientPreferences.fs), [TerminalKeys.fs](TerminalKeys.fs), [TerminalInput.fs](TerminalInput.fs) | Manage display preferences and clipboard helpers. Define the fixed key bindings and normalize terminal key aliases. |
| [AvatarView.fs](AvatarView.fs) | Own optional character presentation, map assistant streaming to animation, and retain conversation operation after renderer failure. |
| [TerminalClientRuntime.fs](TerminalClientRuntime.fs) | Own the current snapshot, connection, and running effects. Commit events and coordinate resource shutdown. |
| [TerminalClientView.fs](TerminalClientView.fs) | Prepare each frame's composer, commands, panels, and layers from its snapshot and live action callbacks. |
| [TerminalClient.fs](TerminalClient.fs) | Assemble the terminal client's resource lifetimes and run it. |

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

Start with `ClientTransition.update`, then `TerminalClient.runWith`.
Hosts and interaction tests share this complete event entry. The host
commits each transition on the `UiApp` event loop before executing its effects. Background results
await admission to its bounded mailbox. Synchronous
effect results wait until those effects have been scheduled. Editor and
reader snapshots survive redraws and Session changes. Closing a client stops its
local commands. Admitted agent work remains with the backend.

Read the [client architecture](../../../docs/client-architecture.md) for state,
effects, and rendering, and the [terminal client](../../../docs/terminal-client.md)
for interaction rules. The [client protocol](../../../docs/client.md) defines wire
messages. [Client testing and acceptance](../../../docs/client-acceptance.md)
defines the required regression cases and terminal checks. [Implementation
status](../../../docs/status.md#client-architecture) records remaining client gaps. [Galatea.App.fsproj](../Galatea.App.fsproj) lists compilation order
and dependencies.
