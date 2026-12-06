namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

module internal FormWidgets =
    let private choiceStep frame fieldKey direction step =
        renderButton
            frame
            (("detail:choice:" + fieldKey + (if direction < 0 then ":previous" else ":next")))
            (if direction < 0 then "‹" else "›")
            (step direction)

    let cancel frame =
        renderButton frame "detail:cancel" "Cancel" (renderClose frame)

    [<NoEquality; NoComparison>]
    type internal FieldBinding =
        {
            key: FormField
            value: string
            placeholder: string
            accept: unit -> unit
            choose: int -> string -> unit
        }

    let fieldView compact frame browse binding (field: FieldSpec<'id>) =
        let key, value = binding.key, binding.value

        let fieldKey =
            match key with
            | FormField.Detail id -> id.key
            | FormField.Group id -> id.key
            | _ -> key.key

        match field.input with
        | DetailInput.Text ->
            let editor = ClientEditors.pageEditor frame.panel key value

            renderEditorRowWith
                compact
                frame
                (Some binding.accept)
                (entryKey frame.panel key)
                key.searchLike
                field.label
                binding.placeholder
                editor
                (fun next -> renderChangePage frame (PanelAction.SetField(key, next)))
        | DetailInput.Multiline -> renderMultilineEditor frame field.label key value
        | DetailInput.Path ->
            Ui.horizontal
                [
                    renderPanelEntry compact frame field.label key value (Some binding.accept)
                    |> Ui.fillWidth
                    renderButton frame (("detail:browse:" + fieldKey)) "Browse" (fun () -> browse key)
                    |> Ui.fixedWidth 10
                ]
            |> Ui.fixedHeight 1
        | DetailInput.Choices [] ->
            Ui.spans Wrap [ [ TerminalTheme.fieldLabelSpan frame.palette (safeDisplay field.label) ] ]
        | DetailInput.Choices choices ->
            let selected =
                choices |> List.tryFindIndex (fst >> (=) value) |> Option.defaultValue 0

            let _, label = choices[selected]

            let step delta () =
                let next, _ = choices[(selected + delta + choices.Length) % choices.Length]
                binding.choose delta next

            let previous = choiceStep frame fieldKey -1 step
            let following = choiceStep frame fieldKey 1 step

            let available =
                max 0 (frame.width - UiMeasure.width previous - UiMeasure.width following)

            let labelWidth = min (min 28 (max 14 (frame.width / 3))) (max 0 (available - 5))
            let valueWidth = min (max 5 (TextWidth.measure label)) (available - labelWidth)

            Ui.horizontal
                [
                    Ui.spans Clip [ [ TerminalTheme.fieldLabelSpan frame.palette (safeDisplay field.label) ] ]
                    |> Ui.fixedWidth labelWidth
                    previous
                    (if compact then
                         renderButton frame (("detail:choice:" + fieldKey)) label (step 1)
                         |> Ui.bind (fun bindings ->
                             bindings.Bind(KeyPress.Of Key.Left, step -1)
                             bindings.Bind(KeyPress.Of Key.Right, step 1)
                             bindings.Bind(KeyPress.Of Key.Space, step 1)
                             bindings.Bind(KeyPress.Of Key.Enter, binding.accept))
                     else
                         Ui.spans Clip [ [ Ui.span label (TerminalTheme.foreground frame.palette.SecondaryAccent) ] ]
                         |> Ui.fixedWidth valueWidth
                         |> Ui.focusable
                         |> Ui.key (buttonKey frame.panel (("detail:choice:" + fieldKey)))
                         |> Ui.bind (fun bindings ->
                             TerminalKeys.configureNavigation bindings
                             bindings.Click <- Some(fun _ -> step 1 ())
                             bindings.Bind(KeyPress.Of Key.Left, step -1)

                             for press in [ Key.Right; Key.Space; Key.Enter ] do
                                 bindings.Bind(KeyPress.Of press, step 1)

                             bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                             bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1)))
                    following
                    Ui.empty |> Ui.fillWidth
                ]
            |> Ui.fixedHeight 1
