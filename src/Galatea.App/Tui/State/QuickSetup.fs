namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Protocol

module internal QuickSetup =
    let seed (settings: SettingsSnapshot option) (preset: ProviderPreset) field =
        match field with
        | SettingField.Provider ->
            let providers =
                settings |> Option.bind _.config.providers |> Option.defaultValue Map.empty

            let rec unused index =
                let name =
                    if index = 1 then
                        preset.name
                    else
                        preset.name + "-" + string<int> index

                if providers.ContainsKey name then
                    unused (index + 1)
                else
                    name

            unused 1
        | SettingField.Model -> defaultArg preset.model ""
        | SettingField.KeyEnvironment -> defaultArg preset.keyEnvironment ""
        | SettingField.BaseUrl -> defaultArg preset.baseUrl ""
        | _ -> ""

    let value (panel: ClientPanel) preset field =
        ClientEditors.pageText panel (PanelField.Default field) (seed panel.settings preset field)

    let credentialStatus (panel: ClientPanel) (preset: ProviderPreset) (settings: SettingsSnapshot option) =
        let field =
            if preset.kind = ProviderKind.ChatGpt then
                SettingField.AuthFile
            else
                SettingField.KeyEnvironment

        let reference = (value panel preset field).Trim()

        let checkName =
            if preset.kind = ProviderKind.ChatGpt && reference = "" then
                Some ProviderPresets.chatGptAuthPreset
            elif
                field = SettingField.KeyEnvironment
                && List.contains reference ProviderPresets.keyEnvironments
            then
                Some reference
            else
                None

        match settings, checkName with
        | None, _ -> "Checking host readiness…", false
        | Some settings, Some name ->
            let present = List.contains name settings.preset_env_present

            if preset.kind = ProviderKind.ChatGpt then
                match settings.default_chatgpt with
                | Some readiness ->
                    let status =
                        [ yield readiness.status
                          yield! Option.toList readiness.email
                          yield! Option.toList readiness.next_command ]
                        |> String.concat " · "

                    status, readiness.can_query
                | None when present -> "Default ChatGPT registration file is present.", true
                | None -> "Run galatea auth login", false
            else
                (if present then
                     "✓ " + name + " is set in host"
                 else
                     "! " + name + " not found in host — export it, then run /stop-host"),
                present
        | Some _, None -> "Checked on save", true

    let step delta (state: ClientSnapshot) =
        let next =
            ClientPanels.update
                (fun panel ->
                    match panel.state with
                    | PanelState.QuickSetup(settings, preset) when panel.request.IsNone ->
                        let index = List.findIndex ((=) preset) ProviderPresets.all

                        let count = ProviderPresets.all.Length
                        let next = ProviderPresets.all[(index + delta % count + count) % count]

                        let editors =
                            panel.editors
                            |> Map.filter (fun field editor ->
                                match field with
                                | PanelField.Default field -> editor.Text.Trim() <> seed settings preset field
                                | _ -> true)

                        { panel with
                            state = PanelState.QuickSetup(settings, next)
                            editors = editors }
                    | _ -> panel)
                state

        next, []

    let selectModel slug (state: ClientSnapshot) =
        match state.panel with
        | Some { state = PanelState.QuickSetup _
                 availableModels = Some(None, AvailableModelState.Ready models) } when
            models |> List.exists (fun model -> model.slug = slug)
            ->
            ClientPanelUpdate.update
                PanelOwner.Active
                (PanelAction.SetFieldText(PanelField.Default SettingField.Model, slug))
                state,
            []
        | _ -> state, []

    let save (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.QuickSetup(Some settings, preset)
                 request = None } as panel) when state.connected ->
            let read field = (value panel preset field).Trim()
            let name = read SettingField.Provider
            let model = read SettingField.Model

            if String.IsNullOrWhiteSpace name || String.IsNullOrWhiteSpace model then
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            notice = Some "Provider name and model ID are required." })
                    state,
                []
            elif settings.config.providers |> Option.exists (Map.containsKey name) then
                ClientPanels.update
                    (fun panel ->
                        { panel with
                            notice =
                                Some(
                                    "Provider '"
                                    + name
                                    + "' already exists. Choose another name or edit it in /config."
                                ) })
                    state,
                []
            else
                let optional text = if text = "" then None else Some text

                let provider =
                    { kind = preset.kind.key
                      key_env =
                        if preset.kind = ProviderKind.ChatGpt then
                            None
                        else
                            optional (read SettingField.KeyEnvironment)
                      auth_file =
                        if preset.kind = ProviderKind.ChatGpt then
                            optional (read SettingField.AuthFile)
                        else
                            None
                      base_url =
                        if preset.kind = ProviderKind.ChatGpt then
                            None
                        else
                            optional (read SettingField.BaseUrl) }

                let binding =
                    { provider = name
                      model = model
                      max_tokens = None
                      context_window = None
                      reasoning_summary = None
                      reasoning_effort = None }

                let providers =
                    settings.config.providers
                    |> Option.defaultValue Map.empty
                    |> Map.add name provider

                ClientState.querySettings
                    (RequestContext.QuickSetupSave(name, model))
                    (SettingsRequest.Update(
                        settings.version,
                        [ ConfigurationSection.Providers(Some providers)
                          ConfigurationSection.Model(Some binding) ]
                    ))
                    state
        | _ -> state, []
