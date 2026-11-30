namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelControls

module internal DetailPanels =
    let private choiceStep frame field direction step =
        renderButton
            frame
            (PanelButton.StepChoice(field, direction))
            (if direction < 0 then "‹" else "›")
            (step direction)

    let private action frame value =
        renderDispatch frame (ClientAction.Detail value)

    let private command frame key label value =
        renderButton frame key label (fun () -> action frame value)

    let private cancel frame =
        renderButton frame PanelButton.Cancel "Cancel" (renderClose frame)

    type private FieldBinding =
        { key: PanelField
          value: string
          placeholder: string
          accept: unit -> unit
          choose: int -> string -> unit }

    let private fieldView frame browse binding (field: DetailFieldSpec) =
        let key, value = binding.key, binding.value

        match field.input with
        | DetailInput.Text ->
            let editor = ClientEditors.pageEditor frame.panel key value

            renderEditorRowWith frame (Some binding.accept) key field.label binding.placeholder editor (fun next ->
                renderChangePage frame (PanelAction.SetField(key, next)))
        | DetailInput.Multiline -> renderMultilineEditor frame field.label key value
        | DetailInput.Path ->
            Ui.horizontal
                [ renderPanelEntry frame field.label key value (Some binding.accept)
                  |> Ui.fillWidth
                  renderButton frame (PanelButton.BrowseDetail field.id) "Browse" (fun () -> browse key)
                  |> Ui.fixedWidth 10 ]
            |> Ui.fixedHeight 1
        | DetailInput.Choices [] -> mutedNote frame field.label
        | DetailInput.Choices choices ->
            let selected =
                choices |> List.tryFindIndex (fst >> (=) value) |> Option.defaultValue 0

            let _, label = choices[selected]

            let step delta () =
                let next, _ = choices[(selected + delta + choices.Length) % choices.Length]
                binding.choose delta next

            let previous = choiceStep frame field.id -1 step
            let following = choiceStep frame field.id 1 step

            let available =
                max 0 (frame.width - UiMeasure.width previous - UiMeasure.width following)

            let labelWidth = min (min 28 (max 14 (frame.width / 3))) (max 0 (available - 5))
            let valueWidth = min (max 5 (TextWidth.measure label)) (available - labelWidth)

            Ui.horizontal
                [ text field.label |> Ui.fixedWidth labelWidth
                  previous
                  (if frame.panel.name = PanelKind.QuickSetup then
                       renderButton frame (PanelButton.CycleChoice field.id) label (step 1)
                       |> Ui.bind (fun bindings ->
                           bindings.Bind(KeyPress.Of Key.Left, step -1)
                           bindings.Bind(KeyPress.Of Key.Right, step 1)
                           bindings.Bind(KeyPress.Of Key.Space, step 1)
                           bindings.Bind(KeyPress.Of Key.Enter, binding.accept))
                   else
                       Ui.spans Clip [ [ Ui.span label (TerminalTheme.foreground frame.palette.SecondaryAccent) ] ]
                       |> Ui.fixedWidth valueWidth
                       |> Ui.focusable
                       |> Ui.key (PanelControlKey.button frame.panel.name (PanelButton.CycleChoice field.id))
                       |> Ui.bind (fun bindings ->
                           TerminalKeys.configureNavigation bindings
                           bindings.Click <- Some(fun _ -> step 1 ())
                           bindings.Bind(KeyPress.Of Key.Left, step -1)

                           for press in [ Key.Right; Key.Space; Key.Enter ] do
                               bindings.Bind(KeyPress.Of press, step 1)

                           bindings.Bind(KeyPress.Of Key.Up, fun () -> bindings.Focus.FocusVertical -1)
                           bindings.Bind(KeyPress.Of Key.Down, fun () -> bindings.Focus.FocusVertical 1)))
                  following
                  Ui.empty |> Ui.fillWidth ]
            |> Ui.fixedHeight 1

    let detailFieldView frame browse accept (field: DetailFieldSpec) =
        let key = PanelField.Detail field.id

        fieldView
            frame
            browse
            { key = key
              value = DetailForms.read frame.panel field.id
              placeholder = ""
              accept = accept
              choose = fun _ next -> renderChangePage frame (PanelAction.SetFieldText(key, next)) }
            field

    let quickSetup (frame: PanelRenderFrame) settings (preset: Galatea.App.Common.ProviderPreset) =
        let save () =
            renderDispatch frame ClientAction.SaveQuickSetup

        let entry setting id label placeholder =
            fieldView
                frame
                ignore
                { key = PanelField.Default setting
                  value = QuickSetup.value frame.panel preset setting
                  placeholder = placeholder
                  accept = save
                  choose = fun _ _ -> () }
                (DetailForms.text id label)

        let discoveryHint text =
            Ui.spans Wrap [ [ Ui.span text (TerminalTheme.foreground frame.palette.Muted) ] ]

        let status, ready = QuickSetup.credentialStatus frame.panel preset settings
        let dialectField = DetailFieldId.Provider ProviderField.Kind

        [ yield
              fieldView
                  frame
                  ignore
                  { key = PanelField.Detail dialectField
                    value = preset.name
                    placeholder = ""
                    accept = save
                    choose = fun delta _ -> renderDispatch frame (ClientAction.StepSetupDialect delta) }
                  (DetailForms.choice
                      dialectField
                      "Provider preset"
                      (Galatea.App.Common.ProviderPresets.all
                       |> List.map (fun value -> value.name, value.label)))
          yield entry SettingField.Provider (DetailFieldId.Provider ProviderField.Name) "Provider name" ""
          yield entry SettingField.Model (DetailFieldId.Model ModelField.Model) "Model ID" "Enter a model ID"
          if preset.kind = Galatea.App.Common.ProviderKind.ChatGpt then
              yield
                  entry
                      SettingField.AuthFile
                      (DetailFieldId.Provider ProviderField.AuthFile)
                      "Auth file"
                      "Default ChatGPT registration"
          else
              yield
                  entry
                      SettingField.KeyEnvironment
                      (DetailFieldId.Provider ProviderField.KeyEnvironment)
                      "API key variable"
                      "Environment variable name"
          yield
              Ui.spans
                  Wrap
                  [ [ Ui.span
                          status
                          (TerminalTheme.foreground (
                              if ready then
                                  frame.palette.Muted
                              else
                                  frame.palette.Attention
                          )) ] ]
          if
              preset.kind = Galatea.App.Common.ProviderKind.ChatGpt
              && String.IsNullOrWhiteSpace(QuickSetup.value frame.panel preset SettingField.AuthFile)
          then
              let command =
                  settings |> Option.bind _.default_chatgpt |> Option.bind _.next_command

              for command in Option.toList command do
                  yield
                      renderButton frame PanelButton.CopyAuthCommand "Copy auth command" (fun () ->
                          renderDispatch frame (ClientAction.Copy command))
          match frame.panel.availableModels |> Option.map snd with
          | Some(AvailableModelState.Loading _) -> yield discoveryHint "Loading ChatGPT models…"
          | Some(AvailableModelState.Ready models) when not models.IsEmpty ->
              yield
                  renderList
                      frame
                      [ for model in models ->
                            model.slug,
                            model.display_name + " · " + model.slug,
                            fun () -> renderDispatch frame (ClientAction.SelectSetupModel model.slug) ]
          | Some(AvailableModelState.Ready _) -> yield discoveryHint "No visible ChatGPT models. Enter a model ID."
          | Some(AvailableModelState.Failed reason) -> yield discoveryHint reason
          | None -> ()
          if frame.panel.availableModels.IsSome then
              yield
                  renderButton frame PanelButton.RefreshMetadata "Refresh ChatGPT models" (fun () ->
                      renderDispatch frame ClientAction.RefreshAvailableModels)
          if preset.kind <> Galatea.App.Common.ProviderKind.ChatGpt then
              yield
                  entry
                      SettingField.BaseUrl
                      (DetailFieldId.Provider ProviderField.BaseUrl)
                      "Base URL"
                      (if preset.kind = Galatea.App.Common.ProviderKind.OpenAiCompat then
                           "Required endpoint URL"
                       else
                           "Provider default")
          yield buttons [ renderButton frame PanelButton.Save "Save & use model" save; cancel frame ] ]

    let private form (frame: PanelRenderFrame) visible (fields: DetailFieldSpec list) actions =
        let fields = fields |> List.filter (fun field -> visible field.id)

        let multiline =
            fields |> List.filter (fun field -> field.input = DetailInput.Multiline)

        let reserved = fields.Length - multiline.Length + 2 + multiline.Length * 2
        let wellHeight = max 1 ((frame.height - reserved) / max 1 multiline.Length)
        let fieldFrame = { frame with height = wellHeight + 4 }

        PanelContent.build {

            yield!
                fields
                |> List.map (
                    detailFieldView fieldFrame (ClientAction.BrowseSetting >> renderDispatch frame) (fun () ->
                        action frame DetailAction.Save)
                )

            yield
                buttons (
                    [ command frame PanelButton.Save "Save" DetailAction.Save
                      for field in multiline do
                          let key, label =
                              if multiline.Length = 1 then
                                  PanelButton.EditExternal, "Edit in $EDITOR"
                              else
                                  let label =
                                      match field.id with
                                      | DetailFieldId.Mount MountField.Arguments -> "Args"
                                      | DetailFieldId.Mount MountField.Environment -> "Env"
                                      | DetailFieldId.Rules group -> group.key + " rules"
                                      | _ -> field.label

                                  PanelButton.EditExternalField field.id, "Edit " + label + " in $EDITOR"

                          renderButton frame key label (fun () ->
                              renderDispatch frame (ClientAction.OpenPanelExternalEditor(PanelField.Detail field.id)))
                      cancel frame ]
                    @ actions
                )
                |> fun bar ->
                    { PanelContent.empty with
                        footer = [ bar ] }

            yield
                renderMenuHint
                    frame
                    (if multiline.IsEmpty then
                         "↑↓ field · Enter/Ctrl+S save · Esc back"
                     else
                         "Enter newline · Ctrl+S save · Ctrl+G $EDITOR · Esc back")
        }

    let private listKey frame =
        { panel = frame.panel.name
          slot = PanelListSlot.Main }

    let private collection (frame: PanelRenderFrame) collection (settings: SettingsSnapshot) =
        let entry id label value detail =
            id, (label, plain value), fun () -> action frame (DetailAction.Open detail)

        let reloadPending = collection = SettingsCollection.Mcp && settings.restart_required

        let groups =
            match collection with
            | SettingsCollection.Providers ->
                [ "Configured providers",
                  [ for KeyValue(name, provider) in ConfigForms.providers settings.config do
                        let status =
                            match settings.provider_readiness.TryFind name with
                            | Some info -> (if info.credential_present then "✓ " else "! ") + info.status
                            | None -> "! Readiness unknown"

                        entry
                            ("provider:" + name)
                            name
                            (provider.kind + " · " + status)
                            (SettingsDetail.Provider(Some name)) ]
                  "+ Add provider",
                  [ for preset in Galatea.App.Common.ProviderPresets.all ->
                        entry ("preset:" + preset.name) preset.label "" (SettingsDetail.AddProvider preset) ] ]
            | SettingsCollection.Mcp ->
                [ "",
                  [ for index, mount in ConfigForms.mounts settings.config |> List.indexed do
                        entry
                            (string<int> index)
                            mount.prefix
                            (if mount.url.IsSome then "http" else "stdio")
                            (SettingsDetail.Mount(Some index))
                    entry "add" "+ Add MCP mount" "" (SettingsDetail.Mount None) ] ]
            | SettingsCollection.Hooks ->
                [ for group, label in ConfigForms.hookGroups ->
                      label,
                      [ for index, hook in ConfigForms.hookList group settings.config |> List.indexed do
                            entry
                                (group.key + ":" + string<int> index)
                                hook.command
                                label
                                (SettingsDetail.Hook(group, Some index))
                        entry
                            (group.key + ":add")
                            ("+ Add " + label.ToLowerInvariant() + " hook")
                            ""
                            (SettingsDetail.Hook(group, None)) ] ]

        PanelContent.build {
            if reloadPending then
                yield renderBlastRadiusBanner frame "Saved MCP mounts are pending. Use /reload to apply them." ""

            let listFrame =
                { frame with
                    height = if reloadPending then frame.height - 1 else frame.height }

            yield
                groups
                |> flattenMenuGroups
                |> renderGroupedMenuList listFrame PanelListSlot.Main id

            yield renderMenuHint frame "↑↓ move · Enter open · Esc back"
        }

    let settings (frame: PanelRenderFrame) detail (settings: SettingsSnapshot option) =
        let view = ClientState.conversation frame.state

        match detail with
        | SettingsDetail.Collection target ->
            settings
            |> Option.map (collection frame target)
            |> Option.defaultValue PanelContent.empty
        | SettingsDetail.SessionProfile names ->
            PanelContent.build {
                let select name =
                    fun () -> action frame (DetailAction.SetSessionProfile name)

                yield
                    renderList
                        frame
                        [ "", "None", select None
                          for name in names do
                              name,
                              (if view.setup.profile = Some name then
                                   name + " · ✓"
                               else
                                   name),
                              select (Some name) ]

                yield renderMenuHint frame "↑↓ select · Enter open · Esc back"
            }
        | _ ->
            let actions =
                match detail with
                | SettingsDetail.TokenBudget ->
                    [ renderButton frame PanelButton.ClearBudget "Clear limit" (fun () ->
                          renderChangePage
                              frame
                              (PanelAction.SetFieldText(PanelField.Detail DetailFieldId.TokenBudget, "0"))

                          action frame DetailAction.Save) ]
                | SettingsDetail.Model _ ->
                    [ command frame PanelButton.ClearModel "Clear model" DetailAction.ClearModel ]
                | SettingsDetail.Provider(Some name) ->
                    [ command frame PanelButton.Delete "Delete provider" (DetailAction.RemoveProvider name) ]
                | SettingsDetail.Mount(Some index) ->
                    [ command frame PanelButton.Delete "Delete mount" (DetailAction.RemoveMount index) ]
                | SettingsDetail.Hook(group, Some index) ->
                    [ if index > 0 then
                          command frame (PanelButton.MoveHook -1) "Move up" (DetailAction.MoveHook(group, index, -1))
                      if
                          settings
                          |> Option.exists (fun snapshot ->
                              index + 1 < (ConfigForms.hookList group snapshot.config).Length)
                      then
                          command frame (PanelButton.MoveHook 1) "Move down" (DetailAction.MoveHook(group, index, 1))
                      command frame PanelButton.Delete "Delete hook" (DetailAction.RemoveHook(group, index)) ]
                | _ -> []

            form
                frame
                (ConfigForms.visible detail (DetailForms.read frame.panel))
                (ConfigForms.fieldsFor settings (DetailForms.read frame.panel) detail)
                actions

    let profiles frame (names: string list) =
        let names = ClientState.filteredProfiles frame.panel names

        PanelContent.build {

            yield
                renderList
                    frame
                    [ for name in names -> name, name, fun () -> action frame (DetailAction.OpenProfile name) ]
                |> Ui.bind (fun bindings ->
                    bindListFilter frame PanelField.ProfileFilter bindings

                    let selected action () =
                        bindings.SelectedListIndex()
                        |> Option.bind (fun index -> List.tryItem index names)
                        |> Option.iter (action >> PanelControls.renderDispatch frame)

                    bindings.Bind("N", fun () -> action frame DetailAction.NewProfile)

                    bindings.Bind(
                        "S",
                        selected (fun name -> ClientAction.Detail(DetailAction.StartProfileNamed(name, false)))
                    )

                    bindings.Bind(
                        "W",
                        selected (fun name -> ClientAction.Detail(DetailAction.StartProfileNamed(name, true)))
                    )

                    bindings.Bind("D", selected (DetailAction.ConfirmProfileDeleteNamed >> ClientAction.Detail)))

            yield buttons [ command frame PanelButton.NewProfile "New profile" DetailAction.NewProfile ]
            yield renderMenuHint frame "↑↓ · Enter edit · n new · s start · w folder · d del · / filter · Esc close"
        }

    let profile frame detail =
        match detail with
        | ProfileDetail.Loading _ -> PanelContent.empty
        | ProfileDetail.ConfirmDelete name ->
            PanelContent.build {
                mutedNote frame ("Delete profile " + name + "?")

                buttons
                    [ command frame PanelButton.ConfirmDelete "Delete profile" DetailAction.DeleteProfile
                      renderButton frame PanelButton.CancelDelete "Cancel" (fun () ->
                          renderDispatch frame ClientAction.Escape) ]

                renderMenuHint frame "Tab switch · Enter confirm focused · Esc cancel"
            }
        | (ProfileDetail.New | ProfileDetail.Edit _) ->
            let isNew = detail = ProfileDetail.New

            let actions =
                [ if not isNew then
                      command frame (PanelButton.StartProfile false) "Start Session" (DetailAction.StartProfile false)
                      command frame (PanelButton.StartProfile true) "Choose directory…" (DetailAction.StartProfile true)
                      command frame PanelButton.Delete "Delete" DetailAction.ConfirmProfileDelete ]

            form
                frame
                (DetailForms.toolsVisible DetailFieldId.ProfileTools (DetailForms.read frame.panel))
                (DetailForms.profileFields isNew)
                actions
