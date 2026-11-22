namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

module internal CommandCard =
    let private safe = CommandSuggestions.safe

    let private categoryTag (choice: CommandSuggestion<ClientAction>) =
        if choice.disabledReason.IsSome then
            "locked"
        else
            match choice.action with
            | ClientAction.SetBinding _
            | ClientAction.OpenPanel PanelKind.Settings
            | ClientAction.OpenModelSettings -> "Config"
            | ClientAction.OpenAvatarSettings -> "Avatar"
            | ClientAction.NewSession _
            | ClientAction.SelectSession _
            | ClientAction.ForkConversation
            | ClientAction.OpenPanel(PanelKind.Sessions | PanelKind.Rename | PanelKind.Close | PanelKind.Search | PanelKind.Rewind) ->
                "Session"
            | ClientAction.CompactContext
            | ClientAction.CyclePermissionMode
            | ClientAction.StopAgent
            | ClientAction.OpenPanel(PanelKind.Tools | PanelKind.Question) -> "Agent"
            | _ -> "System"

    let private omniPreviewLines
        (palette: TerminalPalette)
        (snapshot: ClientSnapshot)
        (conversation: Conversation)
        (childSessions: SessionSnapshot list)
        (selectedChoice: CommandSuggestion<ClientAction> option)
        (previewWidth: int)
        =
        let sessionOpt = ClientState.selectedSession snapshot

        let sessionName =
            sessionOpt
            |> Option.map SessionDisplay.snapshot
            |> Option.defaultValue "New session"

        let modelLabel = conversation.model |> Option.defaultValue "default"
        let effortLabel = conversation.effort |> Option.defaultValue "default"

        let contextSummary =
            match
                sessionOpt |> Option.bind (fun s -> s.context.estimated_tokens),
                sessionOpt |> Option.map _.context.window_tokens
            with
            | Some est, Some win when win > 0L ->
                let pct = int (min 999L ((est * 100L + win / 2L) / win))
                Some(sprintf "%d%% of %s" pct (ClientChrome.formatTokens win))
            | _, Some win when win > 0L -> Some(ClientChrome.formatTokens win)
            | _ -> None

        let trimLine (value: string) =
            ClientChrome.abbreviate (max 8 previewWidth) value

        let wrapLine color (value: string) =
            let maxCols = max 8 previewWidth
            let words = value.Split([| ' ' |], StringSplitOptions.RemoveEmptyEntries)

            let fit word =
                if TextWidth.measure word <= maxCols then
                    word
                else
                    ClientChrome.abbreviate maxCols word

            let wrap (current, lines) word =
                let candidate = if current = "" then word else current + " " + word

                if TextWidth.measure candidate <= maxCols then
                    candidate, lines
                else
                    fit word, (if current = "" then lines else (current, color) :: lines)

            let last, lines = Array.fold wrap ("", []) words
            List.rev (if last = "" then lines else (last, color) :: lines)

        match selectedChoice with
        | None -> [ trimLine "No matching command", palette.Muted ]
        | Some choice ->
            let unavailableLines =
                match choice.disabledReason with
                | Some reason -> wrapLine palette.Attention ("Unavailable: " + reason)
                | None -> []

            let kvPreview (k: string) (v: string) =
                let w = max 14 (previewWidth - 1)
                let maxV = max 6 (w - TextWidth.measure k - 3)
                let clippedV = ClientChrome.abbreviate maxV (safe v)
                let gap = max 2 (w - TextWidth.measure k - TextWidth.measure clippedV)
                k + String.replicate gap " " + clippedV

            let contextual =
                match choice.action with
                | ClientAction.SelectSession session ->
                    match snapshot.sessions.TryFind session with
                    | Some target ->
                        [ kvPreview "State" target.state.key, palette.Accent
                          kvPreview "Model" target.binding.model, palette.Muted
                          kvPreview "Workdir" target.binding.workdir, palette.Muted ]
                    | None -> [ choice.description, palette.Muted ]
                | ClientAction.SetBinding _ ->
                    [ kvPreview "Current" modelLabel, palette.Accent
                      kvPreview "Effort" effortLabel, palette.Muted ]
                | ClientAction.OpenPanel PanelKind.Status ->
                    [ InspectorDeck.tabs |> Array.map snd |> String.concat " · ", palette.Muted
                      kvPreview "Session" sessionName, palette.Accent
                      match contextSummary with
                      | Some ctx -> kvPreview "Context" ctx, palette.Muted
                      | None -> () ]
                | ClientAction.OpenPanel PanelKind.Settings ->
                    [ "Session · Global · Avatar", palette.Muted
                      kvPreview "Model" (modelLabel + " · " + effortLabel), palette.Accent ]
                | ClientAction.OpenModelSettings ->
                    [ kvPreview "Current" (modelLabel + " · " + effortLabel), palette.Accent
                      "Enter apply · Ctrl+S save default", palette.Muted ]
                | ClientAction.OpenAvatarSettings ->
                    let avatarModel =
                        AvatarSettingFields.displayValue AvatarSettingField.Model snapshot.preferences.avatar

                    [ "Avatar · tui.json", palette.Muted
                      kvPreview "Model" avatarModel, palette.Accent ]
                | _ ->
                    [ kvPreview "Session" sessionName, palette.Accent
                      kvPreview "Model" (modelLabel + " · " + effortLabel), palette.Muted
                      match contextSummary with
                      | Some ctx -> kvPreview "Context" ctx, palette.Muted
                      | None -> ()
                      if not childSessions.IsEmpty then
                          kvPreview "Subagents" (string<int> childSessions.Length), palette.SecondaryAccent ]

            [ yield trimLine choice.name, palette.Accent
              yield! unavailableLines
              if choice.description <> "" then
                  yield! wrapLine palette.Muted choice.description
              yield String.replicate (max 4 (min previewWidth 24)) "─", palette.Hairline
              for text, color in contextual do
                  yield trimLine text, color ]

    let private drawDetailedChoice
        (palette: TerminalPalette)
        (painter: Painter)
        y
        (style: Style)
        marker
        (choice: CommandSuggestion<ClientAction>)
        selected
        =
        let badge = categoryTag choice
        let badgeWidth = TextWidth.measure badge
        let fullTitle = marker + choice.name

        let showBadge =
            painter.Width >= badgeWidth + 10
            && TextWidth.measure fullTitle <= painter.Width - badgeWidth - 2

        let nameBudget =
            if showBadge then
                max 8 (painter.Width - badgeWidth - 2)
            else
                max 8 painter.Width

        let nameText = ClientChrome.abbreviate nameBudget fullTitle

        let nameStyle =
            if not selected && choice.disabledReason.IsSome then
                { style with
                    Foreground = palette.Muted }
            else
                style

        painter.Write(0, y, nameText, nameStyle) |> ignore

        if showBadge then
            let badgeColor =
                if selected then
                    if palette.SecondaryAccent <> Color.Default then
                        palette.SecondaryAccent
                    else
                        palette.SelectedText
                elif choice.disabledReason.IsSome then
                    palette.Attention
                else
                    match badge with
                    | "Config"
                    | "Agent" -> palette.Accent
                    | "Session" when palette.Function <> Color.Default -> palette.Function
                    | _ -> palette.Muted

            let badgeStyle =
                { style with
                    Foreground = badgeColor
                    Attributes =
                        if selected then
                            TextAttributes.Bold
                        else
                            style.Attributes &&& ~~~TextAttributes.Bold }

            painter.Write(painter.Width - badgeWidth - 1, y, badge, badgeStyle) |> ignore

    let private drawCompactChoice
        (palette: TerminalPalette)
        (painter: Painter)
        y
        (style: Style)
        marker
        (choice: CommandSuggestion<ClientAction>)
        =
        let description =
            match choice.disabledReason with
            | Some reason -> "Unavailable: " + reason
            | None -> choice.description

        let leftText = marker + choice.name

        if description = "" || painter.Width < TextWidth.measure leftText + 12 then
            let lineText = ClientChrome.abbreviate (max 8 painter.Width) leftText

            painter.Write(0, y, lineText, style) |> ignore
        else
            let descBudget = max 8 (painter.Width - TextWidth.measure leftText - 3)

            let rightText = ClientChrome.abbreviate descBudget description

            let gap =
                max 2 (painter.Width - TextWidth.measure leftText - TextWidth.measure rightText)

            let descColor =
                if choice.disabledReason.IsSome then
                    palette.Attention
                else
                    palette.Muted

            let x1 = painter.Write(0, y, leftText, style)
            let x2 = painter.Write(x1, y, String.replicate gap " ", style)

            painter.Write(
                x2,
                y,
                rightText,
                { style with
                    Foreground = descColor
                    Attributes = style.Attributes &&& ~~~TextAttributes.Bold }
            )
            |> ignore

    let render
        (palette: TerminalPalette)
        dispatch
        (snapshot: ClientSnapshot)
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
        let selectedChoice = CommandCompletion.selected activeCompletion
        let cardWidth = max 28 (min (boundCols - 4) 88)
        let innerWidth = max 12 (cardWidth - 4)
        let dualPane = boundCols >= 76 && innerWidth >= 68
        let chromeRows = if isRootModal then 5 else 4

        let visibleRows =
            max 1 (min (max 5 (boundLines - 8)) (min 10 (max (if dualPane then 7 else 1) count)))

        let height = min (max (chromeRows + 1) (boundLines - 2)) (visibleRows + chromeRows)
        let listRows = max 1 (height - chromeRows)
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
                            if selected then
                                TextAttributes.Bold ||| TextAttributes.Reverse
                            else
                                TextAttributes.None }

                painter.Fill(0, y, painter.Width, 1, style)

                if count = 0 && y = 0 then
                    painter.Write(0, y, "  No matching commands", style) |> ignore
                elif index < count then
                    let choice = matches[index]
                    let marker = if selected then "▍ " else "  "

                    if dualPane then
                        drawDetailedChoice palette painter y style marker choice selected
                    else
                        drawCompactChoice palette painter y style marker choice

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

        let bodyArea =
            if dualPane then
                let leftWidth = max 36 (innerWidth * 58 / 100)
                let rightWidth = max 18 (innerWidth - leftWidth - 3)

                let previewRows =
                    omniPreviewLines
                        palette
                        snapshot
                        (ClientState.conversation snapshot)
                        (ClientChrome.childSessions snapshot)
                        selectedChoice
                        rightWidth

                let vSep =
                    Ui.styled (TerminalTheme.foreground palette.Hairline) (String.replicate listRows " │ \n")
                    |> Ui.fixedWidth 3
                    |> Ui.fixedHeight listRows

                let previewCanvas =
                    Ui.canvas
                        { Draw =
                            fun painter ->
                                painter.Fill(
                                    0,
                                    0,
                                    painter.Width,
                                    painter.Height,
                                    { Style.Default with
                                        Background = Color.Default }
                                )

                                for idx = 0 to min (painter.Height - 1) (previewRows.Length - 1) do
                                    let lineText, fg = previewRows[idx]
                                    let attrs = if idx = 0 then TextAttributes.Bold else TextAttributes.None

                                    painter.Write(
                                        0,
                                        idx,
                                        lineText,
                                        { Style.Default with
                                            Foreground = fg
                                            Background = Color.Default
                                            Attributes = attrs }
                                    )
                                    |> ignore
                          Measure = fun _ -> listRows
                          Focusable = false }
                    |> Ui.key OmniControl.Preview.key
                    |> Ui.fixedWidth rightWidth
                    |> Ui.fixedHeight listRows

                Ui.horizontal [ resultsCanvas |> Ui.fixedWidth leftWidth; vSep; previewCanvas ]
                |> Ui.fixedHeight listRows
            else
                resultsCanvas

        let footerHint =
            let hintText, hintColor =
                match selectedChoice with
                | Some({ disabledReason = Some reason } as choice) ->
                    ClientChrome.abbreviate (max 12 innerWidth) (choice.name + " — Unavailable: " + reason),
                    palette.Attention
                | _ -> "Enter run · Esc close", palette.Muted

            Ui.spans Clip [ [ Ui.span hintText (TerminalTheme.foreground hintColor) ] ]
            |> Ui.fixedHeight 1

        let cardRows =
            match headerBarOpt with
            | Some headerBar -> [ headerBar; divider; bodyArea; footerHint ]
            | None -> [ bodyArea; divider; footerHint ]

        let card =
            Ui.vertical cardRows
            |> Ui.pad 1 1 0 0
            |> Ui.border
                { Style = TerminalTheme.foreground palette.Hairline
                  FocusedStyle = None
                  Title = "" }
            |> Ui.paint
                { Style.Default with
                    Background = Color.Default }
            |> Ui.key OmniControl.Card.key
            |> Ui.fixedWidth cardWidth
            |> Ui.fixedHeight height

        Ui.placed left top card
