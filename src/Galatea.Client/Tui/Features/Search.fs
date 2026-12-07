namespace Galatea.Tui

open System
open System.Text.RegularExpressions
open Galatea.Terminal

module internal Search =
    let private whitespace =
        Regex(@"\s+", RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

    let view (context: PanelRenderContext<SearchMsg>) loading dismiss copy (local: SearchState) =
        let dispatch = context.dispatch
        let submit () = dispatch (SearchMsg.Submit None)
        let edit = SearchMsg.Edit >> dispatch
        let editor = local.query

        let entry =
            Ui.editor
                {
                    Editor = editor
                    OnChange = edit
                    Prompt = " ⌕ "
                    PromptStyle = TerminalTheme.foreground context.palette.Accent
                    ShowPlaceholderWhenFocused = false
                    Placeholder = "Type to filter…"
                    Wrap = false
                    Multiline = false
                    MinimumRows = 1
                    MaximumRows = 1
                }
            |> Ui.key (context.scope.key "query")
            |> Ui.bind (fun bindings ->
                TerminalKeys.configureEditing
                    editor
                    edit
                    dismiss
                    (fun () -> edit (editor.DeleteForward()))
                    dismiss
                    bindings

                TerminalKeys.configurePointerCopy copy bindings
                TerminalKeys.configureEditorAccept submit bindings
                bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1))

        let entries = local.page |> Option.map _.entries |> Option.defaultValue []
        let cursor = SearchState.moreCursor loading local

        let ranges = ResizeArray<_>()
        let query = whitespace.Replace(local.query.Text, " ").Trim()

        let results =
            entries
            |> List.mapi (fun row result ->
                let excerpt = whitespace.Replace(result.text, " ").Trim()

                let label =
                    if excerpt = "" then
                        result.label
                    else
                        result.label + " · " + excerpt

                let label = PanelWidgets.safeDisplay label

                let mutable start =
                    if excerpt = "" then
                        label.Length
                    else
                        (PanelWidgets.safeDisplay (result.label + " · ")).Length

                let matches =
                    [
                        while query.Length > 0 && start < label.Length do
                            let found = label.IndexOf(query, start, StringComparison.OrdinalIgnoreCase)

                            if found < 0 then
                                start <- label.Length
                            else
                                let palette = context.palette

                                let background =
                                    if local.selected = Some result.id || (local.selected.IsNone && row = 0) then
                                        palette.FindMatchBackground
                                    else
                                        palette.FindHighlightBackground

                                let highlight =
                                    if background = Default then
                                        ListRangeStyle.BackdropForeground palette.MatchHighlight
                                    else
                                        TerminalTheme.foreground palette.MatchHighlight
                                        |> Style.withBackground background
                                        |> ListRangeStyle.Styled

                                yield found, query.Length, highlight

                                start <- found + query.Length
                    ]

                if not matches.IsEmpty then
                    ranges.Add(row, matches)

                let activate () =
                    match result.record with
                    | Some record -> dispatch (SearchMsg.Reveal(record, result.id))
                    | None -> dispatch SearchMsg.Unavailable

                result.id, label, activate)

        {
            surface = PanelSurface.Sheet
            header = PanelHeader.Title("Search", "")
            body =
                [
                    yield
                        Ui.horizontal
                            [
                                Ui.styled (TerminalTheme.fieldLabel context.palette) "Query" |> Ui.fixedWidth 6
                                entry |> TerminalTheme.inputWell context.palette |> Ui.fillWidth
                                ClientChrome.hintControl context.palette (context.scope.key "submit") "Search" submit
                            ]
                        |> Ui.fixedHeight 1
                    if not loading && entries.IsEmpty then
                        if cursor.IsSome then
                            yield
                                PanelWidgets.note context.palette "Search incomplete. Continue to search older history."
                        elif local.page.IsSome then
                            yield PanelWidgets.note context.palette "No matching messages."
                        else
                            yield PanelWidgets.note context.palette "Type a keyword and press Enter to search."

                    if not entries.IsEmpty then
                        yield
                            PanelWidgets.listWithStyles
                                (context.scope.key "results")
                                (max 1 (context.height - (if cursor.IsSome then 2 else 1)))
                                local.selected
                                (SearchMsg.Select >> dispatch)
                                (Map.ofSeq ranges)
                                []
                                results
                    for value in Option.toList cursor do
                        yield
                            PanelWidgets.button context.scope "more-results" "More results" (fun () ->
                                dispatch (SearchMsg.Submit(Some value)))
                ]
            pinnedActions = []
            readers = Map.empty
            hint = "↑↓ select · Enter open"
            bindShortcuts = ignore
        }
