namespace Galatea.Tui

open System
open System.Text.RegularExpressions
open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal ReferencePanel =
    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let changePage = renderChangePage frame

        let candidates = ClientComposer.referenceCandidates state
        let selected = ClientComposer.referenceSelected state
        let channel = state.activeChannel.IsSome

        let rows =
            if channel then
                let members = ClientComposer.referenceMembers state

                let paths =
                    ClientComposer.referencePaths state
                    |> List.filter (fun path -> not (List.contains path members))

                [ if not members.IsEmpty then
                      yield ("Members", None)

                      for handle in members do
                          yield "@" + handle, Some handle
                  if not paths.IsEmpty then
                      yield ("Paths", None)

                      for path in paths do
                          yield path, Some path ]
            else
                candidates |> List.map (fun path -> path, Some path)

        let token index =
            rows |> List.tryItem index |> Option.bind snd

        let keys action =
            ClientKeys.keysFor action |> String.concat "/"

        let action = if candidates.IsEmpty then " refresh" else " insert"

        [ yield
              (text (
                  (if channel then "References · " else "Paths · ")
                  + keys KeyActionId.ComposerSend
                  + action
                  + " · "
                  + keys KeyActionId.PanelDismiss
                  + " close"
              ))

          if panel.referenceSearch |> Option.exists (fun search -> search.paths.IsNone) then
              yield (text "Searching paths…")
          elif candidates.IsEmpty then
              yield (text "No matching paths")

          yield
              (Ui.listBox
                  { Items = List.map fst rows
                    ValueColumns = []
                    SectionHeaders =
                      rows
                      |> List.indexed
                      |> List.choose (fun (i, (_, token)) -> if token.IsNone then Some i else None)
                      |> Set.ofList
                    Dividers = Set.empty
                    ActivateOnClick = true
                    ActiveWhenUnfocused = true
                    ViewKey = Some(panel.listViewKey PanelListSlot.Completion)
                    Selected =
                      rows
                      |> List.tryFindIndex (fun (_, token) -> token.IsSome && token = selected)
                      |> Option.defaultValue 0
                    OnFocus =
                      fun index ->
                          token index
                          |> Option.iter (fun path ->
                              changePage (
                                  PanelAction.SelectList(
                                      { panel = PanelKind.Reference
                                        slot = PanelListSlot.Completion },
                                      path
                                  )
                              ))
                    OnActivate =
                      fun index ->
                          token index
                          |> Option.iter (fun path -> dispatch (ClientAction.CompleteReference path)) }
               |> Ui.pointerRows (List.map snd rows)
               |> Ui.key (PanelControlKey.list PanelKind.Reference PanelListSlot.Completion)
               |> Ui.fixedHeight (max 1 (min (if channel then 8 else 6) rows.Length)))

          for notice in Option.toList panel.notice do
              yield (Ui.wrapped notice) ]

module internal HistorySearchPanel =
    let view (frame: PanelRenderFrame) (page: HistoryPage option) =
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let queryText = ClientEditors.pageText panel PanelField.Query ""
        let button = renderButton frame
        let list = renderList frame

        let search cursor =
            dispatch (ClientAction.SearchHistory cursor)

        PanelContent.build {

            yield
                Ui.horizontal
                    [ renderPageEntryAccept frame "Find in conversation" PanelField.Query queryText (fun () ->
                          search None)
                      |> Ui.fillWidth
                      renderHintButton
                          frame.palette
                          (PanelControlKey.button panel.name PanelButton.Submit)
                          "Search"
                          (fun () -> search None) ]
                |> Ui.fixedHeight 1

            if page |> Option.exists (fun page -> page.entries.IsEmpty && page.cursor.IsSome) then
                yield (text "Search incomplete. Continue to search older history.")

            let entries = page |> Option.map _.entries |> Option.defaultValue []

            match page with
            | None ->
                yield
                    (mutedNote
                        frame
                        (if panel.request.IsSome then
                             "Searching conversation…"
                         else
                             "Type a keyword and press Enter to search."))
            | Some _ when entries.IsEmpty -> yield (mutedNote frame "No matching messages.")
            | Some _ ->
                yield
                    (list (
                        entries
                        |> List.map (fun result ->
                            let excerpt = Regex.Replace(result.text, @"\s+", " ").Trim()

                            let rowLabel =
                                if excerpt = "" then
                                    safeDisplay result.label
                                else
                                    safeDisplay result.label + " · " + safeDisplay excerpt

                            result.id,
                            rowLabel,
                            fun () ->
                                match result.record with
                                | Some record ->
                                    dispatch (
                                        ClientAction.RevealSearchResult(HistoryTarget.displayed record result.id)
                                    )
                                | None ->
                                    dispatch (ClientAction.Notice "The full message for this result is unavailable."))
                    ))

                for cursor in page |> Option.bind _.cursor |> Option.toList do
                    yield (button PanelButton.MoreResults "More results" (fun () -> search (Some cursor)))

            yield renderMenuHint frame "↑↓ select · Enter open · Esc close"
        }

