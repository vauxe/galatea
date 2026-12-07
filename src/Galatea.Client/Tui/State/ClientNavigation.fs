namespace Galatea.Tui

open Galatea.Protocol
open Galatea.Terminal

/// Pure focus policy. UiApp resolves the requested key or region against the next frame.
module ClientNavigation =
    let private regionStart region (targets: FocusTarget list) =
        targets |> List.tryFind (FocusTarget.isRegionStart region)

    let resolveFocus (state: ClientSnapshot) (origin: ClientFocus) (targets: FocusTarget list) =
        targets
        |> List.tryFind (fun target -> FocusTarget.inRegion origin.region target && Some target.Key = origin.key)
        |> Option.orElseWith (fun () ->
            if origin.region = FocusRegion.Panel then
                state.panel |> Option.bind (fun panel -> PanelFocus.resolve state panel targets)
            else
                None)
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
                            FocusedBounds = { Rect.Empty with X = -1; Y = -1 }
                        }
                }
        }

    let private requestFocus = setFocus false

    let private region name state =
        requestFocus { key = None; region = name } state

    let private clearOrigin state =
        { state with
            interaction =
                { state.interaction with
                    focusReturns =
                        { state.interaction.focusReturns with
                            surface = None
                        }
                }
        }

    let private panelFocus key =
        requestFocus
            {
                key = Some key
                region = FocusRegion.Panel
            }

    let private focusOpenedPanel (state: ClientSnapshot) =
        match state.panel |> Option.bind (PanelFocus.initial state) with
        | Some key -> panelFocus key state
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

        let newPanel = next.panel |> Option.map _.name

        let result =
            match next.interaction.focusIntent with
            | FocusIntent.PanelOpened -> focusOpenedPanel next
            | FocusIntent.Return(focus, preserve) -> setFocus preserve focus next
            | FocusIntent.Composer -> next |> clearOrigin |> region FocusRegion.Composer
            | FocusIntent.ComposerMode ->
                next
                |> clearOrigin
                |> region (
                    match newPanel with
                    | Some _ -> FocusRegion.Panel
                    | _ -> FocusRegion.Composer
                )
            | FocusIntent.OmniOpened ->
                requestFocus
                    {
                        key = Some OmniControl.Editor.key
                        region = FocusRegion.Omni
                    }
                    next
            | FocusIntent.OmniClosed ->
                let focus =
                    before.interaction.focusReturns.omni
                    |> Option.defaultValue
                        {
                            key = None
                            region = FocusRegion.Composer
                        }

                requestFocus
                    focus
                    { next with
                        interaction =
                            { next.interaction with
                                focusReturns =
                                    { next.interaction.focusReturns with
                                        omni = None
                                    }
                            }
                    }
            | FocusIntent.Unchanged -> next

        let result =
            match event with
            | ClientEvent.Act(ClientAction.RevealSearchResult _) ->
                result |> clearOrigin |> region FocusRegion.Conversation
            | _ -> result

        let result, stageFocus, hidden = Stage.reconcileFocus before next result

        let result =
            match rawAction with
            | _ when hidden ->
                stageFocus
                |> Option.map (fun focus -> setFocus true focus result)
                |> Option.defaultValue result
            | Some(ClientAction.FocusRegion target) -> region target result
            | _ when stageFocus.IsSome -> setFocus true stageFocus.Value result
            | _ when jumpsToLatest && ClientState.composerClear before ->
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

        { result with
            interaction =
                { result.interaction with
                    focusIntent = FocusIntent.Unchanged
                }
        }

    /// Resolve an unavailable key within its region, then return to the composer.
    let fallback (state: ClientSnapshot) region (targets: FocusTarget list) =
        let region = FocusRegion.ofKey region

        let declared =
            if region = FocusRegion.Panel then
                state.panel |> Option.bind (fun panel -> PanelFocus.resolve state panel targets)
            else
                None

        declared
        |> Option.orElseWith (fun () -> regionStart region targets)
        |> Option.orElseWith (fun () -> regionStart FocusRegion.Composer targets)
