namespace Galatea.Tui

open Galatea.Terminal

module private CommandResults =
    let category =
        function
        | ClientAction.SelectSession _ -> "Session"
        | ClientAction.SetBinding _
        | ClientAction.OpenModelSettings -> "Model"
        | ClientAction.OpenAvatarSettings _
        | ClientAction.Avatar _ -> "Avatar"
        | ClientAction.RestoreRecovered _
        | ClientAction.CopyRecovered _
        | ClientAction.RetryPending _
        | ClientAction.Reconnect -> "Recovery"
        | (ClientAction.OpenPanel PanelKind.Workspace | ClientAction.OpenWorkspaceRooms | ClientAction.OpenWorkspaceSessions) ->
            "Workspace"
        | ClientAction.OpenPanel PanelKind.Profiles -> "Profile"
        | _ -> "Command"

    let canvas (palette: TerminalPalette) slash width rows completion onAccept onMove =
        let matches = CommandCompletion.matches completion |> List.toArray
        let selected = CommandCompletion.index completion
        let first = max 0 (selected - rows + 1)

        let nameWidth =
            matches
            |> Array.fold (fun n choice -> max n (TextWidth.measure choice.name + (if slash then 3 else 2))) 2
            |> min (width * 2 / 5)

        Ui.canvas
            { Measure = fun _ -> rows
              Focusable = false
              Draw =
                fun painter ->
                    painter.FillAll Style.Default

                    for y in 0 .. rows - 1 do
                        let index = first + y

                        if matches.Length = 0 && y = 0 then
                            painter.Write(0, y, "  No matching commands", TerminalTheme.foreground palette.Muted)
                            |> ignore
                        elif index < matches.Length then
                            let choice = matches[index]
                            let active = index = selected

                            let textStyle =
                                TerminalTheme.foreground palette.Foreground
                                |> Style.withAttributes (if active then TextAttributes.Bold else TextAttributes.None)

                            painter.Write(
                                0,
                                y,
                                (if active then "❯ " else "  "),
                                TerminalTheme.foreground palette.Accent
                            )
                            |> ignore

                            let name = (if slash then "/" else "") + choice.name

                            painter.Write(2, y, ClientChrome.abbreviate (max 0 (nameWidth - 2)) name, textStyle)
                            |> ignore

                            let badge = if slash then "" else category choice.action
                            let badgeWidth = if badge = "" then 0 else TextWidth.measure badge + 2
                            let description = defaultArg choice.disabledReason choice.description

                            painter.Write(
                                nameWidth + 2,
                                y,
                                ClientChrome.abbreviate (max 0 (width - nameWidth - 2 - badgeWidth)) description,
                                TerminalTheme.foreground palette.Muted
                            )
                            |> ignore

                            if badge <> "" then
                                painter.Write(
                                    width - TextWidth.measure badge,
                                    y,
                                    badge,
                                    TerminalTheme.foreground palette.Muted
                                )
                                |> ignore }
        |> Ui.fixedHeight rows
        |> Ui.key (if slash then "slash:results" else "omni:results")
        |> Ui.pointerRows
            [ for index = first to min (matches.Length - 1) (first + rows - 1) do
                  let choice = matches[index]
                  yield Some(sprintf "%s %A" choice.name choice.action) ]
        |> Ui.bind (fun bindings ->
            bindings.Click <-
                Some(fun args ->
                    let index = first + args.LocalRow

                    if args.LocalRow >= 0 && args.LocalRow < rows && index < matches.Length then
                        onAccept matches[index].action)

            bindings.Wheel <- Some(fun delta _ -> onMove (if delta < 0 then -1 else 1)))

