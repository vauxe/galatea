namespace Galatea.Tui

open Galatea.Terminal

open PanelControls

module internal ModelPickerPanel =
    let view (frame: PanelRenderFrame) selection =
        let panel = frame.panel
        let activeModel, activeEffort = ClientState.modelPickerBinding panel frame.state
        let settings = ClientState.modelPickerSettings panel frame.state
        let models = SettingFields.modelChoices settings |> List.distinct
        let effort = selection |> Option.defaultValue (defaultArg activeEffort "")
        let editing = panel.settingField = Some PanelField.CustomModel

        let act action =
            renderDispatch frame (ClientAction.ModelPicker action)

        let customKey = "custom"
        let modelKey model = "model:" + model

        let listKey =
            { panel = panel.name
              slot = PanelListSlot.Main }

        let frame =
            if panel.listSelections.ContainsKey listKey then
                frame
            else
                let selected =
                    activeModel
                    |> Option.map (fun model ->
                        if List.contains model models then
                            modelKey model
                        else
                            customKey)

                { frame with
                    panel =
                        { panel with
                            listSelections =
                                selected
                                |> Option.map (fun key -> panel.listSelections.Add(listKey, key))
                                |> Option.defaultValue panel.listSelections } }

        let rows =
            [ for index, model in List.indexed models do
                  let marker = if Some model = activeModel then " · ✓" else ""

                  yield
                      modelKey model,
                      sprintf "%d. %s%s" (index + 1) model marker,
                      fun () -> act (ModelPickerAction.ApplySession model)
              yield customKey, "Custom model…", fun () -> act ModelPickerAction.EditCustom ]

        let modelList =
            renderList frame rows
            |> Ui.bind (fun bindings ->
                TerminalKeys.bindPress bindings (KeyPress.Of Key.Left) (fun () ->
                    act (ModelPickerAction.StepEffort -1))

                TerminalKeys.bindPress bindings (KeyPress.Of Key.Right) (fun () ->
                    act (ModelPickerAction.StepEffort 1))

                bindings.Bind(
                    "Ctrl+S",
                    fun () ->
                        match
                            bindings.SelectedListIndex()
                            |> Option.bind (fun index -> List.tryItem index models)
                        with
                        | Some model -> act (ModelPickerAction.SaveDefault model)
                        | None -> act ModelPickerAction.EditCustom
                ))

        let value = if effort = "" then "default" else effort

        [ yield modelList
          yield renderMenuHint frame ("Reasoning effort  ◂ " + value + " ▸")

          if editing then
              let custom = ClientEditors.pageText panel PanelField.CustomModel ""

              yield
                  renderPageEntryAccept frame "Custom model ID" PanelField.CustomModel "" (fun () ->
                      act (ModelPickerAction.ApplySession custom))
                  |> Ui.bind (fun bindings ->
                      TerminalKeys.bind bindings "Ctrl+S" (fun () -> act (ModelPickerAction.SaveDefault custom)))

          let hint =
              "↑↓ model · ←→ effort · Enter apply session · Ctrl+S save default · Esc cancel"

          yield
              renderMenuHint
                  frame
                  (if TextWidth.measure hint <= frame.width then
                       hint
                   else
                       "↑↓ model · ←→ effort · Enter apply · Ctrl+S save · Esc") ]
