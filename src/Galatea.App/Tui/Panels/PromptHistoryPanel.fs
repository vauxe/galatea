namespace Galatea.Tui

open Galatea.Terminal
open PanelControls

module internal PromptHistoryPanel =
    let view (frame: PanelRenderFrame) =
        let panel = frame.panel
        let field = PanelField.PromptHistoryQuery
        let editor = ClientEditors.pageEditor panel field ""
        let prompts = ClientState.promptHistory panel frame.state
        let selected = ClientState.selectedPrompt panel prompts
        let dispatch = renderDispatch frame
        let change = renderChangePage frame
        let listKey = ClientState.promptHistoryList

        let select index =
            prompts
            |> Array.tryItem index
            |> Option.iter (fun prompt -> change (PanelAction.SelectList(listKey, prompt)))

        let setQuery editor =
            change (PanelAction.SetField(field, editor))

        let usePrompt target =
            dispatch (ClientAction.UsePromptHistory target)

        let filter =
            Ui.editor
                { Editor = editor
                  OnChange = setQuery
                  Prompt = "⌕ "
                  PromptStyle = TerminalTheme.foreground frame.palette.Accent
                  Placeholder = "Filter history…"
                  Wrap = false
                  Multiline = false
                  MaximumRows = 1 }
            |> Ui.key (PanelControlKey.entry panel.name field)
            |> Ui.fixedHeight 1
            |> Ui.bind (fun bindings ->
                renderConfigurePanelEditor frame editor setQuery bindings
                TerminalKeys.configureEditorAccept (fun () -> usePrompt None) bindings
                bindings.Bind(KeyPress.Of Key.Up, fun () -> select (selected - 1))
                bindings.Bind(KeyPress.Of Key.Down, fun () -> select (selected + 1)))

        let results =
            if prompts.Length = 0 then
                mutedNote frame "No matching prompts." |> Ui.fixedHeight 1
            else
                Ui.listBox
                    { Items = prompts |> Array.map ClientChrome.singleLine |> Array.toList
                      ValueColumns = []
                      SectionHeaders = Set.empty
                      Dividers = Set.empty
                      ActivateOnClick = true
                      ActiveWhenUnfocused = true
                      ViewKey = Some(panel.listViewKey PanelListSlot.Main)
                      Selected = selected
                      OnFocus = select
                      OnActivate = fun index -> prompts |> Array.tryItem index |> Option.iter (Some >> usePrompt) }
                |> Ui.key listKey.terminalKey
                |> Ui.bind TerminalKeys.configureControl
                |> Ui.fixedHeight (min prompts.Length (max 1 (min 6 (frame.height - 2))))

        [ filter; results; renderMenuHint frame "↑↓ select · Enter use · Esc cancel" ]
