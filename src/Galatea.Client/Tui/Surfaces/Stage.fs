namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Terminal

module internal Stage =
    let private safe = OmniPalette.safe
    let private bindAction = TerminalKeys.bindAction

    let hidden (state: ClientSnapshot) =
        state.interaction.avatar |> Option.exists _.uiHidden

    /// The logical stage captures input even when the backdrop renderer has no frame.
    let route event state =
        if not (hidden state) then
            Some event
        else
            match event with
            | ClientEvent.Act ClientAction.Escape ->
                Some(ClientEvent.Act(ClientAction.Avatar(AvatarAction.SetUiHidden false)))
            | ClientEvent.Act(ClientAction.Avatar _ | ClientAction.PanAvatar _ | ClientAction.EditStagePreferences _ | ClientAction.AvatarNotice _ | ClientAction.RetryFrameCopy | ClientAction.Notice _ | ClientAction.Progress _ | ClientAction.SetExiting _ | ClientAction.RefreshGitBranch | ClientAction.RefreshSelectedSessionMetadata) ->
                Some event
            | ClientEvent.Act _ -> None
            | _ -> Some event

    let reconcile (state: ClientSnapshot) =
        let available =
            state.preferences.avatar.IsSome || (DirectorInput.resolveCompanion state).IsSome

        match state.interaction.avatar, available with
        | None, true ->
            { state with
                interaction =
                    { state.interaction with
                        avatar = Some AvatarInteraction.initial
                    }
            }
        | Some avatar, false when not avatar.uiHidden ->
            { state with
                interaction = { state.interaction with avatar = None }
            }
        | _ -> state

    let update action (state: ClientSnapshot) =
        match action with
        | ClientAction.Avatar action ->
            let avatar =
                state.interaction.avatar |> Option.map (AvatarInteraction.update action)

            let hidden = avatar |> Option.exists _.uiHidden

            let intent =
                if hidden <> (state.interaction.avatar |> Option.exists _.uiHidden) then
                    FocusIntent.StageVisibility hidden
                else
                    state.interaction.focusIntent

            { state with
                interaction =
                    { state.interaction with
                        avatar = avatar
                        focusIntent = intent
                    }
            },
            []
        | ClientAction.PanAvatar(width, height, dx, dy) ->
            state,
            [
                if state.interaction.avatar.IsSome then
                    ClientEffect.PanAvatar(width, height, dx, dy)
            ]
        | _ -> state, []

    let reconcileFocus (before: ClientSnapshot) (next: ClientSnapshot) (result: ClientSnapshot) =
        let effectiveOrigin =
            FocusReturns.omni before.interaction.focusReturns
            |> Option.defaultValue before.focusOrigin

        let wasHidden = hidden before
        let isHidden = hidden next

        let rememberOverlayFocus focus (snapshot: ClientSnapshot) =
            { snapshot with
                interaction =
                    { snapshot.interaction with
                        focusReturns = FocusReturns.setAvatarOverlay focus snapshot.interaction.focusReturns
                    }
            }

        let next, focus =
            match isHidden, wasHidden with
            | true, false ->
                let focus =
                    if next.interaction.omniPalette.IsNone then
                        effectiveOrigin
                    else
                        before.focusOrigin

                rememberOverlayFocus (Some focus) result,
                Some
                    {
                        key = None
                        region = FocusRegion.Avatar
                    }
            | true, true ->
                if result.focusOrigin.region = FocusRegion.Avatar then
                    result, None
                else
                    rememberOverlayFocus (Some(result.focusOrigin)) result,
                    Some
                        {
                            key = None
                            region = FocusRegion.Avatar
                        }
            | false, true ->
                let result = rememberOverlayFocus None result

                if before.interaction.omniPalette.IsSome = next.interaction.omniPalette.IsSome then
                    result,
                    Some(
                        FocusReturns.avatarOverlay before.interaction.focusReturns
                        |> Option.defaultValue
                            {
                                key = None
                                region = FocusRegion.Composer
                            }
                    )
                else
                    result, None
            | false, false -> result, None

        next, focus, isHidden


    let private avatarSubtitle snapshot (reader: TranscriptState) =
        let latestAssistantLine () =
            reader.Entries
            |> List.tryFindBack (fun entry ->
                entry.kind = TranscriptKind.AssistantMessage
                && not (String.IsNullOrWhiteSpace entry.text))
            |> Option.bind (fun entry ->
                let text = entry.text
                let mutable finish = text.Length

                while finish > 0 && Char.IsWhiteSpace text[finish - 1] do
                    finish <- finish - 1

                if finish = 0 then
                    None
                else
                    let start = text.LastIndexOf('\n', finish - 1) + 1
                    Some(text.AsSpan(start, finish - start).TrimStart().ToString()))

        match ClientChrome.activity snapshot with
        | Some activity ->
            match latestAssistantLine () with
            | Some line when
                reader.Entries
                |> List.tryLast
                |> Option.exists (fun e -> e.kind = TranscriptKind.AssistantMessage && e.state = ItemState.Streaming)
                ->
                Some(safe line, true)
            | _ -> Some(safe activity.description, false)
        | None -> latestAssistantLine () |> Option.map (fun line -> safe line, true)

    let private stageDisplayAction nextDisplay stage =
        match stage with
        | StageDisplay.Pmx _ -> StagePreferenceEdit.CyclePmxDisplay
        | StageDisplay.Companion mode -> StagePreferenceEdit.SetCompanionDisplay(nextDisplay mode)
        |> ClientAction.EditStagePreferences

    let private avatarHint
        (palette: TerminalPalette)
        dispatch
        nextDisplay
        columns
        backdropAvailable
        stage
        nextCharacter
        (snapshot: ClientSnapshot)
        =
        let avatar action = ClientAction.Avatar action

        let restore =
            ClientChrome.clickChip palette.Accent "stage.restore" "Esc show UI" (fun () ->
                dispatch (avatar (AvatarAction.SetUiHidden false)))

        let control key label action =
            ClientChrome.clickChip palette.Muted ("stage." + key) label (fun () -> dispatch action)

        let pad chip =
            chip |> Ui.pad 1 0 0 0 |> Ui.fixedWidth (UiMeasure.width chip + 1)

        let critical =
            if not snapshot.connected then
                Some("Offline", palette.Attention)
            elif ClientChrome.waitingForInput snapshot then
                Some("Waiting for your input", palette.Attention)
            else
                snapshot.feedback.current
                |> Option.bind snapshot.feedback.conditions.TryFind
                |> Option.filter (fun condition -> not condition.dismissed)
                |> Option.map (fun condition -> safe condition.text, palette.Error)

        let statusNotice =
            critical
            |> Option.orElseWith (fun () ->
                snapshot.preferencesPending |> Option.map (fun _ -> "Saving…", palette.Muted))
            |> Option.orElseWith (fun () ->
                match snapshot.feedback.progress with
                | Some {
                           severity = NoticeSeverity.Confirmation _
                           text = text
                       } -> Some(safe text, palette.Accent)
                | _ -> None)

        let notice =
            statusNotice
            |> Option.orElseWith (fun () ->
                if backdropAvailable then
                    avatarSubtitle snapshot (snapshot.interaction.reader snapshot.readerKey)
                    |> Option.map (fun (text, reply) -> text, (if reply then palette.Foreground else palette.Muted))
                else
                    Some(
                        safe (defaultArg snapshot.notice "Stage unavailable at this size or with the current assets."),
                        palette.Attention
                    ))

        let retryChip =
            ClientChrome.frameCopyRetry palette snapshot dispatch |> Option.map pad

        let nextChip =
            nextCharacter
            |> Option.map (fun action -> control "next" ClientKeys.companionNextHint action |> pad)

        let recoveryControls =
            [
                yield! Option.toList retryChip
                if not backdropAvailable then
                    yield! Option.toList nextChip
            ]

        let controls =
            [
                control "display" ClientKeys.avatarDisplayHint (stageDisplayAction nextDisplay stage)
                control
                    "color"
                    ClientKeys.stageColorHint
                    (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor)
                match stage with
                | StageDisplay.Pmx _ ->
                    control "view" "Tab view" (avatar AvatarAction.CycleComposition)
                    control "reset" "r reset" (avatar AvatarAction.ResetCamera)
                | StageDisplay.Companion _ -> ()
            ]
            |> List.map pad

        let available =
            columns - UiMeasure.width restore - List.sumBy UiMeasure.width recoveryControls

        let noticeWidth =
            let minimum = min 18 (max 0 available)

            match statusNotice, nextCharacter with
            | Some(message, _), _ when critical.IsSome -> min available (TextWidth.measure (" · " + message))
            | Some(message, _), Some _ ->
                let remaining = available - List.sumBy UiMeasure.width controls
                max minimum (min remaining (TextWidth.measure (" · " + message)))
            | Some _, _ -> minimum
            | None, _ when not backdropAvailable -> minimum
            | None, _ -> 0

        let controls =
            [
                yield! controls
                if backdropAvailable then
                    yield! Option.toList nextChip
            ]

        Ui.horizontal
            [
                yield restore
                yield! recoveryControls
                yield! ClientChrome.fitRow (available - noticeWidth) controls
                for message, color in Option.toList notice do
                    yield
                        Ui.spans Ellipsis [ [ Ui.span (" · " + message) (TerminalTheme.foreground color) ] ]
                        |> Ui.fillWidth
            ]
        |> Ui.fixedHeight 1

    let backdrop columns lines render stage avatar frost =
        match render, avatar with
        | Some render, Some avatar when
            (match stage with
             | StageDisplay.Pmx _ -> TerminalLayout.pmxBackdropActive columns lines
             | StageDisplay.Companion _ -> CompanionRenderer.shouldRender columns lines)
            ->
            render columns lines avatar
            |> Option.map (fun (character, diagnostics) ->
                Ui.backdrop character, diagnostics |> Option.map (frost >> Ui.placed 2 1))
        | _ -> None

    let render palette dispatch nextDisplay nextCompanionCharacter columns lines backdrop frost stage snapshot =
        let nextCharacter =
            match stage with
            | StageDisplay.Companion _ ->
                nextCompanionCharacter
                |> Option.map (StagePreferenceEdit.SetCompanionCharacter >> ClientAction.EditStagePreferences)
            | StageDisplay.Pmx _ -> None

        Ui.layers
            [
                match backdrop with
                | Some(character, _) -> yield character
                | None ->
                    yield
                        Ui.empty
                        |> Ui.focusable
                        |> Ui.inRegion FocusRegion.Avatar
                        |> Ui.key AvatarControl.Stage.key
                        |> Ui.fill
                        |> Ui.backdrop
                yield
                    avatarHint palette dispatch nextDisplay columns backdrop.IsSome stage nextCharacter snapshot
                    |> Ui.fixedWidth columns
                    |> frost
                    |> Ui.placed 0 (lines - 1)
                    |> Ui.layer
            ]
        |> Ui.bind (fun bindings ->
            let toggle () =
                dispatch (ClientAction.Avatar AvatarAction.ToggleUiOverlay)

            bindAction bindings KeyActionId.ToggleUiOverlay toggle
            TerminalKeys.bindOptionV bindings toggle

            bindAction bindings KeyActionId.PanelDismiss (fun () -> dispatch ClientAction.Escape)

            nextCharacter
            |> Option.iter (fun action ->
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Tab) (fun () -> dispatch action))

            if backdrop.IsNone then
                let reset =
                    match stage with
                    | StageDisplay.Pmx _ ->
                        AvatarView.ConfigureCameraKeys(bindings, ClientAction.Avatar >> dispatch)
                        Some(fun () -> dispatch (ClientAction.Avatar AvatarAction.ResetCamera))
                    | StageDisplay.Companion _ -> None

                TerminalKeys.configureStage
                    bindings
                    (fun () -> dispatch (stageDisplayAction nextDisplay stage))
                    (fun () -> dispatch (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor))
                    reset)
