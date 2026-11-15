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
                if before.interaction.omniPalette.IsSome && next.interaction.omniPalette.IsNone then
                    ClientEvent.Act ClientAction.CloseOmniPalette
                elif before.panel.IsSome && before.activePanel <> next.activePanel then
                    ClientEvent.Act ClientAction.ClosePanel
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
            | ClientEvent.Act(ClientAction.InspectReference _ | ClientAction.OpenWorkspace | ClientAction.QueryWorkspace _ | ClientAction.SendRequest _) when
                next.panel.IsSome && before.activePanel <> next.activePanel
                ->
                ClientEvent.Act(ClientAction.OpenPanel next.panel.Value.name)
            | _ -> event

        let returning =
            match event with
            | ClientEvent.Act ClientAction.ClosePanel ->
                next.interaction.panelReturn
                |> Option.filter (fun returning -> returning.owner = next.selected)
                |> Option.map (fun returning -> Some returning.pageId, returning.focus)
            | _ -> None

        let next =
            match returning with
            | Some(panel, _) -> { next with activePanel = panel }
            | None -> next

        let next =
            let interaction = next.interaction

            let effectiveOrigin (snapshot: ClientSnapshot) =
                if snapshot.interaction.omniPalette.IsSome then
                    snapshot.interaction.omniOrigin |> Option.defaultValue (origin snapshot)
                else
                    origin snapshot

            let interaction =
                match event with
                | ClientEvent.Act(ClientAction.OpenPanel _) when
                    before.panel.IsSome && before.activePanel <> next.activePanel
                    ->
                    { interaction with
                        navigation =
                            { owner = before.selected
                              pageId = before.activePanel.Value
                              focus = effectiveOrigin before }
                            :: interaction.navigation }
                | ClientEvent.Act(ClientAction.VisitSession _) when before.panel.IsSome ->
                    { interaction with
                        navigation =
                            { owner = before.selected
                              pageId = before.activePanel.Value
                              focus = effectiveOrigin before }
                            :: before.interaction.navigation }
                | ClientEvent.Act ClientAction.ClosePanel ->
                    { interaction with
                        navigation =
                            match interaction.navigation with
                            | _ :: rest -> rest
                            | [] -> [] }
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

        let next = rememberBrowserFocus before next

        let next =
            match event with
            | ClientEvent.Act(ClientAction.OpenPanel _)
            | ClientEvent.Act ClientAction.OpenWorkspace
            | ClientEvent.Act(ClientAction.InspectReference _)
            | ClientEvent.Act ClientAction.ShowConversation
            | ClientEvent.Act(ClientAction.SelectSession _)
            | ClientEvent.Act(ClientAction.NewSession _) ->
                { next with
                    interaction =
                        { next.interaction with
                            searchReturn = None } }
            | _ -> next

        let effectiveOrigin (snapshot: ClientSnapshot) =
            if snapshot.interaction.omniPalette.IsSome then
                snapshot.interaction.omniOrigin |> Option.defaultValue (origin snapshot)
            else
                origin snapshot

        let saveOrigin (snapshot: ClientSnapshot) =
            if snapshot.interaction.panelOrigin.IsSome then
                snapshot
            else
                { snapshot with
                    interaction =
                        { snapshot.interaction with
                            panelOrigin = Some(effectiveOrigin before) } }

        let result =
            if before.interaction.omniPalette.IsNone && next.interaction.omniPalette.IsSome then
                requestFocus
                    { key = Some "omni:editor"
                      region = FocusRegion.Omni }
                    next
            elif
                before.interaction.omniPalette.IsSome
                && next.interaction.omniPalette.IsNone
                && before.panel = next.panel
                && before.selected = next.selected
            then
                let focus =
                    before.interaction.omniOrigin
                    |> Option.defaultValue
                        { key = None
                          region = FocusRegion.Composer }

                requestFocus
                    focus
                    { next with
                        interaction =
                            { next.interaction with
                                omniOrigin = None } }
            elif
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
                    | Some name when name <> PanelKind.Reference -> FocusRegion.Panel
                    | _ -> FocusRegion.Composer
                )
            elif
                oldPanel = newPanel
                && newPanel = Some PanelKind.Reader
                && before.panel <> next.panel
                && (next.panel |> Option.exists (fun panel -> panel.request.IsSome))
            then
                next |> region FocusRegion.Panel
            elif oldPanel <> newPanel then
                match newPanel with
                | Some name ->
                    let next = if oldPanel.IsNone then saveOrigin next else next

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
                && obj.ReferenceEquals(before.interaction.readers, next.interaction.readers)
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
                      PanelKind.Budget
                      PanelKind.Rename ])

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
