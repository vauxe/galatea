namespace Galatea.Tui

open Galatea.Protocol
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

    let private setFocus preserveScroll (focus: ClientFocus) (state: ClientSnapshot) =
        let terminal = state.interaction.terminal
        let key = focus.key |> Option.defaultValue ""
        let region = focus.region.key

        { state with
            interaction =
                { state.interaction with
                    terminal =
                        { terminal with
                            FocusedKey = key
                            FocusedRegion = region
                            View =
                                if preserveScroll || (key = terminal.FocusedKey && region = terminal.FocusedRegion) then
                                    terminal.View
                                else
                                    terminal.View.ClearManualScrolls()
                            // No position from the previous frame should select a new control.
                            FocusedBounds = { Rect.Empty with X = -1; Y = -1 } } } }

    let private requestFocus = setFocus false

    let private region name state =
        requestFocus { key = None; region = name } state

    let private clearOrigin state =
        { state with
            interaction =
                { state.interaction with
                    focusReturns = FocusReturns.setSurface None state.interaction.focusReturns } }

    let private settingsInlineEntryKey (state: ClientSnapshot) =
        state.panel
        |> Option.bind (fun panel -> panel.settingField |> Option.map (PanelControlKey.entry panel.name))

    let private panelFocus key =
        requestFocus
            { key = Some key
              region = FocusRegion.Panel }

    let private toolsListKey =
        PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities

    let private toolsSearchKey =
        PanelControlKey.entry PanelKind.Tools PanelField.CapabilityQuery

    let private initialPanelKey (state: ClientSnapshot) =
        function
        | PanelKind.QuickSetup ->
            Some(
                PanelControlKey.button
                    PanelKind.QuickSetup
                    (PanelButton.CycleChoice(DetailFieldId.Provider ProviderField.Kind))
            )
        | PanelKind.Settings -> Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields)
        | PanelKind.SettingsDetail ->
            state.panel
            |> Option.bind (fun panel ->
                let entry key =
                    PanelControlKey.entry panel.name (PanelField.Detail key)

                match panel.state with
                | PanelState.SettingsDetail(SettingsDetail.Instructions, _) -> Some(entry DetailFieldId.Instructions)
                | PanelState.SettingsDetail(SettingsDetail.Rules _, _) -> Some(entry DetailFieldId.Rules)
                | PanelState.SettingsDetail(SettingsDetail.Shell, _) -> Some(entry DetailFieldId.ShellPassEnv)
                | PanelState.SettingsDetail(SettingsDetail.SessionTools, _) ->
                    Some(
                        PanelControlKey.button
                            panel.name
                            (PanelButton.CycleChoice(DetailFieldId.SessionTools ToolSelectionField.Mode))
                    )
                | PanelState.SettingsDetail((SettingsDetail.Collection _ | SettingsDetail.SessionProfile _), _) ->
                    Some(PanelControlKey.list panel.name PanelListSlot.Main)
                | PanelState.SettingsDetail(detail, _) ->
                    ConfigForms.fieldsFor detail
                    |> List.tryHead
                    |> Option.map (fun field -> entry field.id)
                | _ -> None)
        | PanelKind.Channels ->
            match state.panel |> Option.map _.state with
            | Some(PanelState.Channels browser) when not browser.ids.IsEmpty ->
                Some(PanelControlKey.list PanelKind.Channels PanelListSlot.Main)
            | _ -> Some(PanelControlKey.button PanelKind.Channels (PanelButton.NewChannel ChannelKind.Group))
        | PanelKind.ChannelDetail ->
            let entry field =
                PanelControlKey.entry PanelKind.ChannelDetail (PanelField.Detail field)

            match state.panel |> Option.map _.state with
            | Some(PanelState.ChannelDetail(ChannelDetail.Create _ | ChannelDetail.Manage _)) ->
                Some(entry (DetailFieldId.Channel ChannelField.Title))
            | Some(PanelState.ChannelDetail(ChannelDetail.Add _)) ->
                Some(
                    PanelControlKey.button PanelKind.ChannelDetail (PanelButton.MemberSource ChannelMemberSource.Human)
                )
            | Some(PanelState.ChannelDetail(ChannelDetail.ConfirmDelete _)) ->
                Some(PanelControlKey.button PanelKind.ChannelDetail PanelButton.CancelDelete)
            | _ -> None
        | PanelKind.Profiles -> Some(PanelControlKey.list PanelKind.Profiles PanelListSlot.Main)
        | PanelKind.ProfileDetail ->
            match state.panel |> Option.map _.state with
            | Some(PanelState.ProfileDetail ProfileDetail.New) ->
                Some(
                    PanelControlKey.entry
                        PanelKind.ProfileDetail
                        (PanelField.Detail(DetailFieldId.Profile ProfileField.Name))
                )
            | Some(PanelState.ProfileDetail(ProfileDetail.Edit _)) ->
                Some(
                    PanelControlKey.entry
                        PanelKind.ProfileDetail
                        (PanelField.Detail(DetailFieldId.Profile ProfileField.DisplayName))
                )
            | _ -> None
        | PanelKind.Status ->
            if state.hostStatus |> Option.exists (fun status -> not status.sessions.IsEmpty) then
                Some(PanelControlKey.list PanelKind.Status PanelListSlot.Main)
            else
                Some(PanelControlKey.scroll PanelKind.Status PanelScroll.Content)
        | PanelKind.Context -> Some(PanelControlKey.scroll PanelKind.Context PanelScroll.Content)
        | PanelKind.ModelPicker -> Some(PanelControlKey.list PanelKind.ModelPicker PanelListSlot.Main)
        | PanelKind.Rename -> Some(PanelControlKey.entry PanelKind.Rename PanelField.SessionTitle)
        | PanelKind.Close -> Some(PanelControlKey.button PanelKind.Close PanelButton.CloseSession)
        | PanelKind.Leave -> Some(PanelControlKey.button PanelKind.Leave PanelButton.KeepWork)
        | PanelKind.Question ->
            match
                state.panel
                |> Option.bind (fun panel ->
                    match panel.state with
                    | PanelState.Question question -> question
                    | _ -> None)
            with
            | Some question when not question.options.IsEmpty ->
                Some(PanelControlKey.list PanelKind.Question PanelListSlot.Main)
            | Some question -> Some(PanelControlKey.entry PanelKind.Question (PanelField.QuestionAnswer question.id))
            | None -> Some(PanelControlKey.scroll PanelKind.Question PanelScroll.Content)
        | PanelKind.Rewind -> Some(PanelControlKey.list PanelKind.Rewind PanelListSlot.Main)
        | PanelKind.PromptHistory -> Some(PanelControlKey.entry PanelKind.PromptHistory PanelField.PromptHistoryQuery)
        | PanelKind.Sessions -> Some(PanelControlKey.entry PanelKind.Sessions PanelField.SessionQuery)
        | PanelKind.Tools ->
            let entries =
                (ClientState.conversation state).capabilities
                |> Option.exists (fun view -> not view.entries.IsEmpty)

            Some(if entries then toolsListKey else toolsSearchKey)
        | _ -> None

    let private focusOpenedPanel name state =
        match initialPanelKey state name with
        | Some key -> panelFocus key state
        | None when name = PanelKind.Reference -> region FocusRegion.Composer state
        | None -> region FocusRegion.Panel state

    /// Apply navigation consequences within the same state commit as the triggering event.
    let internal afterPrepared (before: ClientSnapshot) event (next: ClientSnapshot) =
        let rawAction =
            match event with
            | ClientEvent.Act action -> Some action
            | _ -> None

        let returning =
            match before.coveredPanels, next.panel with
            | (covered, focus) :: rest, Some panel when
                obj.ReferenceEquals(covered.scope, panel.scope)
                && List.length rest = List.length next.coveredPanels
                ->
                Some focus
            | _ -> None

        let effectiveOrigin =
            FocusReturns.omni before.interaction.focusReturns
            |> Option.defaultValue (origin before)

        let oldReader = ClientState.conversation before
        let newReader = ClientState.conversation next
        let oldPanel = before.panel |> Option.map _.name
        let newPanel = next.panel |> Option.map _.name

        let panelChanged =
            (before.panel |> Option.map _.scope) <> (next.panel |> Option.map _.scope)

        let saveOrigin (snapshot: ClientSnapshot) =
            if (FocusReturns.surface snapshot.interaction.focusReturns).IsSome then
                snapshot
            else
                { snapshot with
                    interaction =
                        { snapshot.interaction with
                            focusReturns =
                                FocusReturns.setSurface (Some effectiveOrigin) snapshot.interaction.focusReturns } }

        let result =
            if before.interaction.omniPalette.IsNone && next.interaction.omniPalette.IsSome then
                requestFocus
                    { key = Some OmniControl.Editor.key
                      region = FocusRegion.Omni }
                    next
            elif
                before.interaction.omniPalette.IsSome
                && next.interaction.omniPalette.IsNone
                && not panelChanged
                && before.active = next.active
            then
                let focus =
                    FocusReturns.omni before.interaction.focusReturns
                    |> Option.defaultValue
                        { key = None
                          region = FocusRegion.Composer }

                requestFocus
                    focus
                    { next with
                        interaction =
                            { next.interaction with
                                focusReturns = FocusReturns.setOmni None next.interaction.focusReturns } }
            elif
                (match event with
                 | ClientEvent.Act(ClientAction.RevealSearchResult _) -> true
                 | _ -> false)
            then
                next |> clearOrigin |> region FocusRegion.Conversation
            else
                match returning, before.panel, newPanel with
                | Some _, _, Some PanelKind.Settings ->
                    setFocus
                        true
                        { key = Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields)
                          region = FocusRegion.Panel }
                        next
                | Some focus, _, _ -> setFocus true focus next
                | None, _, _ ->
                    if before.active <> next.active then
                        let next = clearOrigin next

                        match newPanel with
                        | Some name -> focusOpenedPanel name next
                        | None -> region FocusRegion.Composer next
                    elif oldReader.shellMode <> newReader.shellMode then
                        next
                        |> clearOrigin
                        |> region (
                            match newPanel with
                            | Some name when name <> PanelKind.Reference -> FocusRegion.Panel
                            | _ -> FocusRegion.Composer
                        )
                    elif panelChanged then
                        match newPanel with
                        | Some name ->
                            let next = if oldPanel.IsNone then saveOrigin next else next

                            focusOpenedPanel name next
                        | None ->
                            let focus =
                                FocusReturns.surface next.interaction.focusReturns
                                |> Option.defaultValue
                                    { key = None
                                      region = FocusRegion.Composer }

                            next |> clearOrigin |> requestFocus focus
                    elif
                        settingsInlineEntryKey before <> settingsInlineEntryKey next
                        && (settingsInlineEntryKey next).IsSome
                    then
                        requestFocus
                            { key = settingsInlineEntryKey next
                              region = FocusRegion.Panel }
                            next
                    elif
                        newPanel.IsSome
                        && (settingsInlineEntryKey before).IsSome
                        && (settingsInlineEntryKey next).IsNone
                    then
                        let name = newPanel.Value

                        let slot =
                            if name = PanelKind.ModelPicker then
                                PanelListSlot.Main
                            else
                                PanelListSlot.SettingsFields

                        panelFocus (PanelControlKey.list name slot) next
                    else
                        next

        let pathInputKey = PanelControlKey.entry PanelKind.PathPicker PanelField.PathFilter

        let pathInput panel =
            ClientEditors.pageText panel PanelField.PathFilter ""

        let result =
            match event, before.panel, next.panel with
            | ClientEvent.Received(Galatea.Protocol.Notification.HostStatus(id, status)), Some previous, Some panel when
                previous.scope = panel.scope
                && panel.name = PanelKind.Status
                && previous.request = Some id
                && not status.sessions.IsEmpty
                && (origin before).key = Some(PanelControlKey.scroll PanelKind.Status PanelScroll.Content)
                ->
                focusOpenedPanel PanelKind.Status result
            | ClientEvent.Received(Galatea.Protocol.Notification.Channel(id, Galatea.Protocol.ChannelReply.Listed _)),
              Some { state = PanelState.Channels previous
                     scope = previousScope
                     request = Some request },
              Some { state = PanelState.Channels browser
                     scope = currentScope
                     request = None } when
                previousScope = currentScope
                && request = id
                && previous.ids.IsEmpty
                && not browser.ids.IsEmpty
                && ((origin before).key = Some(
                        PanelControlKey.button PanelKind.Channels (PanelButton.NewChannel ChannelKind.Group)
                    )
                    || (origin before).key = Some(PanelControlKey.scroll PanelKind.Channels PanelScroll.Content))
                ->
                focusOpenedPanel PanelKind.Channels result
            | ClientEvent.Received(Galatea.Protocol.Notification.ChannelDeleted _),
              Some { state = PanelState.Channels previous },
              Some { state = PanelState.Channels current } when not previous.ids.IsEmpty && current.ids.IsEmpty ->
                focusOpenedPanel PanelKind.Channels result
            | ClientEvent.Received(Galatea.Protocol.Notification.Channel _),
              _,
              Some { state = PanelState.ChannelDetail _ }
            | ClientEvent.Received(Galatea.Protocol.Notification.ChannelUpdated _),
              _,
              Some { state = PanelState.ChannelDetail _ }
            | ClientEvent.Received(Galatea.Protocol.Notification.ChannelDeleted _),
              _,
              Some { state = PanelState.ChannelDetail _ } -> setFocus true (origin result) result
            | _, Some { state = PanelState.Question prior }, Some { state = PanelState.Question current } when
                prior <> current && next.activeChannel.IsSome
                ->
                panelFocus
                    (match current with
                     | Some q when not q.options.IsEmpty -> PanelControlKey.list PanelKind.Question PanelListSlot.Main
                     | Some q -> PanelControlKey.entry PanelKind.Question (PanelField.QuestionAnswer q.id)
                     | None -> PanelControlKey.scroll PanelKind.Question PanelScroll.Content)
                    result
            | ClientEvent.PathPickerRead _,
              Some({ state = PanelState.PathPicker previous } as from),
              Some({ state = PanelState.PathPicker ready } as destination) when
                previous.reading.IsSome
                && ready.reading.IsNone
                && destination.notice.IsNone
                && (origin before).key = Some pathInputKey
                && pathInput destination = ""
                && not (PathPicker.tree "" ready).IsEmpty
                && (((PathPicker.tree "" previous).IsEmpty && pathInput from = "")
                    || PathPicker.isPath ((pathInput from).Trim()))
                ->
                requestFocus
                    { key = Some PathPicker.listKey.terminalKey
                      region = FocusRegion.Panel }
                    result
            | ClientEvent.Received(Galatea.Protocol.Notification.Capabilities(id, _)), Some previous, Some panel when
                panel.name = PanelKind.Tools
                && previous.request = Some id
                && (origin before).key = Some toolsSearchKey
                ->
                let query = (ClientEditors.pageText panel PanelField.CapabilityQuery "").Trim()

                match (ClientState.conversation next).capabilities with
                | Some view when view.query = query && not view.entries.IsEmpty -> panelFocus toolsListKey result
                | _ -> result
            | ClientEvent.Received(Galatea.Protocol.Notification.Settings(id, _)), Some previous, Some panel when
                previous.scope = panel.scope
                && previous.request = Some id
                && panel.request.IsNone
                && (origin result).region = FocusRegion.Panel
                ->
                match before.pending.TryFind id with
                | Some { current = true
                         context = RequestContext.DetailSettingsSave(SettingsSaveDestination.Collection(Some _)) } ->
                    setFocus true (origin result) result
                | _ -> result
            | ClientEvent.Received(Galatea.Protocol.Notification.Profile(id, _)),
              Some({ state = PanelState.Profiles _ } as previous),
              Some({ state = PanelState.Profiles names } as panel) when
                previous.scope = panel.scope
                && previous.request = Some id
                && panel.request.IsNone
                && ((origin before).key = Some(PanelControlKey.button PanelKind.Profiles PanelButton.NewProfile)
                    || (origin before).key = Some(PanelControlKey.scroll PanelKind.Profiles PanelScroll.Content))
                ->
                let target =
                    if names.IsEmpty then
                        PanelControlKey.button PanelKind.Profiles PanelButton.NewProfile
                    else
                        PanelControlKey.list PanelKind.Profiles PanelListSlot.Main

                panelFocus target result
            | _ -> result

        let wasHidden = before.interaction.avatar |> Option.exists _.uiHidden
        let isHidden = next.interaction.avatar |> Option.exists _.uiHidden

        let rememberOverlayFocus focus (snapshot: ClientSnapshot) =
            { snapshot with
                interaction =
                    { snapshot.interaction with
                        focusReturns = FocusReturns.setAvatarOverlay focus snapshot.interaction.focusReturns } }

        let result =
            match rawAction with
            | _ when isHidden && not wasHidden ->
                let focus =
                    if next.interaction.omniPalette.IsNone then
                        effectiveOrigin
                    else
                        origin before

                result
                |> rememberOverlayFocus (Some focus)
                |> setFocus
                    true
                    { key = None
                      region = FocusRegion.Avatar }
            | Some(ClientAction.FocusRegion target) -> region target result
            | _ when
                wasHidden
                && not isHidden
                && before.interaction.omniPalette.IsSome = next.interaction.omniPalette.IsSome
                ->
                match FocusReturns.avatarOverlay before.interaction.focusReturns with
                | Some focus -> setFocus true focus result
                | None -> region FocusRegion.Composer result
            | _ when
                (match before.panel, next.panel with
                 | Some { state = PanelState.ProfileDetail(ProfileDetail.Loading _) },
                   Some { state = PanelState.ProfileDetail(ProfileDetail.Edit _) } -> true
                 | _ -> false)
                ->
                focusOpenedPanel PanelKind.ProfileDetail result
            | _ when
                (match before.panel |> Option.bind _.sessions, next.panel |> Option.bind _.sessions with
                 | Some { deletion = Some(SessionDeletion.Confirm(_, false)) },
                   Some { deletion = Some(SessionDeletion.ForceSubtree _) } -> true
                 | _ -> false)
                ->
                panelFocus (PanelControlKey.button PanelKind.Sessions PanelButton.CancelDelete) result
            | Some(ClientAction.Detail(DetailAction.ConfirmSessionDelete _)) ->
                panelFocus (PanelControlKey.button PanelKind.Sessions PanelButton.CancelDelete) result
            | Some(ClientAction.Detail DetailAction.ConfirmProfileDelete) ->
                panelFocus (PanelControlKey.button PanelKind.ProfileDetail PanelButton.CancelDelete) result
            | Some(ClientAction.OpenPanel name) when newPanel = Some name && (initialPanelKey result name).IsSome ->
                focusOpenedPanel name result
            | Some(ClientAction.OpenAvatarSettings _) when newPanel = Some PanelKind.Settings ->
                panelFocus (PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields) result
            | Some(ClientAction.PathPicker PathPickerAction.SubmitInput) when
                next.panel
                |> Option.exists (fun panel ->
                    match panel.state with
                    | PanelState.PathPicker picker -> picker.reading.IsNone && picker.root.IsSome
                    | _ -> false)
                ->
                requestFocus
                    { key = Some PathPicker.listKey.terminalKey
                      region = FocusRegion.Panel }
                    result
            | Some ClientAction.FocusSettingsFilter ->
                panelFocus (PanelControlKey.entry PanelKind.Settings PanelField.SettingsFilter) result
            | Some ClientAction.Escape when oldPanel = Some PanelKind.Settings && newPanel = oldPanel ->
                panelFocus (PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields) result
            | Some ClientAction.JumpToLatest -> result |> clearOrigin |> region FocusRegion.Conversation
            | Some(ClientAction.AppendToComposer _) -> region FocusRegion.Composer result
            | Some ClientAction.Escape when
                before.panel.IsNone
                && next.panel.IsNone
                && obj.ReferenceEquals(before.interaction.readers, next.interaction.readers)
                && not (ClientState.composerFocused result)
                ->
                region FocusRegion.Composer result
            | _ -> result

        let result =
            if wasHidden && not isHidden then
                rememberOverlayFocus None result
            else
                result

        result |> ClientRequests.retainReferenceOrigin

    /// Resolve an unavailable key within its region, then return to the composer.
    let fallback (state: ClientSnapshot) region (targets: FocusTarget list) =
        let region = FocusRegion.ofKey region

        let preferredPanelEditor =
            state.panel
            |> Option.exists (fun panel ->
                List.contains panel.name [ PanelKind.Search; PanelKind.Reference; PanelKind.Rename ])

        (if region = FocusRegion.Panel then
             match state.panel |> Option.map _.name with
             | Some PanelKind.Question ->
                 let listKey = PanelControlKey.list PanelKind.Question PanelListSlot.Main

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () ->
                     targets
                     |> List.tryFind (fun target -> FocusTarget.inRegion FocusRegion.Panel target && target.IsEditor))
             | Some PanelKind.PathPicker ->
                 let entry = PanelControlKey.entry PanelKind.PathPicker PanelField.PathFilter

                 targets
                 |> List.tryFind (fun target -> target.Key = PathPicker.listKey.terminalKey)
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = entry))
             | Some PanelKind.Tools ->
                 targets
                 |> List.tryFind (fun target -> target.Key = toolsListKey)
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = toolsSearchKey))
             | Some PanelKind.Profiles ->
                 let listKey = PanelControlKey.list PanelKind.Profiles PanelListSlot.Main
                 let newKey = PanelControlKey.button PanelKind.Profiles PanelButton.NewProfile

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = newKey))
             | Some PanelKind.SettingsDetail ->
                 let listKey = PanelControlKey.list PanelKind.SettingsDetail PanelListSlot.Main

                 let addKey = PanelControlKey.button PanelKind.SettingsDetail PanelButton.Add


                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () -> targets |> List.tryFind (fun target -> target.Key = addKey))
                 |> Option.orElseWith (fun () ->
                     targets
                     |> List.tryFind (fun target ->
                         FocusTarget.inRegion FocusRegion.Panel target
                         && target.Key
                            <> PanelControlKey.scroll PanelKind.SettingsDetail PanelScroll.Content))
             | Some PanelKind.Sessions ->
                 let hasSessions =
                     state.panel
                     |> Option.bind _.sessionPage
                     |> Option.exists (fun page -> not page.entries.IsEmpty)

                 let listKey = PanelControlKey.list PanelKind.Sessions PanelListSlot.Main
                 let searchKey = PanelControlKey.entry PanelKind.Sessions PanelField.SessionQuery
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
                         && target.Key <> PanelControlKey.scroll PanelKind.Item PanelScroll.Content))
             | Some PanelKind.Close ->
                 let closeButtonKey = PanelControlKey.button PanelKind.Close PanelButton.CloseSession
                 targets |> List.tryFind (fun target -> target.Key = closeButtonKey)
             | Some PanelKind.Leave ->
                 let keepKey = PanelControlKey.button PanelKind.Leave PanelButton.KeepWork
                 targets |> List.tryFind (fun target -> target.Key = keepKey)
             | Some PanelKind.Help ->
                 let displayKey = PanelControlKey.display PanelKind.Help (Some ReaderSlot.Help)
                 targets |> List.tryFind (fun target -> target.Key = displayKey)
             | Some(PanelKind.Notice as panelKind)
             | Some(PanelKind.Call as panelKind)
             | Some(PanelKind.Diagnostics as panelKind) ->
                 targets
                 |> List.tryFind (fun target ->
                     FocusTarget.inRegion FocusRegion.Panel target
                     && target.Key <> PanelControlKey.scroll panelKind PanelScroll.Content)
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
                     | Some panelName ->
                         initialPanelKey state panelName
                         |> Option.bind (fun tabKey -> targets |> List.tryFind (fun target -> target.Key = tabKey))
                     | _ -> None)
         else
             None)
        |> Option.orElseWith (fun () -> regionStart region targets)
        |> Option.orElseWith (fun () -> regionStart FocusRegion.Composer targets)
