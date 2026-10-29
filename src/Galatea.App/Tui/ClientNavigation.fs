namespace Galatea.Tui

open Galatea.Terminal

/// Pure focus policy. UiApp resolves the requested key or region against the next frame.
module ClientNavigation =
    let origin (state: ClientSnapshot) =
        let terminal = state.interaction.terminal

        { key =
            if terminal.FocusedKey = "" then
                None
            else
                Some terminal.FocusedKey
          region = FocusRegion.ofKey terminal.FocusedRegion }

    let resolveFocus (origin: ClientFocus) (targets: FocusTarget list) =
        targets
        |> List.tryFind (fun target -> target.Region = origin.region.key && Some target.Key = origin.key)
        |> Option.orElseWith (fun () ->
            let region =
                if targets |> List.exists (fun target -> target.Region = origin.region.key) then
                    origin.region
                else
                    FocusRegion.Composer

            targets
            |> List.tryFind (fun target ->
                target.Region = region.key
                && (region <> FocusRegion.Composer || target.IsEditor)))

    let private rememberBrowserFocus (before: ClientSnapshot) (next: ClientSnapshot) =
        match before.panel with
        | Some panel when
            TerminalLayout.isBrowser panel.name
            && (origin before).region = FocusRegion.Panel
            ->
            let focus = origin before

            if focus.key.IsNone then
                next
            else
                { next with
                    interaction =
                        { next.interaction with
                            browserFocus = next.interaction.browserFocus.Add((before.selected, panel.name), focus) } }
        | _ -> next

    let private rememberBrowserScroll (before: ClientSnapshot) (next: ClientSnapshot) =
        match before.panel with
        | Some panel when TerminalLayout.isBrowser panel.name ->
            let source =
                if
                    before.selected = next.selected
                    && next.panel |> Option.exists (fun current -> current.name = panel.name)
                then
                    next
                else
                    before

            let offset =
                source.interaction.terminal.View.Scrolls.TryFind(
                    { panel = panel.name
                      slot = PanelListSlot.Main }
                        .terminalKey
                )

            match offset with
            | None -> next
            | Some offset ->
                let model =
                    next.panelModels.TryFind before.selected
                    |> Option.defaultValue TerminalPanelModel.empty

                { next with
                    panelModels =
                        next.panelModels.Add(
                            before.selected,
                            { model with
                                browserScrolls = model.browserScrolls.Add(panel.name, offset) }
                        ) }
        | _ -> next

    let private restoreBrowserScroll (state: ClientSnapshot) =
        match state.panel with
        | Some panel when TerminalLayout.isBrowser panel.name ->
            let offset =
                ClientState.panelModel state
                |> fun model -> model.browserScrolls.TryFind panel.name
                |> Option.defaultValue 0

            { state with
                interaction =
                    { state.interaction with
                        terminal =
                            { state.interaction.terminal with
                                View =
                                    state.interaction.terminal.View.WithScroll(
                                        { panel = panel.name
                                          slot = PanelListSlot.Main }
                                            .terminalKey,
                                        offset
                                    ) } } }
        | _ -> state

    let private requestFocus (focus: ClientFocus) (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    terminal =
                        { state.interaction.terminal with
                            FocusedKey = focus.key |> Option.defaultValue ""
                            FocusedRegion = focus.region.key
                            // No position from the previous frame should select a new control.
                            FocusedBounds = { Rect.Empty with X = -1; Y = -1 } } } }

    let private region name state =
        requestFocus { key = None; region = name } state

    let private clearOrigin state =
        { state with
            interaction =
                { state.interaction with
                    panelOrigin = None } }

    let private readingRegion name state =
        { state with
            interaction =
                { state.interaction with
                    lastReadingRegion = state.interaction.lastReadingRegion.Add(state.selected, name) } }

    /// Apply navigation consequences within the same state commit as the triggering event.
    let internal afterPrepared (before: ClientSnapshot) event (next: ClientSnapshot) =
        let openingAttention =
            match event with
            | ClientEvent.Act ClientAction.OpenAttention -> not (ClientState.panelModel before).attentionOnly
            | _ -> false

        let event =
            match event with
            | ClientEvent.Act ClientAction.OpenAttention -> ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions)
            | ClientEvent.Act(ClientAction.OpenCall _) -> ClientEvent.Act(ClientAction.OpenPanel PanelKind.Call)
            | _ -> event

        let returning =
            match event with
            | ClientEvent.Act ClientAction.ClosePanel ->
                next.interaction.panelReturn
                |> Option.filter (fun (owner, _, _) -> owner = next.selected)
                |> Option.map (fun (_, panel, focus) -> Some panel, focus)
            | ClientEvent.Act ClientAction.CloseSettings ->
                NavigationFrame.settingsReturn next.interaction.navigation
                |> Option.filter (fun (owner, _, _, _) -> owner = next.selected)
                |> Option.map (fun (_, panel, focus, _) -> panel, focus)
            | _ -> None

        let next =
            match returning with
            | Some(panel, _) -> { next with activePanel = panel }
            | None -> next

        let next =
            let interaction = next.interaction

            let interaction =
                match event with
                | ClientEvent.Act ClientAction.OpenSettings when before.workView <> ClientWorkView.Settings ->
                    { interaction with
                        navigation =
                            NavigationFrame.Settings(before.selected, before.activePanel, origin before)
                            :: interaction.navigation }
                | ClientEvent.Act(ClientAction.OpenPanel name) when
                    before.panel.IsSome && (before.panel.Value.name <> name || openingAttention)
                    ->
                    { interaction with
                        navigation =
                            NavigationFrame.Panel(before.selected, before.activePanel.Value, origin before)
                            :: interaction.navigation }
                | ClientEvent.Act(ClientAction.VisitSession _) when before.panel.IsSome ->
                    { interaction with
                        navigation =
                            NavigationFrame.Panel(before.selected, before.activePanel.Value, origin before)
                            :: before.interaction.navigation }
                | ClientEvent.Act ClientAction.ClosePanel ->
                    { interaction with
                        navigation =
                            match interaction.navigation with
                            | NavigationFrame.Panel _ :: rest -> rest
                            | frames -> frames }
                | ClientEvent.Act ClientAction.CloseSettings ->
                    { interaction with
                        navigation =
                            NavigationFrame.settingsReturn interaction.navigation
                            |> Option.map (fun (_, _, _, rest) -> rest)
                            |> Option.defaultValue [] }
                | ClientEvent.Act ClientAction.ShowConversation
                | ClientEvent.Act(ClientAction.NewSession _)
                | ClientEvent.Act(ClientAction.SelectSession _) ->
                    { interaction with
                        navigation = []
                        panelOrigin = None }
                | ClientEvent.Act(ClientAction.OpenEvidence _) ->
                    { interaction with
                        searchReturn =
                            before.activePanel
                            |> Option.map (fun panel ->
                                let reader =
                                    before.interaction.readers.TryFind(ReaderKey.Conversation before.selected)
                                    |> Option.defaultWith (fun () -> TranscriptState())

                                before.selected, panel, reader.Bookmark(), (ClientState.conversation before).expanded) }
                | _ -> interaction

            { next with interaction = interaction }

        let oldReader = ClientState.conversation before
        let newReader = ClientState.conversation next
        let oldPanel = before.panel |> Option.map _.name
        let newPanel = next.panel |> Option.map _.name

        let revealWorkspace =
            match event with
            | ClientEvent.Act ClientAction.OpenWorkspace
            | ClientEvent.Act(ClientAction.InspectReference _) -> true
            | _ -> false

        let returningFromAttention =
            match event, before.panel with
            | ClientEvent.Act ClientAction.ClosePanel, Some panel when panel.name = PanelKind.Sessions ->
                (ClientState.panelModel before).attentionPrevious.IsSome
            | _ -> false

        let next =
            let focused = rememberBrowserFocus before next

            if returningFromAttention then
                focused
            else
                rememberBrowserScroll before focused

        let next =
            match event with
            | ClientEvent.Act(ClientAction.OpenPanel _)
            | ClientEvent.Act ClientAction.OpenWorkspace
            | ClientEvent.Act(ClientAction.InspectReference _)
            | ClientEvent.Act ClientAction.OpenSettings
            | ClientEvent.Act ClientAction.ShowConversation
            | ClientEvent.Act ClientAction.CloseReader
            | ClientEvent.Act(ClientAction.SelectSession _)
            | ClientEvent.Act(ClientAction.NewSession _) ->
                { next with
                    interaction =
                        { next.interaction with
                            searchReturn = None } }
            | _ -> next

        let result =
            if
                (match event with
                 | ClientEvent.Act(ClientAction.RevealSearchResult _) -> true
                 | _ -> false)
            then
                next |> clearOrigin |> region FocusRegion.Conversation
            elif returning.IsSome then
                requestFocus (snd returning.Value) next
            elif before.selected <> next.selected || oldReader.shellMode <> newReader.shellMode then
                next
                |> clearOrigin
                |> region (
                    if newPanel.IsSome then
                        FocusRegion.Panel
                    else
                        FocusRegion.Composer
                )
            elif before.workView <> next.workView then
                next
                |> clearOrigin
                |> region (
                    if next.workView = ClientWorkView.Settings then
                        FocusRegion.Settings
                    else
                        FocusRegion.Conversation
                )
            elif
                newReader.readerVisible
                && (revealWorkspace
                    || not oldReader.readerVisible
                    || oldReader.reader <> newReader.reader
                       && newReader.reader |> Option.exists (fun value -> value.request.IsSome))
            then
                next
                |> readingRegion FocusRegion.Reader
                |> clearOrigin
                |> region FocusRegion.Reader
            elif oldReader.readerVisible && not newReader.readerVisible then
                next
                |> readingRegion FocusRegion.Conversation
                |> clearOrigin
                |> region FocusRegion.Conversation
            elif oldPanel <> newPanel then
                match newPanel with
                | Some name ->
                    let next =
                        if oldPanel.IsNone then
                            { next with
                                interaction =
                                    { next.interaction with
                                        panelOrigin = Some(origin before) } }
                        else
                            next

                    if name = PanelKind.Reference then
                        region FocusRegion.Composer next
                    elif TerminalLayout.isBrowser name then
                        next.interaction.browserFocus.TryFind(next.selected, name)
                        |> Option.map (fun focus -> requestFocus focus next)
                        |> Option.defaultWith (fun () -> region FocusRegion.Panel next)
                    else
                        next |> region FocusRegion.Panel
                | None ->
                    let focus =
                        next.interaction.panelOrigin
                        |> Option.defaultValue
                            { key = None
                              region = FocusRegion.Composer }

                    next |> clearOrigin |> requestFocus focus
            else
                next

        let result =
            if
                before.selected <> result.selected
                || oldPanel <> newPanel
                || returningFromAttention
            then
                restoreBrowserScroll result
            else
                result

        ClientRequests.retainPages (ClientPanels.retain result)

    /// Resolve an unavailable key within its region, then return to the composer.
    let fallback (state: ClientSnapshot) region (targets: FocusTarget list) =
        let region = FocusRegion.ofKey region

        let firstIn (name: FocusRegion) =
            targets
            |> List.tryFind (fun target ->
                target.Region = name.key && (name <> FocusRegion.Composer || target.IsEditor))

        let preferredPanelEditor =
            state.panel
            |> Option.exists (fun panel ->
                List.contains
                    panel.name
                    [ PanelKind.Search
                      PanelKind.Reference
                      PanelKind.Files
                      PanelKind.Setup
                      PanelKind.Goal
                      PanelKind.Budget ])

        (if
             region = FocusRegion.Panel
             && (state.panel |> Option.exists (fun panel -> panel.name = PanelKind.Question))
         then
             targets
             |> List.tryFind (fun target -> target.Key = "question:list")
             |> Option.orElseWith (fun () ->
                 targets
                 |> List.tryFind (fun target -> target.Region = FocusRegion.Panel.key && target.IsEditor))
         elif region = FocusRegion.Panel && preferredPanelEditor then
             targets
             |> List.tryFind (fun target -> target.Region = FocusRegion.Panel.key && target.IsEditor)
         else
             None)
        |> Option.orElseWith (fun () -> firstIn region)
        |> Option.orElseWith (fun () -> firstIn FocusRegion.Composer)
