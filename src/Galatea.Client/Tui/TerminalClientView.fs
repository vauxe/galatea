namespace Galatea.Tui

open System
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

module internal TerminalClientView =
    [<NoEquality; NoComparison>]
    type FrameInputs =
        {
            columns: int
            lines: int
            palette: TerminalPalette
            terminalLink: string option
            pulse: int
            dispatch: ClientAction -> unit

            nextCompanionDisplay: CellDisplay -> CellDisplay
            nextCompanionCharacter: string option
            renderAvatar: (int -> int -> AvatarInteraction -> (Element * Element option) option) option
        }

    let private frost (palette: TerminalPalette) (preferences: ClientPreferences) child =
        if preferences.backdropDim = 0 then
            child
        else
            Ui.frostedScrim palette.Scrim (float preferences.backdropDim / 100.) child

    let private bindAction = TerminalKeys.bindAction

    let private workPane effectiveWorkRows dockedGateRows conversationRows scrim dockedGate drawer conversationView =
        match dockedGate with
        | Some panel ->
            Ui.vertical
                [
                    if effectiveWorkRows > dockedGateRows then
                        yield conversationView |> Ui.fill
                    yield panel |> Ui.key "compact.dock" |> Ui.fixedHeight dockedGateRows |> scrim
                ]
            |> Ui.fill
        | _ ->
            match drawer with
            | Some(_, panel, rows) ->
                Ui.vertical
                    [
                        if conversationRows > 0 then
                            yield conversationView |> Ui.fill
                        yield panel |> Ui.key "inspector.sheet" |> Ui.fixedHeight rows |> scrim
                    ]
                |> Ui.fill
            | None -> conversationView

    let private overlays
        (inputs: FrameInputs)
        (snapshot: ClientSnapshot)
        columns
        lines
        (layout: TerminalLayout)
        cardSurface
        scrim
        screen
        =
        let tooSmall =
            columns < (if ClientState.shellMode snapshot then 28 else 20)
            || lines < layout.minimumRows

        if tooSmall then
            [ Ui.layer (Ui.wrapped "Resize terminal to continue." |> Ui.fill) ]
        else
            [
                yield Ui.layer screen
                if snapshot.interaction.omniPalette.IsNone then
                    yield!
                        ComposerTray.overlays
                            inputs.palette
                            layout
                            columns
                            lines
                            cardSurface
                            scrim
                            snapshot
                            inputs.dispatch
                elif lines >= 6 then
                    yield!
                        OmniPalette.overlay inputs.palette cardSurface inputs.dispatch columns lines snapshot
                        |> Option.toList
            ]

    let private agentLayers (inputs: FrameInputs) (snapshot: ClientSnapshot) columns lines backdropActive =
        let dispatch = inputs.dispatch
        let reader = snapshot.interaction.reader (snapshot.readerKey)
        let layout = Composer.layout columns lines snapshot

        let scrim child =
            if backdropActive then
                frost inputs.palette snapshot.preferences child
            else
                child

        let cardSurface = if backdropActive then Some scrim else None

        let effectiveWorkRows = max 1 layout.workRows

        let dockedGateLimit =
            if effectiveWorkRows >= 12 then
                max 7 (effectiveWorkRows * 45 / 100)
            else
                effectiveWorkRows

        let visiblePanel = ComposerTray.visiblePanel snapshot

        let bottomSheetPanel =
            match visiblePanel with
            | Some panel when TerminalLayout.isBottomSheet panel.state -> Some panel
            | _ -> None

        let drawerWidth = columns
        let drawerLimit = TerminalLayout.sheetHeight lines

        let panelWidget (panel: ClientPanel) =
            let width =
                match TerminalLayout.panelSurface panel.state with
                | PanelSurface.Dock _ -> columns
                | PanelSurface.Sheet -> drawerWidth

            let height =
                match TerminalLayout.panelSurface panel.state with
                | PanelSurface.Dock(Some limit) -> min limit effectiveWorkRows
                | PanelSurface.Dock None -> dockedGateLimit
                | PanelSurface.Sheet -> drawerLimit

            PanelView.prepare dispatch inputs.palette inputs.terminalLink snapshot panel width height

        let preparedPanel = visiblePanel |> Option.map panelWidget
        let panelWidget (_panel: ClientPanel) = preparedPanel.Value.element

        let dockedGate =
            match visiblePanel with
            | Some panel when TerminalLayout.isDockedGate panel.state -> Some(panelWidget panel)
            | _ -> None

        let dockedGateRows =
            dockedGate
            |> Option.map (fun panel -> UiMeasure.height panel columns)
            |> Option.defaultValue 0

        let drawer =
            bottomSheetPanel
            |> Option.map (fun panel ->
                let content = panelWidget panel

                let rows = drawerLimit

                panel, content, rows)

        let conversationRows =
            drawer
            |> Option.map (fun (_, _, rows) -> max 0 (lines - rows))
            |> Option.defaultValue effectiveWorkRows

        let conversationView =
            TranscriptPane.render
                inputs.palette
                dispatch
                inputs.pulse
                backdropActive
                snapshot
                columns
                conversationRows
                scrim

        let content =
            workPane effectiveWorkRows dockedGateRows conversationRows scrim dockedGate drawer conversationView

        let screen =
            BottomChrome.render
                inputs.palette
                columns
                layout
                snapshot
                reader
                inputs.pulse
                content
                (Composer.widget backdropActive (TranscriptPane.canEmptyBack snapshot) inputs.palette dispatch snapshot)
                (if layout.shortcutRows > 0 then
                     Some(ComposerTray.shortcutView inputs.palette columns layout.shortcutRows snapshot dispatch)
                 else
                     None)
                (if backdropActive then Some scrim else None)
                dispatch

        overlays inputs snapshot columns lines layout cardSurface scrim screen,
        (preparedPanel |> Option.map _.readers |> Option.defaultValue Map.empty)

    let prepare (inputs: FrameInputs) (snapshot: ClientSnapshot) =
        let dispatch = inputs.dispatch
        let columns, lines = max 1 inputs.columns, max 1 inputs.lines

        let backdrop =
            Stage.backdrop
                columns
                lines
                inputs.renderAvatar
                snapshot.stageDisplay
                snapshot.interaction.avatar
                (frost inputs.palette snapshot.preferences)

        let inputs =
            if backdrop.IsSome then
                { inputs with
                    palette = TerminalTheme.overBackdrop inputs.palette
                }
            else
                inputs

        let toggleUi () =
            dispatch (ClientAction.Avatar AvatarAction.ToggleUiOverlay)

        let escape () = dispatch ClientAction.Escape

        let layers, readers =
            if Stage.hidden snapshot then
                [], Map.empty
            else
                agentLayers inputs snapshot columns lines backdrop.IsSome

        let element =
            match snapshot.interaction.avatar with
            | Some { uiHidden = true } ->
                Stage.render
                    inputs.palette
                    dispatch
                    inputs.nextCompanionDisplay
                    inputs.nextCompanionCharacter
                    columns
                    lines
                    backdrop
                    (frost inputs.palette snapshot.preferences)
                    snapshot.stageDisplay
                    snapshot
            | _ ->
                Ui.layers
                    [
                        match backdrop with
                        | Some(character, _) -> yield character
                        | None -> ()
                        yield! layers

                        match backdrop with
                        | Some(_, Some diagnostics) -> yield Ui.layer (Ui.pointerTransparent diagnostics)
                        | _ -> ()
                    ]
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureNavigation bindings

                    if backdrop.IsSome then
                        bindAction bindings KeyActionId.ToggleUiOverlay toggleUi
                        TerminalKeys.bindOptionV bindings toggleUi

                    TranscriptPane.bindNavigation dispatch snapshot bindings

                    bindAction bindings KeyActionId.OpenModelPicker (fun () -> dispatch ClientAction.OpenModelSettings)
                    bindAction bindings KeyActionId.OmniPalette (fun () -> dispatch ClientAction.ToggleOmniPalette)
                    bindAction bindings KeyActionId.PanelDismiss escape

                    bindAction bindings KeyActionId.ComposerInterrupt (fun () ->
                        dispatch ClientAction.DismissOrInterrupt))

        {
            element = TerminalTheme.canvas backdrop.IsSome inputs.palette element
            readers = readers
        }

    let render inputs snapshot = (prepare inputs snapshot).element
