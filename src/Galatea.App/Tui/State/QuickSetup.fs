namespace Galatea.Tui

open System
open Galatea.App.Common
open Galatea.Protocol

module internal QuickSetup =
    let dialects =
        [ ProviderKind.Anthropic
          ProviderKind.OpenAi
          ProviderKind.OpenAiCompat
          ProviderKind.ChatGpt ]

    let seed (settings: SettingsSnapshot option) (dialect: ProviderKind) field =
        match field with
        | SettingField.Provider ->
            let providers =
                settings |> Option.bind _.config.providers |> Option.defaultValue Map.empty

            let rec unused index =
                let name =
                    if index = 1 then
                        dialect.key
                    else
                        dialect.key + "-" + string<int> index

                if providers.ContainsKey name then
                    unused (index + 1)
                else
                    name

            unused 1
        | SettingField.Model ->
            match dialect with
            | ProviderKind.Anthropic -> "claude-sonnet-4-6"
            | ProviderKind.OpenAi
            | ProviderKind.ChatGpt -> "gpt-5.4"
            | ProviderKind.OpenAiCompat -> ""
        | SettingField.KeyEnvironment ->
            if dialect = ProviderKind.Anthropic then
                "ANTHROPIC_API_KEY"
            else
                "OPENAI_API_KEY"
        | _ -> ""

    let value (panel: ClientPanel) dialect field =
        ClientEditors.pageText panel (PanelField.Default field) (seed panel.settings dialect field)

    let credentialStatus (panel: ClientPanel) dialect (settings: SettingsSnapshot option) =
        let field =
            if dialect = ProviderKind.ChatGpt then
                SettingField.AuthFile
            else
                SettingField.KeyEnvironment

        let reference = (value panel dialect field).Trim()

        let preset =
            if dialect = ProviderKind.ChatGpt && reference = "" then
                Some SettingsSnapshot.chatGptAuthPreset
            elif
                field = SettingField.KeyEnvironment
                && List.contains reference [ "ANTHROPIC_API_KEY"; "OPENAI_API_KEY" ]
            then
                Some reference
            else
                None

        match settings, preset with
        | None, _ -> "Checking host readiness…", false
        | Some settings, Some name ->
            let present = List.contains name settings.preset_env_present

            if dialect = ProviderKind.ChatGpt then
                (if present then
                     "✓ Default ChatGPT auth file present · authentication not checked"
                 else
                     "Run galatea auth login, then restart host"),
                present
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
                    | PanelState.QuickSetup(settings, dialect) when panel.request.IsNone ->
                        let index = List.findIndex ((=) dialect) dialects

                        let kind =
                            dialects[(index + delta % dialects.Length + dialects.Length) % dialects.Length]

                        let editors =
                            panel.editors
                            |> Map.filter (fun field editor ->
                                match field with
                                | PanelField.Default field -> editor.Text.Trim() <> seed settings dialect field
                                | _ -> true)

                        { panel with
                            state = PanelState.QuickSetup(settings, kind)
                            editors = editors }
                    | _ -> panel)
                state

        next, []

    let save (state: ClientSnapshot) =
        match state.panel with
        | Some({ state = PanelState.QuickSetup(Some settings, dialect)
                 request = None } as panel) when state.connected ->
            let read field = (value panel dialect field).Trim()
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
                    { kind = dialect.key
                      key_env =
                        if dialect = ProviderKind.ChatGpt then
                            None
                        else
                            optional (read SettingField.KeyEnvironment)
                      auth_file =
                        if dialect = ProviderKind.ChatGpt then
                            optional (read SettingField.AuthFile)
                        else
                            None
                      base_url =
                        if dialect = ProviderKind.ChatGpt then
                            None
                        else
                            optional (read SettingField.BaseUrl) }

                let binding =
                    { provider = name
                      model = model
                      max_tokens = None
                      context_window = None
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
