namespace Galatea.Tui

open Galatea.Protocol

open Galatea.Terminal

/// Pure focus policy. UiApp resolves the requested key or region against the next frame.
module ClientNavigation =
    let origin (state: ClientState) =
        let terminal = state.interaction.terminal

        { key =
            if terminal.FocusedKey = "" then
                None
            else
                Some terminal.FocusedKey
          region =
            if terminal.FocusedRegion = "" then
                "composer"
            else
                terminal.FocusedRegion }

    let resolveFocus (origin: ClientFocus) (targets: FocusTarget list) =
        targets
        |> List.tryFind (fun target -> target.Region = origin.region && Some target.Key = origin.key)
        |> Option.orElseWith (fun () ->
            let region =
                if targets |> List.exists (fun target -> target.Region = origin.region) then
                    origin.region
                else
                    "composer"

            targets
            |> List.tryFind (fun target -> target.Region = region && (region <> "composer" || target.IsEditor)))

    let private rememberBrowserFocus (before: ClientState) (next: ClientState) =
        match before.panel with
        | Some panel when
            TerminalLayout.isBrowser panel.name
            && before.interaction.terminal.FocusedRegion = "panel"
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

    let private rememberBrowserScroll (before: ClientState) (next: ClientState) =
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

            let offset = source.interaction.terminal.View.Scrolls.TryFind(panel.name + ":list")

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

    let private restoreBrowserScroll (state: ClientState) =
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
                                View = state.interaction.terminal.View.WithScroll(panel.name + ":list", offset) } } }
        | _ -> state

    let private requestFocus (focus: ClientFocus) (state: ClientState) =
        { state with
            interaction =
                { state.interaction with
                    terminal =
                        { state.interaction.terminal with
                            FocusedKey = focus.key |> Option.defaultValue ""
                            FocusedRegion = focus.region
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
    let afterUpdate (before: ClientState) event (next: ClientState) =
        let savedResponse =
            match event with
            | ClientEvent.Received(Galatea.Protocol.Notification.Query(_, id, data)) when before.pending.ContainsKey id ->
                Some(id, Ok data)
            | ClientEvent.Received(Galatea.Protocol.Notification.Problem problem) ->
                problem.id
                |> Option.filter before.pending.ContainsKey
                |> Option.map (fun id -> id, Error problem.text)
            | _ -> None

        let refreshSaved (panel: ClientPanel) =
            match savedResponse with
            | Some(id, Ok data) when panel.request = Some id ->
                { panel with
                    request = None
                    data = Some(data.Clone())
                    notice = None }
            | Some(id, Error text) when panel.request = Some id ->
                { panel with
                    request = None
                    notice = Some text }
            | _ -> panel

        let next =
            if savedResponse.IsSome then
                { next with
                    interaction =
                        { next.interaction with
                            panelHistory =
                                next.interaction.panelHistory
                                |> List.map (fun (owner, panel, focus) -> owner, refreshSaved panel, focus)
                            settingsHistory =
                                next.interaction.settingsHistory
                                |> List.map (fun (owner, panel, focus) -> owner, refreshSaved panel, focus)
                            panelReturn =
                                next.interaction.panelReturn
                                |> Option.map (fun (owner, panel, focus) -> owner, refreshSaved panel, focus)
                            settingsReturn =
                                next.interaction.settingsReturn
                                |> Option.map (fun (owner, panel, focus, prior) ->
                                    (owner,
                                     panel |> Option.map refreshSaved,
                                     focus,
                                     prior
                                     |> Option.map (fun (target, saved, savedFocus) ->
                                         target, refreshSaved saved, savedFocus))) } }
            else
                next

        let next =
            match event with
            | ClientEvent.Received(Galatea.Protocol.Notification.Query(_, id, data)) when
                ClientJson.field "hits" data |> Option.isSome
                ->
                let savedPanels =
                    [ yield! before.interaction.panelHistory |> List.map (fun (_, panel, _) -> panel)
                      yield! before.interaction.settingsHistory |> List.map (fun (_, panel, _) -> panel)
                      yield!
                          before.interaction.panelReturn
                          |> Option.map (fun (_, panel, _) -> panel)
                          |> Option.toList
                      match before.interaction.settingsReturn with
                      | Some(_, panel, _, prior) ->
                          yield! panel |> Option.toList
                          yield! prior |> Option.map (fun (_, saved, _) -> saved) |> Option.toList
                      | None -> () ]

                match before.pending.TryFind id with
                | Some pending when
                    pending.operation = "search"
                    && savedPanels |> List.exists (fun panel -> panel.request = Some id)
                    ->
                    match pending.request with
                    | Galatea.Protocol.Request.Execute(_, RequestOperation.Workspace _, payload) ->
                        let model =
                            next.panelModels.TryFind pending.target
                            |> Option.defaultValue TerminalPanelModel.empty

                        let updatedModel =
                            { model with
                                fileSearchResult = Some(ClientJson.text "query" payload, ClientJson.text "path" payload) }

                        { next with
                            panelModels = next.panelModels.Add(pending.target, updatedModel) }
                    | _ -> next
                | _ -> next
            | _ -> next

        let openingAttention =
            match event with
            | ClientEvent.Act ClientAction.OpenAttention -> not (ClientState.panelModel before).attentionOnly
            | _ -> false

        let event =
            match event with
            | ClientEvent.Act ClientAction.OpenAttention -> ClientEvent.Act(ClientAction.OpenPanel "sessions")
            | ClientEvent.Act(ClientAction.OpenCall _) -> ClientEvent.Act(ClientAction.OpenPanel "call")
            | _ -> event

        let restoreSaved (panel: ClientPanel) =
            { panel with
                request = panel.request |> Option.filter next.pending.ContainsKey }

        let returning =
            match event with
            | ClientEvent.Act ClientAction.ClosePanel ->
                next.interaction.panelReturn
                |> Option.filter (fun (owner, _, _) -> owner = next.selected)
                |> Option.map (fun (_, panel, focus) -> Some(restoreSaved panel), focus)
            | ClientEvent.Act ClientAction.CloseSettings ->
                next.interaction.settingsReturn
                |> Option.filter (fun (owner, _, _, _) -> owner = next.selected)
                |> Option.map (fun (_, panel, focus, _) -> panel |> Option.map restoreSaved, focus)
            | _ -> None

        let next =
            match returning with
            | Some(panel, _) ->
                let owner = next.selected + "\u0000" + (ClientState.conversation next).workdir
                let model = TerminalPanelModel.reconcile owner panel (ClientState.panelModel next)

                { next with
                    panel = panel
                    panelModels = next.panelModels.Add(next.selected, model) }
            | None -> next

        let next =
            let interaction = next.interaction

            let interaction =
                match event with
                | ClientEvent.Act ClientAction.OpenSettings when before.workView <> ClientWorkView.Settings ->
                    { interaction with
                        settingsReturn =
                            Some(before.selected, before.panel, origin before, before.interaction.panelReturn)
                        settingsHistory = interaction.panelHistory
                        panelReturn = None
                        panelHistory = [] }
                | ClientEvent.Act(ClientAction.OpenPanel name) when
                    before.panel.IsSome && (before.panel.Value.name <> name || openingAttention)
                    ->
                    { interaction with
                        panelReturn = Some(before.selected, before.panel.Value, origin before)
                        panelHistory = (interaction.panelReturn |> Option.toList) @ interaction.panelHistory }
                | ClientEvent.Act(ClientAction.VisitSession _) when before.panel.IsSome ->
                    { interaction with
                        panelReturn = Some(before.selected, before.panel.Value, origin before)
                        panelHistory =
                            (before.interaction.panelReturn |> Option.toList)
                            @ before.interaction.panelHistory }
                | ClientEvent.Act ClientAction.ClosePanel ->
                    { interaction with
                        panelReturn = interaction.panelHistory |> List.tryHead
                        panelHistory = interaction.panelHistory |> List.skip (min 1 interaction.panelHistory.Length) }
                | ClientEvent.Act ClientAction.CloseSettings ->
                    { interaction with
                        settingsReturn = None
                        panelReturn = interaction.settingsReturn |> Option.bind (fun (_, _, _, prior) -> prior)
                        panelHistory = interaction.settingsHistory
                        settingsHistory = [] }
                | ClientEvent.Act ClientAction.ShowConversation
                | ClientEvent.Act(ClientAction.NewSession _)
                | ClientEvent.Act(ClientAction.SelectSession _) ->
                    { interaction with
                        panelReturn = None
                        settingsReturn = None
                        panelHistory = []
                        settingsHistory = []
                        panelOrigin = None }
                | ClientEvent.Act(ClientAction.OpenEvidence _) ->
                    { interaction with
                        searchReturn =
                            before.panel
                            |> Option.map (fun panel ->
                                let reader =
                                    before.interaction.readers.TryFind before.selected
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
            | ClientEvent.Act ClientAction.ClosePanel, Some panel when panel.name = "sessions" ->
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
                next |> clearOrigin |> region "conversation"
            elif returning.IsSome then
                requestFocus (snd returning.Value) next
            elif before.selected <> next.selected || oldReader.shellMode <> newReader.shellMode then
                next |> clearOrigin |> region (if newPanel.IsSome then "panel" else "composer")
            elif before.workView <> next.workView then
                next
                |> clearOrigin
                |> region (
                    if next.workView = ClientWorkView.Settings then
                        "settings"
                    else
                        "conversation"
                )
            elif
                newReader.readerVisible
                && (revealWorkspace
                    || not oldReader.readerVisible
                    || oldReader.reader <> newReader.reader
                       && newReader.reader |> Option.exists (fun value -> value.request.IsSome))
            then
                next |> readingRegion "reader" |> clearOrigin |> region "reader"
            elif oldReader.readerVisible && not newReader.readerVisible then
                next |> readingRegion "conversation" |> clearOrigin |> region "conversation"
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

                    if name = "reference" then
                        region "composer" next
                    elif TerminalLayout.isBrowser name then
                        next.interaction.browserFocus.TryFind(next.selected, name)
                        |> Option.map (fun focus -> requestFocus focus next)
                        |> Option.defaultWith (fun () -> region "panel" next)
                    else
                        next |> region "panel"
                | None ->
                    let focus =
                        next.interaction.panelOrigin
                        |> Option.defaultValue { key = None; region = "composer" }

                    next |> clearOrigin |> requestFocus focus
            else
                next

        if
            before.selected <> result.selected
            || oldPanel <> newPanel
            || returningFromAttention
        then
            restoreBrowserScroll result
        else
            result

    /// Resolve an unavailable key within its region, then return to the composer.
    let fallback (state: ClientState) region (targets: FocusTarget list) =
        let firstIn name =
            targets
            |> List.tryFind (fun target -> target.Region = name && (name <> "composer" || target.IsEditor))

        let preferredPanelEditor =
            state.panel
            |> Option.exists (fun panel ->
                List.contains panel.name [ "search"; "reference"; "files"; "setup"; "goal"; "budget" ])

        (if region = "panel" && preferredPanelEditor then
             targets
             |> List.tryFind (fun target -> target.Region = "panel" && target.IsEditor)
         else
             None)
        |> Option.orElseWith (fun () -> firstIn region)
        |> Option.orElseWith (fun () -> firstIn "composer")
