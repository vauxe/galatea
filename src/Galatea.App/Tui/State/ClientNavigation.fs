namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

/// Pure focus policy. UiApp resolves the requested key or region against the next frame.
module ClientNavigation =
    let origin (state: ClientSnapshot) = state.focusOrigin

    let canEmptyBack (state: ClientSnapshot) =
        let editor = ClientState.composerEditor state

        ClientState.panelFree state
        && ClientState.composerFocused state
        && editor.Length = 0
        && not editor.HasSelection
        && (state.interaction.reader state.readerKey).Selection.IsNone
        && state.interaction.historySearch.IsNone
        && not (ClientState.shellMode state)

    let private parent state =
        ClientState.selectedSession state |> Option.bind _.parent

    let back (state: ClientSnapshot) =
        match state.active, state.channelReturn, parent state with
        | ActiveSurface.Channel _, _, _ -> ClientActions.actOpenWorkspace WorkspaceStart.Rooms state
        | _, Some _, _ -> ClientChannels.returnToChannel state
        | _, None, Some id -> ClientState.selectSession true id state
        | _ -> ClientActions.actOpenPanel PanelKind.Workspace state

    let private children parent (state: ClientSnapshot) =
        state.sessions
        |> Map.values
        |> Seq.filter (fun session -> session.parent = Some parent)
        |> Seq.toList

    let private adjacent delta selected values =
        values
        |> List.tryFindIndex ((=) selected)
        |> Option.map (fun index -> values[(index + delta + values.Length) % values.Length])

    let private openSibling delta (state: ClientSnapshot) =
        let members (view: ChannelView) =
            view.snapshot.members |> List.map _.session_id

        match state.activeChannel with
        | Some view ->
            let endpoint = if delta < 0 then List.tryLast else List.tryHead

            match view |> members |> endpoint with
            | Some id -> ClientChannels.openSession id state
            | None -> state, []
        | None ->
            let peers =
                match state.channelReturn with
                | Some returning -> members state.channels[returning.channelId]
                | None ->
                    parent state
                    |> Option.map (fun id -> children id state |> List.map _.session)
                    |> Option.defaultValue []

            let current = (ClientState.conversation state).session

            match current |> Option.bind (fun id -> adjacent delta id peers) with
            | Some id when Some id <> current ->
                let next, effects = ClientState.selectSession state.channelReturn.IsNone id state

                { next with
                    channelReturn = state.channelReturn },
                effects
            | _ -> state, []

    let spatial direction (state: ClientSnapshot) =
        match direction, state.panel with
        | SpatialNavigation.Back, Some panel when panel.name = PanelKind.Workspace -> ClientState.closePanel state
        | _, Some _ -> state, []
        | _ when ClientState.omniPaletteVisible state -> state, []
        | SpatialNavigation.EmptyBack, None when not (canEmptyBack state) -> state, []
        | (SpatialNavigation.Back | SpatialNavigation.EmptyBack), None -> back state
        | SpatialNavigation.Forward, None ->
            match state.activeChannel with
            | Some view ->
                match List.tryHead view.snapshot.members with
                | Some member_ -> ClientChannels.openSession member_.session_id state
                | None -> state, []
            | None when state.channelReturn.IsNone && (parent state).IsNone ->
                match
                    (ClientState.conversation state).session
                    |> Option.bind (fun root ->
                        children root state
                        |> List.tryFind (fun child ->
                            child.state = SessionRunState.Running || child.state = SessionRunState.Waiting))
                with
                | Some child -> ClientState.selectSession true child.session state
                | None -> state, []
            | None -> state, []
        | SpatialNavigation.Previous, None -> openSibling -1 state
        | SpatialNavigation.Next, None -> openSibling 1 state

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
                | PanelState.SettingsDetail(SettingsDetail.Rules, _) ->
                    Some(entry (DetailFieldId.Rules RuleGroup.Allow))
                | PanelState.SettingsDetail(SettingsDetail.Shell, _) -> Some(entry DetailFieldId.ShellPassEnv)
                | PanelState.SettingsDetail((SettingsDetail.SessionProfile _ | SettingsDetail.Collection _), _) ->
                    Some(PanelControlKey.list panel.name PanelListSlot.Main)
                | PanelState.SettingsDetail(detail, settings) ->
                    ConfigForms.fieldsFor settings (DetailForms.read panel) detail
                    |> List.tryHead
                    |> Option.map (fun field -> entry field.id)
                | _ -> None)
        | PanelKind.RoomEditor ->
            match state.panel |> Option.map _.state with
            | Some(PanelState.ChannelDetail(ChannelDetail.Edit _)) ->
                Some(
                    PanelControlKey.entry
                        PanelKind.RoomEditor
                        (PanelField.Detail(DetailFieldId.Channel ChannelField.Title))
                )
            | Some(PanelState.ChannelDetail(ChannelDetail.ConfirmDelete _)) ->
                Some(PanelControlKey.button PanelKind.RoomEditor PanelButton.CancelDelete)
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
        | PanelKind.ModelPicker
        | PanelKind.ChoicePicker as kind -> Some(PanelControlKey.list kind PanelListSlot.Main)
        | PanelKind.BackdropDim -> Some(PanelControlKey.entry PanelKind.BackdropDim PanelField.BackdropDim)
        | PanelKind.Rename -> Some(PanelControlKey.entry PanelKind.Rename PanelField.SessionTitle)
        | PanelKind.Close -> Some(PanelControlKey.button PanelKind.Close PanelButton.CloseSession)
        | PanelKind.Leave -> Some(PanelControlKey.button PanelKind.Leave PanelButton.KeepWork)
        | PanelKind.Question ->
            let focus slot (question: QuestionSnapshot) =
                if question.options.IsEmpty then
                    PanelControlKey.entry PanelKind.Question (PanelField.QuestionAnswer question.id)
                else
                    PanelControlKey.list PanelKind.Question slot

            match ClientChannels.currentQuestion state, state.panel with
            | Some(sid, _, question), _ -> Some(focus (PanelListSlot.RoomQuestionChoices(sid, question.id)) question)
            | None, Some { state = PanelState.Question(Some question) } -> Some(focus PanelListSlot.Main question)
            | _ -> Some(PanelControlKey.scroll PanelKind.Question PanelScroll.Content)
        | PanelKind.Rewind -> Some(PanelControlKey.list PanelKind.Rewind PanelListSlot.Main)
        | PanelKind.Workspace -> Some(PanelControlKey.list PanelKind.Workspace PanelListSlot.Main)
        | PanelKind.PathPicker -> Some PathPicker.listKey.terminalKey
        | PanelKind.Tools -> Some toolsListKey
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

        let jumpsToLatest =
            match rawAction with
            | Some ClientAction.JumpToLatest -> true
            | Some(ClientAction.Reader(key, ReaderAction.JumpToLatest)) -> key = before.readerKey
            | _ -> false

        let effectiveOrigin =
            FocusReturns.omni before.interaction.focusReturns
            |> Option.defaultValue (origin before)

        let oldPanel = before.panel |> Option.map _.name
        let newPanel = next.panel |> Option.map _.name

        let result =
            match next.interaction.focusIntent with
            | FocusIntent.PanelOpened name -> focusOpenedPanel name next
            | FocusIntent.Return(focus, preserve) -> setFocus preserve focus next
            | FocusIntent.Composer -> next |> clearOrigin |> region FocusRegion.Composer
            | FocusIntent.ComposerMode ->
                next
                |> clearOrigin
                |> region (
                    match newPanel with
                    | Some name when name <> PanelKind.Reference -> FocusRegion.Panel
                    | _ -> FocusRegion.Composer
                )
            | FocusIntent.OmniOpened ->
                requestFocus
                    { key = Some OmniControl.Editor.key
                      region = FocusRegion.Omni }
                    next
            | FocusIntent.OmniClosed ->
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
            | FocusIntent.Unchanged
            | FocusIntent.StageVisibility _ -> next

        let result =
            match event with
            | ClientEvent.Act(ClientAction.RevealSearchResult _) ->
                result |> clearOrigin |> region FocusRegion.Conversation
            | _ -> result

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
            | ClientEvent.Received(Notification.Room _ | Notification.RoomUpdated _ | Notification.RoomDeleted _),
              _,
              Some { state = PanelState.ChannelDetail _ } -> setFocus true (origin result) result
            | ClientEvent.Received(Notification.Problem { code = ProblemCode.ActiveSubtree
                                                          id = Some id }),
              _,
              Some panel when
                panel.name = PanelKind.Workspace
                && (before.pending.TryFind id
                    |> Option.exists (fun pending ->
                        pending.panelScope = Some panel.scope
                        && (match pending.request with
                            | Request.DeleteSession(_, _, false) -> true
                            | _ -> false)))
                ->
                panelFocus (PanelControlKey.button PanelKind.Workspace PanelButton.CancelDelete) result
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
            | _ -> result

        let visibility =
            match next.interaction.focusIntent with
            | FocusIntent.StageVisibility hidden -> Some hidden
            | _ -> None

        let wasHidden =
            match visibility with
            | Some hidden -> not hidden
            | None -> next.interaction.avatar |> Option.exists _.uiHidden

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
            | _ when isHidden ->
                if (origin result).region = FocusRegion.Avatar then
                    result
                else
                    result
                    |> rememberOverlayFocus (Some(origin result))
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
            | Some(ClientAction.Detail(DetailAction.ConfirmSessionDelete _)) ->
                panelFocus (PanelControlKey.button PanelKind.Workspace PanelButton.CancelDelete) result
            | Some(ClientAction.Detail(DetailAction.ConfirmProfileDelete | DetailAction.ConfirmProfileDeleteNamed _)) ->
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
            | Some(ClientAction.FocusPanelFilter field) ->
                next.panel
                |> Option.map (fun panel -> panelFocus (PanelControlKey.entry panel.name field) result)
                |> Option.defaultValue result
            | Some(ClientAction.FocusPanelList slot) ->
                next.panel
                |> Option.map (fun panel -> panelFocus (PanelControlKey.list panel.name slot) result)
                |> Option.defaultValue result
            | Some ClientAction.Escape when newPanel = oldPanel && newPanel.IsSome ->
                let slot =
                    match newPanel.Value with
                    | PanelKind.Settings -> PanelListSlot.SettingsFields
                    | PanelKind.Tools -> PanelListSlot.Capabilities
                    | _ -> PanelListSlot.Main

                match newPanel.Value with
                | PanelKind.Settings
                | PanelKind.Workspace
                | PanelKind.Tools
                | PanelKind.Profiles
                | PanelKind.PathPicker -> panelFocus (PanelControlKey.list newPanel.Value slot) result
                | _ -> result
            | _ when jumpsToLatest && ClientState.panelFree before ->
                let reader = before.interaction.reader before.readerKey

                if reader.Selection.IsNone && not reader.KeyboardSelecting then
                    result |> clearOrigin |> region FocusRegion.Composer
                else
                    result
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

        { result with
            interaction =
                { result.interaction with
                    focusIntent = FocusIntent.Unchanged } }
        |> ClientRequests.retainReferenceOrigin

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
                 let key = initialPanelKey state PanelKind.Question

                 targets
                 |> List.tryFind (fun target -> Some target.Key = key)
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
             | Some PanelKind.Settings ->
                 let listKey = PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields
                 targets |> List.tryFind (fun target -> target.Key = listKey)
             | Some PanelKind.SettingsDetail ->
                 let listKey = PanelControlKey.list PanelKind.SettingsDetail PanelListSlot.Main

                 targets
                 |> List.tryFind (fun target -> target.Key = listKey)
                 |> Option.orElseWith (fun () ->
                     targets
                     |> List.tryFind (fun target ->
                         FocusTarget.inRegion FocusRegion.Panel target
                         && target.Key
                            <> PanelControlKey.scroll PanelKind.SettingsDetail PanelScroll.Content))
             | Some PanelKind.Workspace ->
                 let listKey = PanelControlKey.list PanelKind.Workspace PanelListSlot.Main
                 targets |> List.tryFind (fun target -> target.Key = listKey)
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
