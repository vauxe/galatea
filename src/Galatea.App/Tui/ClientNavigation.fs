namespace Galatea.Tui

open Galatea.Terminal

/// Pure focus policy. UiApp resolves the requested key or region against the next frame.
module ClientNavigation =
    let origin (state: ClientSnapshot) = state.focusOrigin

    let private regionStart region (targets: FocusTarget list) =
        targets |> List.tryFind (FocusTarget.isRegionStart region)

    let resolveFocus (origin: ClientFocus) (targets: FocusTarget list) =
        targets
        |> List.tryFind (fun target -> FocusTarget.inRegion origin.region target && Some target.Key = origin.key)
        |> Option.orElseWith (fun () ->
            let region =
                if targets |> List.exists (FocusTarget.inRegion origin.region) then
                    origin.region
                else
                    FocusRegion.Composer

            regionStart region targets)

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

    let private settingsInlineEntryKey (state: ClientSnapshot) =
        let ps = ClientState.panelState state

        if ps.settings.editingSessionBudget then
            Some(PanelControlKey.entry PanelKind.Settings "budget")
        else
            ps.settings.ActiveField
            |> Option.map (fun f -> PanelControlKey.entry PanelKind.Settings f.key)

    let private activeTabButtonKey (name: PanelKind) =
        match name with
        | PanelKind.Status -> Some(PanelControlKey.button PanelKind.Status "Status")
        | PanelKind.Settings
        | PanelKind.Model
        | PanelKind.Setup -> Some(PanelControlKey.button name "Config")
        | PanelKind.Tools -> Some(PanelControlKey.button PanelKind.Tools "Tools")
        | PanelKind.Goal
        | PanelKind.Budget -> Some(PanelControlKey.button name "Goal")
        | PanelKind.Files -> Some(PanelControlKey.button PanelKind.Files "Files")
        | PanelKind.Changes -> Some(PanelControlKey.button PanelKind.Changes "Changes")
        | _ -> None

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
                else
                    match next.panel with
                    | Some nextPanel when before.activePanel <> next.activePanel ->
                        ClientEvent.Act(ClientAction.OpenPanel nextPanel.name)
                    | _ -> event
            | ClientEvent.Act(ClientAction.InspectReference _ | ClientAction.OpenWorkspace | ClientAction.QueryWorkspace _ | ClientAction.SendRequest _) ->
                match next.panel with
                | Some nextPanel when before.activePanel <> next.activePanel ->
                    ClientEvent.Act(ClientAction.OpenPanel nextPanel.name)
                | _ -> event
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

        let effectiveOrigin (snapshot: ClientSnapshot) =
            if snapshot.interaction.omniPalette.IsSome then
                snapshot.interaction.omniOrigin |> Option.defaultValue (origin snapshot)
            else
                origin snapshot

        let next =
            let interaction = next.interaction

            let interaction =
                match event, before.panel, before.activePanel with
                | ClientEvent.Act(ClientAction.OpenPanel _), Some _, Some beforePageId when
                    before.activePanel <> next.activePanel
                    ->
                    { interaction with
                        navigation =
                            { owner = before.selected
                              pageId = beforePageId
                              focus = effectiveOrigin before }
                            :: interaction.navigation }
                | ClientEvent.Act(ClientAction.VisitSession _), Some _, Some beforePageId ->
                    { interaction with
                        navigation =
                            { owner = before.selected
                              pageId = beforePageId
                              focus = effectiveOrigin before }
                            :: before.interaction.navigation }
                | ClientEvent.Act ClientAction.ClosePanel, _, _ ->
                    { interaction with
                        navigation =
                            match interaction.navigation with
                            | _ :: rest -> rest
                            | [] -> [] }
                | ClientEvent.Act ClientAction.ShowConversation, _, _
                | ClientEvent.Act(ClientAction.NewSession _), _, _
                | ClientEvent.Act(ClientAction.SelectSession _), _, _ ->
                    { interaction with
                        navigation = []
                        panelOrigin = None }
                | ClientEvent.Act(ClientAction.FromPage(_, actions)), _, _ when
                    List.contains ClientAction.ShowConversation actions
                    ->
                    { interaction with
                        navigation = []
                        panelOrigin = None }
                | ClientEvent.Act(ClientAction.OpenEvidence _), _, _ ->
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
            | ClientEvent.Act(ClientAction.SwitchPanel _)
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
                    { key = Some OmniControl.Editor.key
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
            else
                match returning with
                | Some(_, returnFocus) -> requestFocus returnFocus next
                | None ->
                    if before.selected <> next.selected then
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

                            let switchedFromTab =
                                (match rawAction with
                                 | Some(ClientAction.SwitchPanel _) -> true
                                 | _ -> false)
                                && (oldPanel |> Option.bind activeTabButtonKey) = (origin before).key

                            match (if switchedFromTab then activeTabButtonKey name else None) with
                            | Some tabKey ->
                                requestFocus
                                    { key = Some tabKey
                                      region = FocusRegion.Panel }
                                    next
                            | None when name = PanelKind.Rewind ->
                                requestFocus
                                    { key = Some(PanelControlKey.list PanelKind.Rewind PanelListSlot.Main)
                                      region = FocusRegion.Panel }
                                    next
                            | None when name = PanelKind.Reference -> region FocusRegion.Composer next
                            | None when TerminalLayout.isBrowser name ->
                                next.interaction.browserFocus.TryFind(next.selected, name)
                                |> Option.map (fun focus -> requestFocus focus next)
                                |> Option.defaultWith (fun () -> region FocusRegion.Panel next)
                            | None -> next |> region FocusRegion.Panel
                        | None ->
                            let focus =
                                next.interaction.panelOrigin
                                |> Option.defaultValue
                                    { key = None
                                      region = FocusRegion.Composer }

                            next |> clearOrigin |> requestFocus focus
                    elif
                        newPanel = Some PanelKind.Settings
                        && (before.panel |> Option.map _.name <> Some PanelKind.Settings
                            || (settingsInlineEntryKey before).IsNone)
                        && (settingsInlineEntryKey next).IsSome
                    then
                        requestFocus
                            { key = settingsInlineEntryKey next
                              region = FocusRegion.Panel }
                            next
                    elif
                        newPanel = Some PanelKind.Settings
                        && (settingsInlineEntryKey before).IsSome
                        && (settingsInlineEntryKey next).IsNone
                    then
                        requestFocus
                            { key = Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields)
                              region = FocusRegion.Panel }
                            next
                    elif
                        newPanel = Some PanelKind.Goal
                        && not (ClientState.panelState before).goalEdit.isEditing
                        && (ClientState.panelState next).goalEdit.isEditing
                    then
                        requestFocus
                            { key = Some(PanelControlKey.entry PanelKind.Goal "Objective")
                              region = FocusRegion.Panel }
                            next
                    else
                        next

        let result =
            match rawAction with
            | Some(ClientAction.FocusRegion target) -> region target result
            | Some ClientAction.JumpToLatest -> result |> clearOrigin |> region FocusRegion.Conversation
            | Some(ClientAction.AppendToComposer _) -> region FocusRegion.Composer result
            | Some ClientAction.Escape when
                before.panel.IsNone
                && next.panel.IsNone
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

        (if region = FocusRegion.Panel then
             match state.panel |> Option.map _.name with
             | Some PanelKind.Question ->
                 let listKey = PanelControlKey.list PanelKind.Question PanelListSlot.Main

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () ->
                     targets
                     |> List.tryFind (fun target -> FocusTarget.inRegion FocusRegion.Panel target && target.IsEditor))
             | Some PanelKind.Settings ->
                 let listKey = PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields
                 targets |> List.tryFind (fun target -> target.Key = listKey)
             | Some PanelKind.Model ->
                 let listKey = PanelControlKey.list PanelKind.Model PanelListSlot.ModelChoices

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () ->
                     targets
                     |> List.tryFind (fun target -> FocusTarget.inRegion FocusRegion.Panel target && target.IsEditor))
             | Some PanelKind.Sessions ->
                 let hasSessions =
                     state.panel
                     |> Option.bind _.sessionPage
                     |> Option.exists (fun page -> not page.entries.IsEmpty)

                 let listKey = PanelControlKey.list PanelKind.Sessions PanelListSlot.Main
                 let searchKey = PanelControlKey.entry PanelKind.Sessions "Search"
                 let primaryKey = if hasSessions then listKey else searchKey

                 targets
                 |> List.tryFind (fun target -> target.Key = primaryKey)
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = listKey))
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = searchKey))
             | Some PanelKind.Rewind ->
                 let listKey = PanelControlKey.list PanelKind.Rewind PanelListSlot.Main
                 targets |> List.tryFind (fun target -> target.Key = listKey)
             | Some PanelKind.Item ->
                 let listKey = PanelControlKey.list PanelKind.Item PanelListSlot.Main

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () ->
                     targets
                     |> List.tryFind (fun target ->
                         FocusTarget.inRegion FocusRegion.Panel target
                         && not (PanelControlKey.isBackButton PanelKind.Item target.Key)))
             | Some PanelKind.References ->
                 let listKey = PanelControlKey.list PanelKind.References PanelListSlot.Main
                 targets |> List.tryFind (fun target -> target.Key = listKey)
             | Some PanelKind.Close ->
                 let closeButtonKey = PanelControlKey.button PanelKind.Close "Close Session"
                 targets |> List.tryFind (fun target -> target.Key = closeButtonKey)
             | Some PanelKind.Help ->
                 let displayKey = PanelControlKey.display PanelKind.Help (Some ReaderSlot.Help)
                 targets |> List.tryFind (fun target -> target.Key = displayKey)
             | Some(PanelKind.Notice as panelKind)
             | Some(PanelKind.Call as panelKind)
             | Some(PanelKind.Diagnostics as panelKind) ->
                 targets
                 |> List.tryFind (fun target ->
                     FocusTarget.inRegion FocusRegion.Panel target
                     && not (PanelControlKey.isBackButton panelKind target.Key))
             | Some PanelKind.Tools ->
                 let listKey = PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities
                 let entryKey = PanelControlKey.entry PanelKind.Tools "tools"
                 let tabKey = PanelControlKey.button PanelKind.Tools "Tools"

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = entryKey))
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = tabKey))
             | _ ->
                 let editorOpt =
                     if preferredPanelEditor then
                         targets
                         |> List.tryFind (fun target ->
                             FocusTarget.inRegion FocusRegion.Panel target && target.IsEditor)
                     else
                         None

                 editorOpt
                 |> Option.orElseWith (fun () ->
                     match state.panel |> Option.map _.name with
                     | Some panelName when not (TerminalLayout.isFileBrowser panelName) ->
                         activeTabButtonKey panelName
                         |> Option.bind (fun tabKey -> targets |> List.tryFind (fun target -> target.Key = tabKey))
                     | _ -> None)
         else
             None)
        |> Option.orElseWith (fun () -> regionStart region targets)
        |> Option.orElseWith (fun () -> regionStart FocusRegion.Composer targets)
