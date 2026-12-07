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
    }

[<RequireQualifiedAccess>]
type ChoicePickerAction =
    | Select of string
    | Confirm of string
    | Cancel

[<RequireQualifiedAccess>]
type ChoiceOutcome =
    | Confirmed of ChoiceValue
    | Cancelled

module internal ChoicePicker =
    let init title options selected colorEffortLevels =
        {
            title = title
            colorEffortLevels = colorEffortLevels
            options = options
            selected = selected
        }

    let update action picker =
        let find key =
            picker.options |> List.tryFind (fun value -> value.key = key)

        match action with
        | ChoicePickerAction.Select key when (find key).IsSome -> { picker with selected = Some key }, None
        | ChoicePickerAction.Confirm key -> picker, (find key |> Option.map ChoiceOutcome.Confirmed)
        | ChoicePickerAction.Cancel -> picker, Some ChoiceOutcome.Cancelled
        | _ -> picker, None
