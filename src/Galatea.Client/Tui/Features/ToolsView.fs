namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

module internal ToolsView =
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
        |> Ui.key (frame.panel.keyScope.key (PanelKeys.scroll frame.panel.name ("tool:" + item.name)))
        |> Ui.bind TerminalKeys.configureNavigation
        |> Ui.fixedHeight height

    let private missingMetadata (frame: PanelRenderFrame) =
        let state = frame.state
        let dispatch = renderDispatch frame

        let selectedMetadataMissing =
            (ClientState.conversation state).session.IsSome
            && (ClientState.selectedSession state).IsNone

        let button = renderButton frame

        [
            if selectedMetadataMissing then
                let status =
                    if ClientState.hasPendingMetadata (Some state.selected) state then
                        "Session details are loading."
                    else
                        ClientState.metadataFailure state.selected state
                        |> Option.defaultValue "Session details are unavailable."

                yield
                    (Ui.spans
                        Wrap
                        [
                            [
                                Ui.span (safeDisplay status) (TerminalTheme.foreground frame.palette.Attention)
                            ]
                        ])

                if not (ClientState.hasPendingMetadata (Some state.selected) state) then
                    yield
                        (button "refresh-metadata" "Refresh Session details" (fun () ->
                            dispatch ClientAction.RefreshSelectedSessionMetadata))
        ]

    let view (frame: PanelRenderFrame) (local: ToolsModel) =
        let state = frame.state
        let panel = frame.panel
        let dispatch = send frame << PanelMsg.Tools << ListInput.Invoke
        let conversation = ClientState.conversation state
        let session = conversation.session |> Option.bind state.sessions.detail
        let capabilities = conversation.capabilities
        let query = (ClientEditors.pageText panel FormField.CapabilityQuery "").Trim()

        let entries =
            capabilities
            |> Option.map (fun view ->
                if view.query = query then
                    view.entries
                else
                    view.entries
                    |> List.filter (fun item -> CapabilityEntry.matches query item.name item.description item.source))
            |> Option.defaultValue []

        let key = PanelList.Capabilities

        let selected =
            local.selected
            |> Option.bind (fun name -> entries |> List.tryFind (fun item -> item.name = name))
            |> Option.orElseWith (fun () -> List.tryHead entries)

        let allowed =
            (match conversation.session with
             | Some _ -> session |> Option.map (fun session -> ClientState.allowedTools session state)
             | None -> ClientState.draftToolSelection conversation)
            |> Option.map Set.ofList

        let startEmpty =
            state.connected
            && conversation.session.IsNone
            && conversation.setup.tools.IsNone
            && (capabilities
                |> Option.exists (fun view -> view.baseline = DraftToolBaseline.TooLarge))

        let readOnly =
            if not state.connected then
                Some "offline"
            elif session |> Option.exists (fun session -> session.state = SessionRunState.Closed) then
                Some "session closed"
            elif conversation.session.IsSome && session.IsNone then
                Some "session details unavailable"
            elif
                capabilities
                |> Option.exists (fun view ->
                    view.status = CapabilityStatus.Failed
                    || view.status = CapabilityStatus.Unavailable)
            then
                Some "tools unavailable"
            elif startEmpty then
                Some "inherited selection too large"
            elif allowed.IsNone then
                Some "waiting for tool selection"
            elif capabilities.IsNone then
                Some "loading tools"
            else
                None

        let status text =
            if
                capabilities
                |> Option.exists (fun view -> view.status = CapabilityStatus.Failed)
            then
                Ui.spans
                    Wrap
                    [
                        [
                            Ui.span (safeDisplay text) (TerminalTheme.foreground frame.palette.Attention)
                        ]
                    ]
            else
                mutedNote frame text

        let more =
            capabilities
            |> Option.filter (fun view -> state.connected && view.query = query && view.status = CapabilityStatus.Ready)
            |> Option.bind _.cursor

        let refresh () = dispatch ToolsMsg.Search

        let loadMore cursor () = dispatch (ToolsMsg.More(query, cursor))

        let configureList (bindings: Bindings) =
            bindListFilter frame FormField.CapabilityQuery bindings
            bindings.Bind("R", refresh)

            for cursor in Option.toList more do
                bindings.Bind("M", loadMore cursor)

        PanelContent.build {
            for reason in Option.toList readOnly do
                yield mutedNote frame ("Read only · " + reason)

            yield! missingMetadata frame

            if entries.IsEmpty then
                let notice =
                    match capabilities with
                    | Some { notice = Some text } -> text
                    | Some { status = CapabilityStatus.Ready } -> "No tools match this search."
                    | _ when not state.connected -> "Reconnect to browse tools."
                    | _ -> "Loading tools…"

                yield
                    status notice
                    |> Ui.focusable
                    |> Ui.key (frame.panel.keyScope.key key.terminalKey)
                    |> Ui.bind (fun bindings ->
                        TerminalKeys.configureControl bindings
                        configureList bindings)

                yield renderButton frame "refresh-capabilities" "Refresh" refresh
            else
                for view in Option.toList capabilities do
                    for notice in Option.toList view.notice do
                        yield status notice

                let detailHeight = if frame.height <= 5 then 2 else 3

                let listFrame =
                    { frame with
                        height = max 1 (frame.height - detailHeight)
                    }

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
                            if readOnly.IsNone then
                                dispatch (ToolsMsg.Toggle item.name))
                    |> renderList
                        listFrame
                        key
                        local.selected
                        (ListInput.Select >> PanelMsg.Tools >> send frame)
                        (listFrame.height - 2)
                        (Some "No matching items.")
                    |> Ui.bind (fun bindings ->
                        configureList bindings

                        bindings.TryFind(KeyPress.Of Key.Enter)
                        |> Option.iter (TerminalKeys.bindPress bindings (KeyPress.Of Key.Space)))

                for item in Option.toList selected do
                    yield
                        { PanelContent.empty with
                            footer = [ details detailHeight frame item ]
                        }

            if startEmpty then
                yield
                    renderInlineHint
                        frame
                        "The inherited selection is too large to edit. Start with an empty selection to choose tools."

                yield
                    renderButton frame "start-empty-draft-tools" "Start with no tools" (fun () ->
                        dispatch ToolsMsg.StartEmpty)

            for cursor in Option.toList more do
                yield renderButton frame "more-results" "More tools" (loadMore cursor)

            yield
                renderMenuHint
                    frame
                    ((readOnly
                      |> Option.map (fun reason -> "Read only · " + reason)
                      |> Option.defaultValue "↑↓ choose · Space/Enter toggle")
                     + " · / filter · r refresh · Esc close")
        }

    let presentation (frame: PanelRenderFrame) width local =
        let header =
            renderFilterHeading
                { frame with width = width }
                "Allowed tools"
                None
                None
                FormField.CapabilityQuery
                "/ filter"
                (fun () ->
                    renderDispatchMany
                        frame
                        [
                            ClientAction.PanelMessage(
                                frame.panel.scope,
                                PanelMsg.Tools(ListInput.Invoke ToolsMsg.Search)
                            )
                            ClientAction.FocusPanelList PanelList.Capabilities
                        ])
                PanelList.Capabilities

        view frame local
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.FilterBar header) "↑↓ select · Enter open" ignore