module internal PromptHistoryPanel =
    let view (frame: PanelRenderFrame) =
        let panel = frame.panel
        let field = PanelField.PromptHistoryQuery
        let editor = ClientEditors.pageEditor panel field ""
        let prompts = ClientState.promptHistory panel frame.state
        let selected = ClientState.selectedPrompt panel prompts
        let dispatch = renderDispatch frame
        let change = renderChangePage frame
        let listKey = ClientState.promptHistoryList

        let select index =
            prompts
            |> Array.tryItem index
            |> Option.iter (fun prompt -> change (PanelAction.SelectList(listKey, prompt)))

        let setQuery editor =
            change (PanelAction.SetField(field, editor))

        let usePrompt target =
            dispatch (ClientAction.UsePromptHistory target)

        let filter =
            Ui.editor
                { Editor = editor
                  OnChange = setQuery
                  Prompt = "⌕ "
                  PromptStyle = TerminalTheme.foreground frame.palette.Accent
                  Placeholder = "Filter history…"
                  Wrap = false
                  Multiline = false
                  MinimumRows = 1
                  MaximumRows = 1 }
            |> Ui.key (PanelControlKey.entry panel.name field)
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                renderConfigurePanelEditor frame editor setQuery bindings
                TerminalKeys.configureEditorAccept (fun () -> usePrompt None) bindings
                bindings.Bind(KeyPress.Of Key.Up, fun () -> select (selected - 1))
                bindings.Bind(KeyPress.Of Key.Down, fun () -> select (selected + 1)))

        let results =
            if prompts.Length = 0 then
                mutedNote frame "No matching prompts." |> Ui.fixedHeight 1
            else
                Ui.listBox
                    { Items = prompts |> Array.map ClientChrome.singleLine |> Array.toList
                      ValueColumns = []
                      SectionHeaders = Set.empty
                      Dividers = Set.empty
                      ActivateOnClick = true
                      ActiveWhenUnfocused = true
                      ViewKey = Some(panel.listViewKey PanelListSlot.Main)
                      Selected = selected
                      OnFocus = select
                      OnActivate = fun index -> prompts |> Array.tryItem index |> Option.iter (Some >> usePrompt) }
                |> Ui.pointerRows (prompts |> Array.map Some |> Array.toList)
                |> Ui.key listKey.terminalKey
                |> Ui.bind TerminalKeys.configureControl
                |> Ui.fixedHeight (min prompts.Length (max 1 (min 6 (frame.height - 2))))

        PanelContent.build {

            Ui.horizontal
                [ filter |> Ui.fillWidth
                  if prompts.Length > 0 then
                      renderHintButton
                          frame.palette
                          (PanelControlKey.button panel.name PanelButton.Submit)
                          "Use"
                          (fun () -> usePrompt None) ]

            results
            renderMenuHint frame "↑↓ select · Enter use · Esc cancel"
        }

