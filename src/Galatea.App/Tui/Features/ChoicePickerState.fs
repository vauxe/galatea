namespace Galatea.Tui

type ChoiceValue =
    {
        key: string
        label: string
        description: string
    }

type ChoicePickerState =
    {
        title: string
        colorEffortLevels: bool
        options: ChoiceValue list
        selected: string option
        saveDefault: bool option
    }

[<RequireQualifiedAccess>]
type ChoicePickerAction =
    | Select of string
    | ToggleDefault
    | Confirm of string
    | Cancel

[<RequireQualifiedAccess>]
type ChoiceOutcome =
    | Confirmed of ChoiceValue * saveDefault: bool option
    | Cancelled

module internal ChoicePicker =
    let init title options selected saveDefault colorEffortLevels =
        {
            title = title
            colorEffortLevels = colorEffortLevels
            options = options
            selected = selected
            saveDefault = saveDefault
        }

    let update action picker =
        let find key =
            picker.options |> List.tryFind (fun value -> value.key = key)

        match action with
        | ChoicePickerAction.Select key when (find key).IsSome -> { picker with selected = Some key }, None
        | ChoicePickerAction.ToggleDefault ->
            { picker with
                saveDefault = Option.map not picker.saveDefault
            },
            None
        | ChoicePickerAction.Confirm key ->
            picker,
            (find key
             |> Option.map (fun value -> ChoiceOutcome.Confirmed(value, picker.saveDefault)))
        | ChoicePickerAction.Cancel -> picker, Some ChoiceOutcome.Cancelled
        | _ -> picker, None
