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
        |> Option.bind _.settingField
        |> Option.map (PanelControlKey.entry PanelKind.Settings)

    let private activeTabButtonKey (name: PanelKind) =
        match name with
        | PanelKind.Status -> Some(PanelControlKey.button PanelKind.Status (PanelButton.Tab PanelKind.Status))
        | PanelKind.Settings -> Some(PanelControlKey.button name (PanelButton.Tab PanelKind.Settings))
        | PanelKind.Tools -> Some(PanelControlKey.button PanelKind.Tools (PanelButton.Tab PanelKind.Tools))
        | PanelKind.Budget -> Some(PanelControlKey.button name (PanelButton.Tab PanelKind.Budget))
        | _ -> None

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
                && before.selected = next.selected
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
                match returning with
                | Some focus -> setFocus true focus next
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
                    elif panelChanged then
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
                            | None -> next |> region FocusRegion.Panel
                        | None ->
                            let focus =
                                FocusReturns.surface next.interaction.focusReturns
                                |> Option.defaultValue
                                    { key = None
                                      region = FocusRegion.Composer }

                            next |> clearOrigin |> requestFocus focus
                    elif
                        newPanel = Some PanelKind.Settings
                        && settingsInlineEntryKey before <> settingsInlineEntryKey next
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
                    else
                        next

        let result =
            match rawAction with
            | Some(ClientAction.Avatar(AvatarAction.OpenComposer | AvatarAction.ReturnToComposer)) ->
                region FocusRegion.Composer result
            | Some(ClientAction.Avatar(AvatarAction.CycleStage true)) when
                next.interaction.avatar
                |> Option.exists (fun avatar -> avatar.stage.mode <> Galatea.Avatar.AvatarStageMode.Full)
                ->
                region FocusRegion.Composer result
            | Some(ClientAction.FocusRegion target) -> region target result
            | Some ClientAction.OpenModelSettings ->
                requestFocus
                    { key = Some(PanelControlKey.list PanelKind.Settings PanelListSlot.SettingsFields)
                      region = FocusRegion.Panel }
                    result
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

        result |> ClientRequests.retainReferenceOrigin

    /// Resolve an unavailable key within its region, then return to the composer.
    let fallback (state: ClientSnapshot) region (targets: FocusTarget list) =
        let region = FocusRegion.ofKey region

        let preferredPanelEditor =
            state.panel
            |> Option.exists (fun panel ->
                List.contains panel.name [ PanelKind.Search; PanelKind.Reference; PanelKind.Budget; PanelKind.Rename ])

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
                         && target.Key <> PanelControlKey.button PanelKind.Item PanelButton.Back))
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
                     && target.Key <> PanelControlKey.button panelKind PanelButton.Back)
             | Some PanelKind.Tools ->
                 let listKey = PanelControlKey.list PanelKind.Tools PanelListSlot.Capabilities

                 let entryKey =
                     PanelControlKey.entry PanelKind.Tools (PanelField.Session SettingField.Tools)

                 let tabKey =
                     PanelControlKey.button PanelKind.Tools (PanelButton.Tab PanelKind.Tools)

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
                     | Some panelName ->
                         activeTabButtonKey panelName
                         |> Option.bind (fun tabKey -> targets |> List.tryFind (fun target -> target.Key = tabKey))
                     | _ -> None)
         else
             None)
        |> Option.orElseWith (fun () -> regionStart region targets)
        |> Option.orElseWith (fun () -> regionStart FocusRegion.Composer targets)
