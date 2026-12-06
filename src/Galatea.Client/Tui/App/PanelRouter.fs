namespace Galatea.Tui

open System
open Galatea.Terminal

module internal PanelRouter =
    let update transform (state: ClientSnapshot) =
        match state.panel with
        | Some panel ->
            let mapped = transform panel

            if obj.ReferenceEquals(mapped, panel) then
                state
            else
                { state with
                    panelStack = PanelStack.show (mapped, state.coveredPanels)
                }
        | None -> state

    let notify notice state =
        update (fun panel -> { panel with notice = Some notice }) state, []

    let private setView view (state: ClientSnapshot) =
        { state with
            interaction =
                { state.interaction with
                    terminal =
                        { state.interaction.terminal with
                            View = view
                        }
                }
        }

    let tryCreate kind title =
        match kind with
        | PanelKind.Status -> Some(PanelPage.Status StatusPanelState.init)
        | PanelKind.Rename -> Some(PanelPage.Rename(Dialogs.Rename.init title))
        | PanelKind.Close -> Some PanelPage.Close
        | PanelKind.Leave -> Some PanelPage.Leave
        | PanelKind.Context -> Some(PanelPage.Context None)
        | PanelKind.Call -> Some(PanelPage.Call { reference = CallRef.Call "" })
        | PanelKind.Item -> Some(PanelPage.Item(ItemPanelState.init ItemMode.Actions ItemInspectionState.empty))
        | PanelKind.Diagnostics ->
            Some(PanelPage.Item(ItemPanelState.init ItemMode.Diagnostics ItemInspectionState.empty))
        | PanelKind.Notice -> Some PanelPage.Alerts
        | PanelKind.Rewind -> Some(PanelPage.Rewind RewindState.init)
        | PanelKind.Search -> Some(PanelPage.Search(SearchState.init ()))
        | PanelKind.Settings -> Some(PanelPage.Settings SettingsModel.Empty)
        | PanelKind.Profiles -> Some(PanelPage.Profiles(ProfilesModel.Create []))
        | PanelKind.ModelPicker -> Some(PanelPage.ModelPicker(ModelPickerModel.Empty))
        | PanelKind.Tools -> Some(PanelPage.Tools ToolsModel.Empty)
        | PanelKind.Hub -> Some(PanelPage.Hub HubModel.Empty)
        | PanelKind.Question -> Some(PanelPage.Question(QuestionModel.Private(None, None)))
        | _ -> None

    let focusCandidates (panel: ClientPanel) =
        let keys =
            match panel.state with
            | PanelPage.Status state -> StatusPanelState.focusCandidates state
            | PanelPage.Rename _ -> Dialogs.Rename.focusCandidates
            | PanelPage.Close -> Dialogs.Close.focusCandidates
            | PanelPage.Leave -> Dialogs.Leave.focusCandidates
            | PanelPage.Btw _ -> Dialogs.Btw.focusCandidates
            | PanelPage.Context _ -> ContextPanelState.focusCandidates
            | PanelPage.Call _ -> CallPanelState.focusCandidates
            | PanelPage.Item state -> ItemPanelState.focusCandidates state
            | PanelPage.Alerts -> AlertsPanelState.focusCandidates
            | PanelPage.Rewind _ -> RewindState.focusCandidates
            | PanelPage.Search _ -> SearchState.focusCandidates
            | _ -> []

        keys
        |> List.map (fun local ->
            {
                scope = panel.keyScope
                local = local
            })

    let private scopedView (panel: ClientPanel) (view: UiViewState) =
        let owns key =
            PanelKeyScope.tryOwner key = Some panel.scope

        view.Prune owns, view.Prune(owns >> not)

    let restoreRewindScroll (panel: ClientPanel) (state: ClientSnapshot) =
        match panel.state with
        | PanelPage.Rewind { originScroll = Some origin } ->
            let key = ReaderKey.Conversation panel.owner
            let reader = (state.interaction.reader key).RestoreScroll origin

            { state with
                interaction =
                    { state.interaction with
                        readers = state.interaction.readers.Add(key, reader)
                    }
            }
        | _ -> state

    let private deactivate (state: ClientSnapshot) =
        match state.panel with
        | None -> state, None
        | Some panel ->
            let retire (request: PendingRequest) =
                match request.context with
                | RequestContext.PrepareRewind _ -> { request with current = false }
                | _ -> request

            let view, remaining = scopedView panel state.interaction.terminal.View

            { setView remaining state with
                panelStack = PanelStack.create None state.coveredPanels
                pending =
                    match panel.request with
                    | Some id -> state.pending |> Map.change id (Option.map retire)
                    | None -> state.pending
            },
            Some { panel with view = view }

    let private activate (panel: ClientPanel) (state: ClientSnapshot) =
        let view = state.interaction.terminal.View

        let merge left right =
            (left, right) ||> Map.fold (fun acc key value -> Map.add key value acc)

        let next =
            setView
                {
                    Lists = merge view.Lists panel.view.Lists
                    Scrolls = merge view.Scrolls panel.view.Scrolls
                    ManualScrolls = Set.union view.ManualScrolls panel.view.ManualScrolls
                    Horizontal = merge view.Horizontal panel.view.Horizontal
                    EditorColumns = merge view.EditorColumns panel.view.EditorColumns
                    EditorSeen = merge view.EditorSeen panel.view.EditorSeen
                }
                state

        { next with
            panelStack = PanelStack.show ({ panel with view = UiViewState.Empty }, state.coveredPanels)
            interaction =
                { next.interaction with
                    focusIntent = FocusIntent.PanelOpened panel.name
                }
        }

    let cover (state: ClientSnapshot) =
        let next, covered = deactivate state

        match covered with
        | None -> state
        | Some panel ->
            let panel =
                match panel.state with
                | PanelPage.PathPicker picker when picker.reading.IsSome ->
                    { panel with
                        state = PanelPage.PathPicker { picker with reading = None }
                    }
                | _ -> panel

            let focus =
                FocusReturns.omni state.interaction.focusReturns
                |> Option.defaultValue state.focusOrigin

            { next with
                panelStack = PanelStack.create None ((panel, focus) :: state.coveredPanels)
            }

    let pages (state: ClientSnapshot) =
        [
            yield! Option.toList state.panel
            for panel, _ in state.coveredPanels -> panel
        ]

    let evictClosed (state: ClientSnapshot) =
        let live = pages state |> List.map _.scope |> Set.ofList

        let readers =
            state.interaction.readers
            |> Map.filter (fun key _ ->
                match key with
                | ReaderKey.Panel(scope, _, _, _) -> live.Contains scope
                | _ -> true)

        let view =
            state.interaction.terminal.View.Prune(fun key -> PanelKeyScope.tryOwner key |> Option.forall live.Contains)

        let next = setView view state

        { next with
            footerPathPicker = next.footerPathPicker |> Option.filter live.Contains
            themePicker = next.themePicker |> Option.filter live.Contains
            interaction =
                { next.interaction with
                    readers = readers
                }
        }

    let restoreReaders (previous: ClientSnapshot) (state: ClientSnapshot) =
        let readers =
            (state.interaction.readers, previous.interaction.readers)
            ||> Map.fold (fun readers key reader ->
                match key with
                | ReaderKey.Panel _ -> readers.Add(key, reader)
                | _ -> readers)

        { state with
            interaction =
                { state.interaction with
                    readers = readers
                }
        }
        |> evictClosed

    let private returnFocus (state: ClientSnapshot) =
        FocusReturns.surface state.interaction.focusReturns
        |> Option.defaultValue
            {
                key = None
                region = FocusRegion.Composer
            }

    let pop (state: ClientSnapshot) =
        let next, _ = deactivate state

        match state.coveredPanels with
        | (panel, focus) :: rest ->
            let next =
                activate
                    panel
                    { next with
                        panelStack = PanelStack.create None rest
                    }

            { next with
                interaction =
                    { next.interaction with
                        focusIntent =
                            match focus.key with
                            | Some key when
                                focus.region = FocusRegion.Panel
                                && PanelKeyScope.tryOwner key = Some panel.scope
                                ->
                                FocusIntent.Return(focus, true)
                            | _ -> FocusIntent.PanelOpened panel.name
                    }
            }
            |> evictClosed
        | [] ->
            { next with
                interaction =
                    { next.interaction with
                        focusIntent = FocusIntent.Return(returnFocus state, false)
                        focusReturns = FocusReturns.setSurface None next.interaction.focusReturns
                    }
            }
            |> evictClosed

    let showConversation (state: ClientSnapshot) =
        let state =
            [
                yield! Option.toList state.panel
                for panel, _ in state.coveredPanels -> panel
            ]
            |> List.fold (fun current panel -> restoreRewindScroll panel current) state

        let next, _ = deactivate state

        { next with
            panelStack = PanelStack.empty
            interaction =
                { next.interaction with
                    focusIntent =
                        match next.interaction.focusIntent with
                        | FocusIntent.Composer -> FocusIntent.Composer
                        | _ when state.panel.IsSome || not state.coveredPanels.IsEmpty ->
                            FocusIntent.Return(returnFocus state, false)
                        | intent -> intent
                    focusReturns =
                        next.interaction.focusReturns
                        |> FocusReturns.setSurface None
                        |> FocusReturns.setSearch None
                }
        }
        |> evictClosed

    let switch page (state: ClientSnapshot) =
        let next =
            if (FocusReturns.search state.interaction.focusReturns).IsSome then
                showConversation state
            else
                let state =
                    state.panel
                    |> Option.fold (fun current panel -> restoreRewindScroll panel current) state

                deactivate state |> fst |> evictClosed

        let next =
            if
                state.panel.IsNone
                && next.coveredPanels.IsEmpty
                && (FocusReturns.surface next.interaction.focusReturns).IsNone
                && state.interaction.focusIntent <> FocusIntent.Composer
            then
                let origin =
                    FocusReturns.omni state.interaction.focusReturns
                    |> Option.defaultValue state.focusOrigin

                { next with
                    interaction =
                        { next.interaction with
                            focusReturns = FocusReturns.setSurface (Some origin) next.interaction.focusReturns
                        }
                }
            else
                next

        let sequence = state.panelSequence + 1L
        activate (ClientPanel.create (PanelId sequence) state.selected page) { next with panelSequence = sequence }

    let replaceTop page state = switch page state

    let openPanel page state = switch page (cover state)

    let map transform (state: ClientSnapshot) =
        let next = update transform state

        let rec mapCovered stack =
            match stack with
            | (panel, focus) :: rest ->
                let mapped = transform panel
                let tail = mapCovered rest

                if obj.ReferenceEquals(mapped, panel) && obj.ReferenceEquals(tail, rest) then
                    stack
                else
                    (mapped, focus) :: tail
            | [] -> []

        let covered = mapCovered state.coveredPanels

        if obj.ReferenceEquals(covered, state.coveredPanels) then
            next
        else
            { next with
                panelStack = PanelStack.create next.panel covered
            }

    let mapConfiguration transform state =
        map
            (fun panel ->
                match panel.state with
                | PanelPage.Settings _
                | PanelPage.ModelPicker _
                | PanelPage.SettingsDetail _ -> transform panel
                | _ -> panel)
            state

    let exists predicate (state: ClientSnapshot) =
        Option.exists predicate state.panel
        || List.exists (fst >> predicate) state.coveredPanels

    let dismissCovered scope updateParent (state: ClientSnapshot) =
        match state.coveredPanels |> List.tryFindIndex (fun (panel, _) -> panel.scope = scope) with
        | Some index ->
            let above, dismissed = List.splitAt index state.coveredPanels

            let below =
                match List.tail dismissed with
                | (parent, focus) :: rest -> (updateParent parent, focus) :: rest
                | [] -> []

            { state with
                panelStack = PanelStack.create state.panel (above @ below)
            }
            |> evictClosed
        | None -> state

    let matchesRequest (pending: PendingRequest) id (panel: ClientPanel) =
        pending.panelScope = Some panel.scope
        && panel.owner = pending.target
        && panel.request = Some id

    let reply pending id transform state =
        map
            (fun panel ->
                if matchesRequest pending id panel then
                    transform panel
                else
                    panel)
            state

    let complete pending id state =
        reply pending id (ClientPanel.withRequest None) state

    let applyFocus outcome (state: ClientSnapshot) =
        match outcome with
        | PanelOutcome.Focus request when state.panel |> Option.exists (fun panel -> panel.scope = request.scope.id) ->
            { state with
                interaction =
                    { state.interaction with
                        focusIntent =
                            FocusIntent.Return(
                                {
                                    key = Some(request.scope.key request.local)
                                    region = FocusRegion.Panel
                                },
                                false
                            )
                    }
            }
        | _ -> state

    let requestFocus localKey (state: ClientSnapshot) =
        match state.panel with
        | Some panel ->
            applyFocus
                (PanelOutcome.Focus
                    {
                        scope = panel.keyScope
                        local = localKey panel
                    })
                state
        | None -> state

    let replyWithFocus pending id accept (state: ClientSnapshot) =
        let update panel =
            if matchesRequest pending id panel then
                accept panel
            else
                panel, PanelOutcome.Stay

        let active = state.panel |> Option.map update

        let covered =
            state.coveredPanels
            |> List.map (fun (panel, focus) ->
                match update panel with
                | updated, PanelOutcome.Focus request ->
                    updated,
                    {
                        key = Some(request.scope.key request.local)
                        region = FocusRegion.Panel
                    }
                | updated, _ -> updated, focus)

        let next =
            { state with
                panelStack = PanelStack.create (Option.map fst active) covered
            }

        active |> Option.fold (fun state (_, outcome) -> applyFocus outcome state) next

    let private reduceList page command local select =
        function
        | ListInput.Select row -> page (select row), PanelOutcome.Stay
        | ListInput.Invoke action -> page local, command action

    let private updatePage message page =
        match page, message with
        | PanelPage.Settings local, PanelMsg.Config input ->
            reduceList PanelPage.Settings PanelOutcome.Config local (local.Select) input
        | PanelPage.SettingsDetail local, PanelMsg.ConfigDetail input ->
            reduceList PanelPage.SettingsDetail PanelOutcome.ConfigDetail local (local.Select) input
        | PanelPage.Profiles local, PanelMsg.Profiles input ->
            reduceList PanelPage.Profiles PanelOutcome.Profiles local (local.Select) input
        | PanelPage.ModelPicker local, PanelMsg.SelectModel value ->
            PanelPage.ModelPicker(ModelPickerModel.select value local), PanelOutcome.Stay
        | PanelPage.ModelPicker _, PanelMsg.ModelPicker action -> page, PanelOutcome.ModelPicker action
        | PanelPage.Tools local, PanelMsg.Tools input ->
            reduceList PanelPage.Tools PanelOutcome.Tools local (local.Select) input
        | PanelPage.ProfileDetail _, PanelMsg.Profiles(ListInput.Invoke action) -> page, PanelOutcome.Profiles action
        | PanelPage.Question local, PanelMsg.SelectQuestionOption value ->
            PanelPage.Question(QuestionModel.select value local), PanelOutcome.Stay
        | PanelPage.BackdropDim _, PanelMsg.BackdropDim message -> page, PanelOutcome.BackdropDim message
        | PanelPage.PathPicker picker, PanelMsg.PathPicker action ->
            let next, command = PathPicker.update action picker
            PanelPage.PathPicker next, PanelOutcome.PathPicker command
        | PanelPage.ChoicePicker picker, PanelMsg.ChoicePicker action ->
            let next, outcome = ChoicePicker.update action picker

            PanelPage.ChoicePicker next,
            (outcome
             |> Option.map PanelOutcome.ChoicePicker
             |> Option.defaultValue PanelOutcome.Stay)
        | PanelPage.Status local, PanelMsg.Status message ->
            let next, outcome = StatusPanelState.update message local
            PanelPage.Status next, outcome
        | PanelPage.Rename local, PanelMsg.Rename message ->
            let next, outcome = Dialogs.Rename.update message local
            PanelPage.Rename next, outcome
        | PanelPage.Close, PanelMsg.Close message -> page, Dialogs.Close.update message
        | PanelPage.Leave, PanelMsg.Leave message -> page, Dialogs.Leave.update message
        | PanelPage.Btw local, PanelMsg.Btw message ->
            PanelPage.Btw(Dialogs.Btw.update message local), PanelOutcome.Stay
        | PanelPage.Context _, PanelMsg.Context message -> page, ContextPanelState.update message
        | PanelPage.Item local, PanelMsg.Item message ->
            let next, outcome = ItemPanelState.update message local
            PanelPage.Item next, outcome
        | PanelPage.Alerts, PanelMsg.Alerts message -> page, AlertsPanelState.update message
        | PanelPage.Rewind local, PanelMsg.Rewind message ->
            let next, outcome = RewindState.update message local
            PanelPage.Rewind next, outcome
        | PanelPage.Search local, PanelMsg.Search message ->
            let next, outcome = SearchState.update message local
            PanelPage.Search next, outcome
        | (PanelPage.Call _ | PanelPage.Item _ | PanelPage.Alerts | PanelPage.Question _), PanelMsg.Read(slot, action) ->
            page, PanelOutcome.Route(HostIntent.ReadPanel(slot, action))
        | _ -> page, PanelOutcome.Stay

    let selectRow route row (panel: ClientPanel) =
        let message = route (ListInput.Select row)

        { panel with
            state = updatePage message panel.state |> fst
        }

    let updateMessage scope message (state: ClientSnapshot) =
        match state.panel with
        | Some panel when panel.scope = scope ->
            let page, outcome = updatePage message panel.state

            let next =
                { state with
                    panelStack = PanelStack.show ({ panel with state = page }, state.coveredPanels)
                }

            let next =
                match panel.state, page, panel.request with
                | PanelPage.Rewind before, PanelPage.Rewind after, Some id when
                    before.selectedPrompt <> after.selectedPrompt
                    ->
                    match next.pending.TryFind id with
                    | Some({
                               context = RequestContext.PrepareRewind _
                           } as request) ->
                        { next with
                            panelStack =
                                PanelStack.create
                                    (next.panel |> Option.map (ClientPanel.withRequest None))
                                    next.coveredPanels
                            pending = next.pending.Add(id, { request with current = false })
                        }
                    | _ -> next
                | _ -> next

            next, outcome
        | _ -> state, PanelOutcome.Stay

    let acceptBtw pending id answer =
        reply pending id (fun panel ->
            let page, _ = updatePage (PanelMsg.Btw(BtwMsg.Answer answer)) panel.state

            { panel with
                state = page
                request = None
            })

    let acceptHostStatus pending id append status (state: ClientSnapshot) =
        let accept focused (panel: ClientPanel) =
            match panel.state with
            | PanelPage.Status local when matchesRequest pending id panel ->
                let next, outcome =
                    StatusPanelState.accept panel.keyScope focused append status local

                { panel with
                    state = PanelPage.Status next
                    request = None
                },
                outcome
            | _ -> panel, PanelOutcome.Stay

        let active = state.panel |> Option.map (accept state.focusOrigin.key)

        let covered =
            state.coveredPanels
            |> List.map (fun (panel, focus) ->
                let page, outcome = accept focus.key panel

                match outcome with
                | PanelOutcome.Focus request ->
                    { page with
                        view = page.view.ClearManualScrolls()
                    },
                    { focus with
                        key = Some(request.scope.key request.local)
                    }
                | _ -> page, focus)

        let next =
            { state with
                sessions = state.sessions.recordParents status.sessions
                panelStack = PanelStack.create (Option.map fst active) covered
            }

        active
        |> Option.fold (fun current (_, outcome) -> applyFocus outcome current) next

    let mapStatus transform =
        map (fun panel ->
            match panel.state with
            | PanelPage.Status local ->
                { panel with
                    state = PanelPage.Status(transform local)
                }
            | _ -> panel)
