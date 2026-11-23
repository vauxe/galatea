namespace Galatea.Tui

open Galatea.Terminal

module internal CommandCard =
    let render
        (palette: TerminalPalette)
        (surface: (Element -> Element) option)
        dispatch
        (boundCols, boundLines)
        topForHeight
        (paletteEditorOpt: TextEditor option)
        (activeCompletion: CommandCompletion<ClientAction>)
        (onAccept: ClientAction -> unit)
        (onMove: int -> unit)
        =
        let isRootModal = paletteEditorOpt.IsSome
        let matches = CommandCompletion.matches activeCompletion
        let count = List.length matches
        let selectedIndex = CommandCompletion.index activeCompletion
        let compactSlash = not isRootModal && boundLines < 5
        let cardWidth = min (boundCols - 2) 88
        let innerWidth = cardWidth - (if compactSlash then 2 else 4)

        let commandName (choice: CommandSuggestion<ClientAction>) =
            if isRootModal then choice.name else "/" + choice.name

        let nameWidth =
            matches
            |> List.fold (fun width choice -> max width (TextWidth.measure (commandName choice) + 2)) 2
            |> min (innerWidth * 2 / 5)

        let chromeRows =
            if isRootModal then 5
            elif compactSlash then 0
            else 4

        let margin = if isRootModal then 2 else 0
        let listRows = max 1 (min (boundLines - chromeRows - margin) (min 10 count))
        let height = listRows + chromeRows
        let first = max 0 (selectedIndex - listRows + 1)

        let left = max 0 ((boundCols - cardWidth) / 2)

        let top = topForHeight height

        let drawResults (painter: Painter) =
            for y = 0 to painter.Height - 1 do
                let index = first + y
                let selected = index = selectedIndex && count > 0

                let fg =
                    if selected then
                        if palette.Accent <> Color.Default then
                            palette.Accent
                        else
                            palette.SelectedText
                    else
                        palette.Foreground

                let style =
                    { Style.Default with
                        Foreground = fg
                        Background = Color.Default
                        Attributes =
                            if not selected then TextAttributes.None
                            elif surface.IsSome then TextAttributes.Bold
                            else TextAttributes.Bold ||| TextAttributes.Reverse }

                painter.Fill(0, y, painter.Width, 1, style)

                if count = 0 && y = 0 then
                    painter.Write(0, y, "  No matching commands", style) |> ignore
                elif index < count then
                    let choice = matches[index]
                    let marker = if selected then "▍ " else "  "

                    let description, color =
                        match choice.disabledReason with
                        | Some reason -> "Unavailable: " + reason, palette.Attention
                        | None -> choice.description, palette.Muted

                    let title = ClientChrome.abbreviate nameWidth (marker + commandName choice)
                    let descriptionStart = nameWidth + 2

                    let description =
                        ClientChrome.abbreviate (max 0 (painter.Width - descriptionStart)) description

                    painter.Write(0, y, title, style) |> ignore

                    painter.Write(
                        descriptionStart,
                        y,
                        description,
                        { style with
                            Foreground = if selected then style.Foreground else color
                            Attributes = style.Attributes &&& ~~~TextAttributes.Bold }
                    )
                    |> ignore

        let headerBarOpt =
            paletteEditorOpt
            |> Option.map (fun paletteEditor ->
                let setPaletteEditor nextEditor =
                    dispatch (ClientAction.SetOmniEditor nextEditor)

                Ui.editor
                    { Editor = paletteEditor
                      OnChange = setPaletteEditor
                      Prompt = "◇ "
                      PromptStyle =
                        TerminalTheme.foreground palette.Accent
                        |> Style.withAttributes TextAttributes.Bold
                      Placeholder = "Search…"
                      Wrap = false
                      Multiline = false
                      MaximumRows = 1 }
                |> Ui.key OmniControl.Editor.key
                |> Ui.inRegion FocusRegion.Omni
                |> Ui.bind (fun bindings ->
                    TerminalKeys.configureEditing
                        paletteEditor
                        setPaletteEditor
                        (fun () -> dispatch ClientAction.CloseOmniPalette)
                        ignore
                        (fun () -> dispatch ClientAction.CloseOmniPalette)
                        bindings

                    TerminalKeys.configureEditorAccept (fun () -> dispatch (ClientAction.AcceptOmni None)) bindings

                    bindings.Bind(KeyPress.Of Key.Up, fun () -> onMove -1)
                    bindings.Bind(KeyPress.Of Key.Down, fun () -> onMove 1)

                    TerminalKeys.bindAction bindings KeyActionId.OmniPalette (fun () ->
                        dispatch ClientAction.CloseOmniPalette))
                |> Ui.fixedHeight 1)

        let divider =
            Ui.spans Clip [ [ Ui.span (String.replicate innerWidth "─") (TerminalTheme.foreground palette.Hairline) ] ]
            |> Ui.fixedHeight 1

        let resultsCanvas =
            Ui.canvas
                { Draw = drawResults
                  Measure = fun _ -> listRows
                  Focusable = false }
            |> Ui.fixedHeight listRows
            |> Ui.bind (fun bindings ->
                bindings.Click <-
                    Some(fun args ->
                        let row = args.LocalRow

                        if row >= 0 && row < listRows && first + row < count then
                            onAccept matches[first + row].action)

                bindings.Wheel <- Some(fun delta _ -> onMove (if delta < 0 then -1 else 1)))

        let footerHint =
            Ui.spans Clip [ [ Ui.span "Enter run · Esc close" (TerminalTheme.foreground palette.Muted) ] ]
            |> Ui.fixedHeight 1

        let cardRows =
            match headerBarOpt with
            | Some headerBar -> [ headerBar; divider; resultsCanvas; footerHint ]
            | None -> [ resultsCanvas; divider; footerHint ]

        let card =
            (if compactSlash then
                 Ui.pad 1 1 0 0 resultsCanvas
             else
                 Ui.vertical cardRows
                 |> Ui.pad 1 1 0 0
                 |> Ui.border
                     { Style = TerminalTheme.foreground palette.Hairline
                       FocusedStyle = None
                       Title = "" })
            |> Ui.paint
                { Style.Default with
                    Background = Color.Default }
            |> Ui.key OmniControl.Card.key
            |> Ui.fixedWidth cardWidth
            |> Ui.fixedHeight height
            |> defaultArg surface id

        Ui.placed left top card
