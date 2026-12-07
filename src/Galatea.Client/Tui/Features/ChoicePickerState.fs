namespace Galatea.Tui

type ChoiceValue =
    {
        key: string
        label: string
        description: string
    }

[<RequireQualifiedAccess>]
type ChoiceDestination =
    | ThemeShortcut
    | Settings of parent: PanelId * field: FormField

    member this.field =
        match this with
        | ChoiceDestination.ThemeShortcut -> FormField.Theme
        | ChoiceDestination.Settings(_, field) -> field

type ChoicePickerState =
    {
        destination: ChoiceDestination
        title: string
        options: ChoiceValue list
        selected: string option
    }

    member this.colorEffortLevels =
        this.destination.field = FormField.Session SettingField.ReasoningEffort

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
    let cycleChoice choices current delta =
        match choices with
        | [] -> None
        | _ ->
            let ring =
                if List.contains current choices then
                    choices
                else
                    current :: choices

            let index = List.findIndex ((=) current) ring
            let length = ring.Length
            Some ring[(index + delta % length + length) % length]

    let init destination title options selected =
        {
            destination = destination
            title = title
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
