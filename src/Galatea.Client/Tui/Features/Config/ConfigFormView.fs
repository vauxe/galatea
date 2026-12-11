namespace Galatea.Tui

open Galatea.Terminal

open PanelWidgets
open FormWidgets

module internal ConfigFormView =
    let private action frame value =
        renderDispatch frame (ClientAction.Detail value)

    let private command frame key label value =
        renderButton frame key label (fun () -> action frame value)

    let private detailFieldView frame browse accept (field: FieldSpec<ConfigFieldId>) =
        let key = FormField.Detail field.id

        fieldView
            frame
            browse
            {
                key = key
                value = DetailForms.read frame.panel field.id
                placeholder =
                    match field.id with
                    | ConfigFieldId.Provider ProviderField.AuthFile ->
                        Galatea.App.Common.AgentDirectory.defaultChatGptAuthPath ()
                    | _ -> ""
                accept = accept
            }
            field

    let private renderForm (frame: PanelRenderFrame) visible (fields: FieldSpec<ConfigFieldId> list) actions =
        let fields = fields |> List.filter (fun field -> visible field.id)

        let multiline =
            fields |> List.filter (fun field -> field.input = DetailInput.Multiline)

        let visibleWells = min 3 multiline.Length
        let reserved = fields.Length - multiline.Length + 2 + visibleWells * 2
        let wellHeight = max 1 ((frame.height - reserved) / max 1 visibleWells)
        let fieldFrame = { frame with height = wellHeight + 4 }
        let save = command frame "detail:save" "Save" DetailAction.Save
        let close = cancel frame

        let editorActions =
            [
                for field in multiline do
                    let key, label =
                        if multiline.Length = 1 then
                            "detail:external-editor", "Edit in $EDITOR"
                        else
                            let label =
                                match field.id with
                                | ConfigFieldId.Mount MountField.Arguments -> "Args"
                                | ConfigFieldId.Mount MountField.Environment -> "Env"
                                | ConfigFieldId.Rules group -> group.key + " rules"
                                | ConfigFieldId.Classifier field -> field.label
                                | _ -> field.label

                            ("detail:external-editor:" + field.id.key), "Edit " + label + " in $EDITOR"

                    renderButton frame key label (fun () ->
                        renderDispatch frame (ClientAction.OpenPanelExternalEditor(FormField.Detail field.id)))
            ]

        let actionBar = buttons ([ save; yield! editorActions; close ] @ actions)

        // Reserve enough room for a bordered editor when actions wrap in a short viewport.
        let scrollEditorActions =
            not editorActions.IsEmpty
            && UiMeasure.height actionBar frame.width > max 1 (frame.height - 3)

        PanelContent.build {

            yield!
                fields
                |> List.map (
                    detailFieldView fieldFrame (ClientAction.BrowseSetting >> renderDispatch frame) (fun () ->
                        action frame DetailAction.Save)
                )

            if scrollEditorActions then
                yield buttons editorActions

            yield
                { PanelContent.empty with
                    footer =
                        [
                            if scrollEditorActions then
                                buttons (save :: close :: actions)
                            else
                                actionBar
                        ]
                }

            yield
                menuHint (
                    if multiline.IsEmpty then
                        "↑↓ field · Enter/Ctrl+S save"
                    else
                        "Enter newline · Ctrl+S save · Ctrl+G $EDITOR"
                )
        }

    let form (frame: PanelRenderFrame) visible (fields: FieldSpec<ConfigFieldId> list) actions =
        match frame.request with
        | Some request ->
            PanelContent.build {
                yield mutedNote frame (PanelWidgets.requestActivity request)
                yield menuHint ""
            }
        | None -> renderForm frame visible fields actions
