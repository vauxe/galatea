namespace Galatea.Tui

open System
open Galatea.Protocol
open Galatea.Terminal

open PanelWidgets

open FormWidgets

module internal QuickSetupView =
    let view (frame: PanelRenderFrame) settings (preset: Galatea.App.Common.ProviderPreset) =
        let save () =
            send frame (PanelMsg.QuickSetup QuickSetupMsg.Save)

        let entry setting id label placeholder =
            fieldView
                true
                frame
                ignore
                { key = FormField.Default setting
                  value = QuickSetup.value frame.panel preset setting
                  placeholder = placeholder
                  accept = save
                  choose = fun _ _ -> () }
                (DetailForms.text id label)

        let discoveryHint text =
            Ui.spans Wrap [ [ Ui.span text (TerminalTheme.foreground frame.palette.Muted) ] ]

        let status, ready = QuickSetup.credentialStatus frame.panel preset settings
        let dialectField = ConfigFieldId.Provider ProviderField.Kind

        [ yield
              fieldView
                  true
                  frame
                  ignore
                  { key = FormField.Detail dialectField
                    value = preset.name
                    placeholder = ""
                    accept = save
                    choose = fun delta _ -> send frame (PanelMsg.QuickSetup(QuickSetupMsg.StepPreset delta)) }
                  (DetailForms.choice
                      dialectField
                      "Provider preset"
                      (Galatea.App.Common.ProviderPresets.all
                       |> List.map (fun value -> value.name, value.label)))
          yield entry SettingField.Provider (ConfigFieldId.Provider ProviderField.Name) "Provider name" ""
          yield entry SettingField.Model (ConfigFieldId.Model ModelField.Model) "Model ID" "Enter a model ID"
          if preset.kind = Galatea.App.Common.ProviderKind.ChatGpt then
              yield
                  entry
                      SettingField.AuthFile
                      (ConfigFieldId.Provider ProviderField.AuthFile)
                      "Auth file"
                      "Default ChatGPT registration"
          else
              yield
                  entry
                      SettingField.KeyEnvironment
                      (ConfigFieldId.Provider ProviderField.KeyEnvironment)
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
                      renderButton frame "copy-auth-command" "Copy auth command" (fun () ->
                          renderDispatch frame (ClientAction.Copy command))
          match frame.panel.availableModels |> Option.map snd with
          | Some(AvailableModelState.Loading _) -> yield discoveryHint "Loading ChatGPT models…"
          | Some(AvailableModelState.Ready models) when not models.IsEmpty ->
              yield
                  renderDefaultList
                      frame
                      [ for model in models ->
                            model.slug,
                            model.display_name + " · " + model.slug,
                            fun () -> send frame (PanelMsg.QuickSetup(QuickSetupMsg.SelectModel model.slug)) ]
          | Some(AvailableModelState.Ready _) -> yield discoveryHint "No visible ChatGPT models. Enter a model ID."
          | Some(AvailableModelState.Failed reason) -> yield discoveryHint reason
          | None -> ()
          if frame.panel.availableModels.IsSome then
              yield
                  renderButton frame "refresh-metadata" "Refresh ChatGPT models" (fun () ->
                      send frame (PanelMsg.QuickSetup QuickSetupMsg.Refresh))
          if preset.kind <> Galatea.App.Common.ProviderKind.ChatGpt then
              yield
                  entry
                      SettingField.BaseUrl
                      (ConfigFieldId.Provider ProviderField.BaseUrl)
                      "Base URL"
                      (if preset.kind = Galatea.App.Common.ProviderKind.OpenAiCompat then
                           "Required endpoint URL"
                       else
                           "Provider default")
          yield buttons [ renderButton frame "detail:save" "Save & use model" save; cancel frame ] ]

    let presentation frame settings preset =
        let shortcuts bindings =
            TerminalKeys.bind bindings "Ctrl+S" (fun () -> send frame (PanelMsg.QuickSetup QuickSetupMsg.Save))

        view frame settings preset
        |> PanelContent.elements
        |> PanelWidgets.present
            PanelSurface.Sheet
            (PanelHeader.Title("Quick setup", ""))
            "↑↓ field · ←→ preset · Enter/Ctrl+S save"
            shortcuts
