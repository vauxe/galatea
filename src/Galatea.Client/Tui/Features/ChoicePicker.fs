namespace Galatea.Tui

open Galatea.Terminal

module internal ChoicePickerView =
    let view (context: PanelRenderContext<ChoicePickerAction>) (picker: ChoicePickerState) =
        let act = context.dispatch

        let selected =
            picker.selected
            |> Option.bind (fun key -> picker.options |> List.tryFind (fun value -> value.key = key))
            |> Option.orElseWith (fun () -> List.tryHead picker.options)

        let description =
            selected
            |> Option.map (fun option -> PanelWidgets.note context.palette option.description)

        let descriptionRows =
            description
            |> Option.map (fun text -> UiMeasure.height text context.width)
            |> Option.defaultValue 0

        let listRows = max 1 (context.height - descriptionRows)

        let columns =
            if picker.colorEffortLevels then
                picker.options
                |> List.map (fun option ->
                    Some(0, ListValueTone.Styled(TerminalTheme.reasoningEffortStyle context.palette option.key)))
            else
                []

        {
            surface = PanelSurface.Dock None
            header = PanelHeader.Title(picker.title, "")
            body =
                [
                    yield
                        [
                            for value in picker.options ->
                                value.key, value.label, fun () -> act (ChoicePickerAction.Confirm value.key)
                        ]
                        |> PanelWidgets.list
                            (context.scope.key PanelList.Choices.terminalKey)
                            listRows
                            picker.selected
                            (ChoicePickerAction.Select >> act)
                            Map.empty
                            columns

                    yield! Option.toList description
                ]
            pinnedActions = []
            readers = Map.empty
            hint = "↑↓ move · Enter apply"
            bindShortcuts = ignore
        }