module internal InlineTray =
    let history (palette: TerminalPalette) surface columns available snapshot dispatch =
        let prompts = ClientState.promptHistory snapshot
        let selected = ClientState.selectedPrompt snapshot prompts
        let rows = max 1 (min available (min 6 prompts.Length))
        let first = max 0 (selected - rows + 1)
        let width = max 1 (min columns 88)

        Ui.canvas
            { Measure = fun _ -> rows
              Focusable = false
              Draw =
                fun painter ->
                    painter.FillAll Style.Default

                    if prompts.Length = 0 then
                        painter.Write(2, 0, "No matching prompts.", TerminalTheme.foreground palette.Muted)
                        |> ignore
                    else
                        for y = 0 to rows - 1 do
                            let index = first + y

                            if index < prompts.Length then
                                painter.Write(
                                    0,
                                    y,
                                    (if index = selected then "❯ " else "  "),
                                    TerminalTheme.foreground palette.Accent
                                )
                                |> ignore

                                painter.Write(
                                    2,
                                    y,
                                    ClientChrome.singleLine prompts[index] |> ClientChrome.abbreviate (width - 2),
                                    TerminalTheme.foreground palette.Foreground
                                    |> Style.withAttributes (
                                        if index = selected then
                                            TextAttributes.Bold
                                        else
                                            TextAttributes.None
                                    )
                                )
                                |> ignore }
        |> Ui.fixedHeight rows
        |> Ui.key "history.tray"
        |> Ui.pointerRows
            [ for index = first to min (prompts.Length - 1) (first + rows - 1) do
                  Some prompts[index] ]
        |> Ui.bind (fun bindings ->
            bindings.Click <-
                Some(fun args ->
                    let index = first + args.LocalRow

                    if args.LocalRow >= 0 && args.LocalRow < rows && index < prompts.Length then
                        dispatch (ClientAction.UsePromptHistory(Some prompts[index])))

            bindings.Wheel <-
                Some(fun delta _ -> dispatch (ClientAction.MovePromptSearch(if delta < 0 then -1 else 1))))
        |> Ui.fixedWidth width
        |> defaultArg surface id
        |> Ui.placed 0 (max 0 (available - rows))

    let render (palette: TerminalPalette) surface columns available top completion onAccept onMove =
        let width = max 1 (min columns 88)

        let rows =
            max 1 (min available (min 8 (max 1 (CommandCompletion.matches completion).Length)))

        CommandResults.canvas palette true width rows completion onAccept onMove
        |> Ui.key "slash.tray"
        |> Ui.fixedWidth width
        |> defaultArg surface id
        |> Ui.placed 0 (max 0 (top - rows))

module internal OmniModal =
    let render (palette: TerminalPalette) surface dispatch (columns, lines) editor retry completion onAccept onMove =
        let width = max 1 (min (columns - 2) 88)
        let innerWidth = max 1 (width - 4)

        let rows =
            max 1 (min (lines - 7) (min 10 (max 1 (CommandCompletion.matches completion).Length)))

        let height = rows + 5
        let setEditor = ClientAction.SetOmniEditor >> dispatch

        let header =
            Ui.editor
                { Editor = editor
                  OnChange = setEditor
                  Prompt = "◇ "
                  PromptStyle =
                    TerminalTheme.foreground palette.Accent
                    |> Style.withAttributes TextAttributes.Bold
                  ShowPlaceholderWhenFocused = false
                  Placeholder = "Search…"
                  Wrap = false
                  Multiline = false
                  MinimumRows = 1
                  MaximumRows = 1 }
            |> Ui.key OmniControl.Editor.key
            |> Ui.inRegion FocusRegion.Omni
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureEditing
                    editor
                    setEditor
                    (fun () -> dispatch ClientAction.CloseOmniPalette)
                    ignore
                    (fun () -> dispatch ClientAction.CloseOmniPalette)
                    bindings

                TerminalKeys.configurePointerCopy (ClientAction.Copy >> dispatch) bindings
                TerminalKeys.configureEditorAccept (fun () -> dispatch (ClientAction.AcceptOmni None)) bindings
                bindings.Bind(KeyPress.Of Key.Up, fun () -> onMove -1)
                bindings.Bind(KeyPress.Of Key.Down, fun () -> onMove 1)

                TerminalKeys.bindAction bindings KeyActionId.OmniPalette (fun () ->
                    dispatch ClientAction.CloseOmniPalette))

        Ui.vertical
            [ header
              Ui.spans
                  Clip
                  [ [ Ui.decoration (String.replicate innerWidth "─") (TerminalTheme.foreground palette.Hairline) ] ]
              |> Ui.fixedHeight 1
              CommandResults.canvas palette false innerWidth rows completion onAccept onMove
              Ui.horizontal
                  [ Ui.spans Clip [ [ Ui.span "Enter run · Esc close" (TerminalTheme.foreground palette.Muted) ] ]
                    |> Ui.fillWidth
                    if editor.HasSelection then
                        PanelControls.renderHintButton palette "omni:copy-selection" "Copy selection" (fun () ->
                            dispatch (ClientAction.Copy editor.SelectedText))
                    yield! Option.toList retry ]
              |> Ui.fixedHeight 1 ]
        |> Ui.pad 1 1 0 0
        |> Ui.border
            { Style = TerminalTheme.foreground palette.Hairline
              FocusedStyle = None
              Title = "" }
        |> Ui.paint Style.Default
        |> Ui.key OmniControl.Card.key
        |> Ui.fixedWidth width
        |> Ui.fixedHeight height
        |> defaultArg surface id
        |> Ui.placed (max 0 ((columns - width) / 2)) (max 0 ((lines - height) / 2))
