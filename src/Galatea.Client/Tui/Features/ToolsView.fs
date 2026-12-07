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
        |> Ui.key (frame.panel.ControlKey(PanelKeys.scroll frame.panel.name ("tool:" + item.name)))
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

                yield (PanelWidgets.attentionNote frame.palette status)

                if not (ClientState.hasPendingMetadata (Some state.selected) state) then
                    yield
                        (button "refresh-metadata" "Refresh Session details" (fun () ->
                            dispatch ClientAction.RefreshSelectedSessionMetadata))
        ]

    let presentation (frame: PanelRenderFrame) width (local: ToolsModel) =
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
            elif
                capabilities
                |> Option.forall (fun view -> view.status = CapabilityStatus.Loading && allowed.IsNone)
            then
                Some "loading tools"
            elif allowed.IsNone then
                Some "waiting for tool selection"
            else
                None

        let status text =
            if
                capabilities
                |> Option.exists (fun view -> view.status = CapabilityStatus.Failed)
            then
                PanelWidgets.attentionNote frame.palette text
            else
                mutedNote frame text

        let more =
            capabilities
            |> Option.filter (fun view -> state.connected && view.query = query && view.status = CapabilityStatus.Ready)
            |> Option.bind _.cursor

        let refresh () = dispatch ToolsMsg.Search

        let loadMore cursor () = dispatch (ToolsMsg.More(query, cursor))

        let bindShortcuts (bindings: Bindings) =
            bindings.Bind("/", fun () -> renderDispatch frame (ClientAction.FocusPanelFilter FormField.CapabilityQuery))

            if state.connected then
                bindings.Bind("R", refresh)

            for cursor in Option.toList more do
                bindings.Bind("M", loadMore cursor)

        let intro =
            [
                if
                    not entries.IsEmpty
                    || (readOnly <> Some "offline" && readOnly <> Some "loading tools")
                then
                    for reason in Option.toList readOnly do
                        yield mutedNote frame ("Read only · " + reason)

                yield! missingMetadata frame

                if not entries.IsEmpty then
                    for notice in capabilities |> Option.bind _.notice |> Option.toList do
                        yield status notice
            ]

        let actions =
            [
                if startEmpty then
                    yield
                        renderButton frame "start-empty-draft-tools" "Start with no tools" (fun () ->
                            dispatch ToolsMsg.StartEmpty)

                for cursor in Option.toList more do
                    yield renderButton frame "more-results" "More tools" (loadMore cursor)
            ]

        let header =
            let counts =
                capabilities |> Option.map (fun view -> entries.Length, view.entries.Length)

            let summary =
                counts
                |> Option.map (fun (_, loaded) ->
                    match allowed with
                    | Some names -> $"{names.Count} enabled · {loaded} loaded"
                    | None -> $"{loaded} loaded")

            renderFilterHeading
                { frame with width = width }
                "Allowed tools"
                summary
                counts
                FormField.CapabilityQuery
                "/ filter"
                (fun () ->
                    renderDispatchMany
                        frame
                        [
                            ClientAction.PanelMessage(panel.scope, PanelMsg.Tools(ListInput.Invoke ToolsMsg.Search))
                            ClientAction.FocusPanelList key
                        ])
                key

        let hint =
            [
                if not entries.IsEmpty then
                    if readOnly.IsNone then
                        "↑↓ choose · Space/Enter toggle"
                    else
                        "↑↓ browse"
                if state.connected then
                    "r refresh"
                if more.IsSome then
                    "m more"
            ]
            |> String.concat " · "

        PanelContent.build {
            yield! intro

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
                    |> Ui.key (panel.listViewKey key)
                    |> Ui.bind TerminalKeys.configureControl
                    |> Ui.bind (bindListFilter frame FormField.CapabilityQuery)
            else
                let reserved =
                    intro @ actions |> List.sumBy (fun row -> UiMeasure.height row frame.width)

                let detailHeight = if frame.height <= 5 then 2 else 3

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
                        frame
                        key
                        local.selected
                        (ListInput.Select >> PanelMsg.Tools >> send frame)
                        (frame.height - detailHeight - reserved)
                        None
                    |> Ui.bind (fun bindings ->
                        bindListFilter frame FormField.CapabilityQuery bindings

                        bindings.TryFind(KeyPress.Of Key.Enter)
                        |> Option.iter (TerminalKeys.bindPress bindings (KeyPress.Of Key.Space)))

                for item in Option.toList selected do
                    yield
                        { PanelContent.empty with
                            footer = [ details detailHeight frame item ]
                        }

            yield! actions
        }
        |> PanelWidgets.present PanelSurface.Sheet (PanelHeader.FilterBar header) hint bindShortcuts
