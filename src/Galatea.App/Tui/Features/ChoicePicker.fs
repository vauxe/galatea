namespace Galatea.Tui

open Galatea.Terminal

module internal ChoicePickerView =
    let view (context: PanelRenderContext<ChoicePickerAction>) (picker: ChoicePickerState) =
        let act = context.dispatch
        let toggle () = act ChoicePickerAction.ToggleDefault

        let selected =
            picker.selected
            |> Option.bind (fun key -> picker.options |> List.tryFind (fun value -> value.key = key))
            |> Option.orElseWith (fun () -> List.tryHead picker.options)

        { surface = PanelSurface.Dock None
          header = PanelHeader.Title(picker.title, "")
          body =
            [ for saveDefault in Option.toList picker.saveDefault do
                  let label =
                      (if saveDefault then "[x] " else "[ ] ") + "Also save as default for new chats"

                  yield
                      Ui.inlineButton (TerminalTheme.foreground context.palette.Accent) label toggle
                      |> Ui.key (context.scope.key (PanelKeys.button PanelKind.ChoicePicker "save-as-default"))
                      |> Ui.bind TerminalKeys.configureControl
                      |> Ui.fixedHeight 1

              yield
                  [ for value in picker.options ->
                        value.key, value.label, fun () -> act (ChoicePickerAction.Confirm value.key) ]
                  |> PanelWidgets.listWithKey
                      (context.scope.key (PanelKeys.list PanelKind.ChoicePicker ""))
                      (max 1 (min 8 (context.height - 3)))
                      picker.selected
                      (ChoicePickerAction.Select >> act)
                  |> Ui.bind (fun bindings ->
                      if picker.saveDefault.IsSome then
                          bindings.Bind(KeyPress.Of Key.Space, toggle))

              for option in Option.toList selected do
                  yield Ui.spans Wrap [ [ TerminalTheme.secondary context.palette option.description ] ] ]
          pinnedActions = []
          readers = Map.empty
          hint = "↑↓ move · Enter apply"
          bindShortcuts = ignore }
