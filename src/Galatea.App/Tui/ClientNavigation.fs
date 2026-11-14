namespace Galatea.Tui

open Galatea.Terminal

/// Pure focus policy. UiApp resolves the requested key or region against the next frame.
module ClientNavigation =
    let origin (state: ClientSnapshot) = state.focusOrigin

    let resolveFocus (origin: ClientFocus) (targets: FocusTarget list) =
        targets
        |> List.tryFind (fun target -> FocusTarget.inRegion origin.region target && Some target.Key = origin.key)
        |> Option.orElseWith (fun () ->
            let region =
                if targets |> List.exists (FocusTarget.inRegion origin.region) then
                    origin.region
                else
                    FocusRegion.Composer

            targets |> List.tryFind (FocusTarget.isRegionStart region))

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
        let rawAction =
            match event with
            | ClientEvent.Act action -> Some action
            | _ -> None

        let event =
            match event with
            | ClientEvent.Act ClientAction.OpenAttention -> ClientEvent.Act(ClientAction.OpenPanel PanelKind.Sessions)
            | ClientEvent.Act(ClientAction.OpenCall _) -> ClientEvent.Act(ClientAction.OpenPanel PanelKind.Call)
            | ClientEvent.Act(ClientAction.InspectConversationItem _) ->
                ClientEvent.Act(ClientAction.OpenPanel PanelKind.Item)
            | ClientEvent.Act ClientAction.JumpToLatest -> ClientEvent.Act ClientAction.ShowConversation
            | ClientEvent.Act(ClientAction.Escape | ClientAction.HandleInterrupt | ClientAction.DismissOrInterrupt | ClientAction.ExitEmptyComposer | ClientAction.AppendToComposer _) ->
                if before.panel.IsSome && before.activePanel <> next.activePanel then
                    ClientEvent.Act ClientAction.ClosePanel
                elif
                    before.workView = ClientWorkView.Settings
                    && next.workView <> ClientWorkView.Settings
                then
                    ClientEvent.Act ClientAction.CloseSettings
                elif
                    (ClientState.conversation before).readerVisible
                    && not (ClientState.conversation next).readerVisible
                then
                    ClientEvent.Act ClientAction.CloseReader
                elif
                    before.interaction.searchReturn.IsSome
                    && before.panel.IsNone
                    && next.panel.IsSome
                    && next.activePanel = (before.interaction.searchReturn |> Option.map _.pageId)
                then
                    ClientEvent.Act ClientAction.ReturnToSearch
                elif next.panel.IsSome && before.activePanel <> next.activePanel then
                    ClientEvent.Act(ClientAction.OpenPanel next.panel.Value.name)
                else
                    event
            | _ -> event

        let returning =
            match event with
            | ClientEvent.Act ClientAction.ClosePanel ->
                next.interaction.panelReturn
                |> Option.filter (fun returning -> returning.owner = next.selected)
                |> Option.map (fun returning -> Some returning.pageId, returning.focus)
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
                | ClientEvent.Act(ClientAction.OpenPanel _) when
                    before.panel.IsSome && before.activePanel <> next.activePanel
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

                                { target = before.selected
                                  pageId = panel
                                  bookmark = reader.Bookmark()
                                  expanded = (ClientState.conversation before).expanded }) }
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

        let next = rememberBrowserFocus before next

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
            elif before.selected <> next.selected then
                next
                |> clearOrigin
                |> region (
                    if newPanel.IsSome then
                        FocusRegion.Panel
                    else
                        FocusRegion.Composer
                )
            elif oldReader.shellMode <> newReader.shellMode then
                next
                |> clearOrigin
                |> region (
                    match newPanel with
                    | Some name when not (TerminalLayout.isInline name || name = PanelKind.Reference) ->
                        FocusRegion.Panel
                    | _ -> FocusRegion.Composer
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

                    if name = PanelKind.Rewind then
                        requestFocus
                            { key = Some "rewind:list"
                              region = FocusRegion.Panel }
                            next
                    elif name = PanelKind.Reference then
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
            match rawAction with
            | Some(ClientAction.FocusRegion target) -> region target result
            | Some ClientAction.JumpToLatest -> result |> clearOrigin |> region FocusRegion.Conversation
            | Some(ClientAction.AppendToComposer _) -> region FocusRegion.Composer result
            | Some ClientAction.Escape when
                before.panel = next.panel
                && before.workView = next.workView
                && oldReader.readerVisible = newReader.readerVisible
                && obj.ReferenceEquals(before.interaction.readers, next.interaction.readers)
                && obj.ReferenceEquals(before.interaction.completions, next.interaction.completions)
                && not (ClientDispatch.composerFocused result)
                ->
                region FocusRegion.Composer result
            | _ -> result

        result
        |> ClientPanels.retain
        |> ClientEditors.retainPages
        |> ClientRequests.retainPages

    /// Resolve an unavailable key within its region, then return to the composer.
    let fallback (state: ClientSnapshot) region (targets: FocusTarget list) =
        let region = FocusRegion.ofKey region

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
                 |> List.tryFind (fun target -> FocusTarget.inRegion FocusRegion.Panel target && target.IsEditor))
         elif region = FocusRegion.Panel && preferredPanelEditor then
             targets
             |> List.tryFind (fun target -> FocusTarget.inRegion FocusRegion.Panel target && target.IsEditor)
         else
             None)
        |> Option.orElseWith (fun () -> targets |> List.tryFind (FocusTarget.isRegionStart region))
        |> Option.orElseWith (fun () -> targets |> List.tryFind (FocusTarget.isRegionStart FocusRegion.Composer))