module internal ToolsPanel =
    let private rowLabel width checkedTool (item: CapabilityEntry) =
        let marker = if checkedTool then "[✓] " else "[ ] "
        let name = marker + ClientChrome.singleLine item.name
        let columns = max 0 (width - 2)

        let source =
            " ["
            + ClientChrome.singleLine (CapabilityEntry.sourceLabel item.name item.source)
            + "]"

        let full =
            if TextWidth.measure (name + source) <= columns then
                name + source
            else
                name

        let description = ClientChrome.singleLine item.description
        let remaining = columns - TextWidth.measure full

        if remaining > 3 && not (String.IsNullOrWhiteSpace description) then
            full + " · " + ClientChrome.abbreviate (remaining - 3) description
        else
            ClientChrome.abbreviate columns full

    let private details height (frame: PanelRenderFrame) (item: CapabilityEntry) =
        let source =
            CapabilityEntry.sourceLabel item.name item.source |> ClientChrome.singleLine

        let note =
            if item.description_truncated = Some true then
                " · Description truncated at 1,024 UTF-8 bytes"
            else
                ""

        Ui.vertical [ mutedNote frame (source + note); Ui.wrapped (safeDisplay item.description) ]
        |> Ui.scroll
        |> Ui.focusable
        |> Ui.key (PanelControlKey.scroll frame.panel.name (PanelScroll.ToolDetails item.name))
        |> Ui.bind TerminalKeys.configureNavigation
        |> Ui.fixedHeight height

    let view (frame: PanelRenderFrame) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = renderDispatch frame
        let conversation = ClientState.conversation state
        let session = conversation.session |> Option.bind state.sessions.TryFind
        let capabilities = conversation.capabilities
        let query = (ClientEditors.pageText panel PanelField.CapabilityQuery "").Trim()

        let entries =
            capabilities
            |> Option.map (fun view ->
                if view.query = query then
                    view.entries
                else
                    view.entries
                    |> List.filter (fun item -> CapabilityEntry.matches query item.name item.description item.source))
            |> Option.defaultValue []

        let key =
            { panel = panel.name
              slot = PanelListSlot.Capabilities }

        let selected =
            panel.listSelections.TryFind key
            |> Option.bind (fun name -> entries |> List.tryFind (fun item -> item.name = name))
            |> Option.orElseWith (fun () -> List.tryHead entries)

        let allowed =
            (match conversation.session with
             | Some _ -> session |> Option.map (fun session -> ClientState.allowedTools session state)
             | None -> ClientState.draftToolSelection conversation)
            |> Option.map Set.ofList

        let canToggle =
            state.connected
            && allowed.IsSome
            && (session
                |> Option.forall (fun session -> session.state <> SessionRunState.Closed))
            && (capabilities
                |> Option.exists (fun view ->
                    view.status = CapabilityStatus.Ready || view.status = CapabilityStatus.Loading))

        let startEmpty =
            state.connected
            && conversation.session.IsNone
            && conversation.setup.tools.IsNone
            && (capabilities
                |> Option.exists (fun view -> view.baseline = DraftToolBaseline.TooLarge))

        let more =
            capabilities
            |> Option.filter (fun view -> view.query = query && view.status = CapabilityStatus.Ready)
            |> Option.bind _.cursor

        let refresh () =
            dispatch ClientAction.SearchCapabilities

        let loadMore cursor () =
            dispatch (ClientAction.RefreshCapabilities(query, Some cursor))

        let configureList (bindings: Bindings) =
            bindListFilter frame PanelField.CapabilityQuery bindings
            bindings.Bind("R", refresh)

            for cursor in Option.toList more do
                bindings.Bind("M", loadMore cursor)

        PanelContent.build {
            if entries.IsEmpty then
                let notice =
                    match capabilities with
                    | Some { notice = Some text } -> text
                    | Some { status = CapabilityStatus.Ready } -> "No tools match this search."
                    | _ when not state.connected -> "Reconnect to browse tools."
                    | _ -> "Loading tools…"

                yield
                    renderInlineHint frame notice
                    |> Ui.focusable
                    |> Ui.key key.terminalKey
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureControl bindings
                        configureList bindings)

                yield renderButton frame PanelButton.RefreshCapabilities "Refresh" refresh
            else
                let detailHeight = if frame.height <= 5 then 2 else 3

                let listFrame =
                    { frame with
                        height = max 1 (frame.height - detailHeight) }

                yield
                    entries
                    |> List.map (fun item ->
                        let checkedTool =
                            allowed
                            |> Option.map (Set.contains item.name)
                            |> Option.defaultValue item.selected

                        item.name,
                        rowLabel frame.width checkedTool item,
                        fun () ->
                            if canToggle then
                                dispatch (ClientAction.ToggleTool item.name))
                    |> renderListNamed listFrame PanelListSlot.Capabilities
                    |> Ui.bind (fun bindings ->
                        configureList bindings

                        bindings.TryFind(KeyPress.Of Key.Enter)
                        |> Option.iter (TerminalKeys.bindPress bindings (KeyPress.Of Key.Space)))

                for item in Option.toList selected do
                    yield
                        { PanelContent.empty with
                            footer = [ details detailHeight frame item ] }

                for view in Option.toList capabilities do
                    for notice in Option.toList view.notice do
                        yield renderInlineHint frame notice

            if startEmpty then
                yield
                    renderInlineHint
                        frame
                        "The inherited selection is too large to edit. Start with an empty selection to choose tools."

                yield
                    renderButton frame PanelButton.StartEmptyDraftTools "Start with no tools" (fun () ->
                        dispatch ClientAction.StartEmptyDraftTools)

            for cursor in Option.toList more do
                yield renderButton frame PanelButton.MoreResults "More tools" (loadMore cursor)

            yield renderMenuHint frame "↑↓ choose · Space/Enter toggle · / filter · r refresh · Esc close"
        }
