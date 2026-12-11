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

        let ranges =
            Map.ofList
                [
                    if picker.colorEffortLevels then
                        for index, option in List.indexed picker.options do
                            let style = TerminalTheme.reasoningEffortStyle context.palette option.key
                            index, [ 0, option.label.Length, ListRangeStyle.Value style ]
                ]

        {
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
                            ranges

                    yield! Option.toList description
                ]
            pinnedActions = []
            readers = Map.empty
            hint = "↑↓ move · Enter apply"
            bindShortcuts = ignore
        }
