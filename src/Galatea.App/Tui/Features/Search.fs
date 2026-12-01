namespace Galatea.Tui

open System.Text.RegularExpressions
open Galatea.Terminal

module internal Search =
    let view (context: PanelRenderContext<SearchMsg>) loading dismiss copy (local: SearchState) =
        let dispatch = context.dispatch
        let submit () = dispatch (SearchMsg.Submit None)
        let edit = SearchMsg.Edit >> dispatch
        let editor = local.query

        let entry =
            Ui.editor
                { Editor = editor
                  OnChange = edit
                  Prompt = " ⌕ "
                  PromptStyle = TerminalTheme.foreground context.palette.Accent
                  ShowPlaceholderWhenFocused = false
                  Placeholder = "Type to filter…"
                  Wrap = false
                  Multiline = false
                  MinimumRows = 1
                  MaximumRows = 1 }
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

        let labelWidth =
            if context.width < 40 then
                max 1 (context.width / 3)
            else
                min 28 (max 24 (context.width / 3))

        let note value =
            Ui.spans Wrap [ [ TerminalTheme.secondary context.palette value ] ]

        let entries = local.page |> Option.map _.entries |> Option.defaultValue []
        let cursor = local.page |> Option.bind _.cursor

        let results =
            entries
            |> List.map (fun result ->
                let excerpt = Regex.Replace(result.text, @"\s+", " ").Trim()

                let label =
                    if excerpt = "" then
                        result.label
                    else
                        result.label + " · " + excerpt

                let activate () =
                    match result.record with
                    | Some record -> dispatch (SearchMsg.Reveal(record, result.id))
                    | None -> dispatch SearchMsg.Unavailable

                result.id, label, activate)

        { surface = PanelSurface.Sheet
          header = PanelHeader.Title("Search", "")
          body =
            [ yield
                  Ui.horizontal
                      [ Ui.text "Find in conversation" |> Ui.fixedWidth labelWidth
                        entry |> Ui.fillWidth
                        ClientChrome.hintControl context.palette (context.scope.key "submit") "Search" submit ]
                  |> Ui.fixedHeight 1
              if entries.IsEmpty && cursor.IsSome then
                  yield Ui.text "Search incomplete. Continue to search older history."
              match local.page with
              | None ->
                  yield
                      note (
                          if loading then
                              "Searching conversation…"
                          else
                              "Type a keyword and press Enter to search."
                      )
              | Some _ when entries.IsEmpty -> yield note "No matching messages."
              | Some _ ->
                  yield
                      PanelWidgets.list
                          context.scope
                          "results"
                          (max 1 (context.height - 6))
                          local.selected
                          (SearchMsg.Select >> dispatch)
                          results
              for value in Option.toList cursor do
                  yield
                      PanelWidgets.button context.scope "more-results" "More results" (fun () ->
                          dispatch (SearchMsg.Submit(Some value))) ]
          pinnedActions = []
          readers = Map.empty
          hint = "↑↓ select · Enter open"
          bindShortcuts = ignore }
