namespace Galatea.Tui

open Galatea.App.Common
open System
open System.IO
open System.Text
open Galatea.Avatar
open Galatea.Protocol
open Galatea.Terminal

/// Each edit carries the value type accepted by its configuration field.
/// None removes the saved field and restores its configured default.
[<RequireQualifiedAccess>]
type internal SettingEdit =
    | Provider of string option
    | Model of string option
    | BaseUrl of string option
    | KeyEnvironment of string option
    | AuthFile of string option
    | ContextWindow of int64 option
    | MaxTokens of int64 option
    | ReasoningEffort of string option

module internal SettingFields =
    let private presets =
        [ ProviderKind.Anthropic, "claude-sonnet-4-6", Some "ANTHROPIC_API_KEY"
          ProviderKind.OpenAi, "gpt-5.4", Some "OPENAI_API_KEY"
          ProviderKind.OpenAiCompat, "gpt-4o-mini", Some "OPENAI_API_KEY"
          ProviderKind.ChatGpt, "gpt-5.4", None ]

    let private preset name =
        presets
        |> List.tryPick (fun (key, model, env) ->
            if name = key.key then
                Some(
                    { kind = key.key
                      base_url = None
                      key_env = env
                      auth_file = None },
                    model
                )
            else
                None)

    let providerChoices settings =
        settings
        |> Option.bind (fun (snapshot: SettingsSnapshot) -> snapshot.config.providers)
        |> Option.map (Map.keys >> Seq.toList)
        |> Option.defaultValue []

    let providerModels (settings: SettingsSnapshot option) name =
        settings
        |> Option.bind (fun snapshot -> snapshot.provider_models.TryFind name)
        |> Option.defaultValue []

    let suggestedModel (settings: SettingsSnapshot option) name =
        providerModels settings name
        |> List.tryHead
        |> Option.orElseWith (fun () ->
            settings
            |> Option.bind (fun snapshot -> snapshot.config.providers)
            |> Option.bind (Map.tryFind name)
            |> Option.bind (fun definition -> preset definition.kind)
            |> Option.map snd)

    let patch (settings: SettingsSnapshot) (edits: SettingEdit list) =
        let initial = settings.config
        let initialProviders = defaultArg initial.providers Map.empty

        let apply edit (state: ModelDto option * Map<string, ProviderDto>) =
            let model, providers = state

            match edit with
            | SettingEdit.Provider None -> Ok(None, providers)
            | SettingEdit.Provider(Some name) ->
                match model with
                | Some selected when selected.provider = name -> Ok state
                | _ ->
                    let select definition suggested =
                        let nameOfModel =
                            suggestedModel (Some settings) name
                            |> Option.orElse suggested
                            |> Option.orElseWith (fun () -> model |> Option.map _.model)

                        match nameOfModel with
                        | None -> Error "Choose a model for this provider in config.json."
                        | Some model ->
                            Ok(
                                Some
                                    { provider = name
                                      model = model
                                      reasoning_effort = None
                                      context_window = None
                                      max_tokens = None },
                                Map.add name definition providers
                            )

                    match Map.tryFind name providers, preset name with
                    | Some definition, _ -> select definition None
                    | None, Some(definition, suggested) -> select definition (Some suggested)
                    | _ -> Error "Choose a configured provider."

            | _ ->
                match model with
                | None -> Error "Choose a provider first."
                | Some selected ->
                    match Map.tryFind selected.provider providers with
                    | None -> Error "Choose a configured provider."
                    | Some definition ->
                        let model, definition =
                            match edit with
                            | SettingEdit.Model(Some value) -> { selected with model = value }, definition
                            | SettingEdit.ContextWindow value -> { selected with context_window = value }, definition
                            | SettingEdit.MaxTokens value -> { selected with max_tokens = value }, definition
                            | SettingEdit.ReasoningEffort value ->
                                { selected with
                                    reasoning_effort = value },
                                definition
                            | SettingEdit.BaseUrl value -> selected, { definition with base_url = value }
                            | SettingEdit.KeyEnvironment value -> selected, { definition with key_env = value }
                            | SettingEdit.AuthFile value -> selected, { definition with auth_file = value }
                            | _ -> selected, definition

                        match edit with
                        | SettingEdit.Model None -> Error "Enter a model ID."
                        | _ -> Ok(Some model, Map.add selected.provider definition providers)

        (Ok(initial.model, initialProviders), edits)
        ||> List.fold (fun state edit -> Result.bind (apply edit) state)
        |> Result.map (fun (model, providers) ->
            [ if model <> initial.model then
                  ConfigurationSection.Model model
              if providers <> initialProviders then
                  ConfigurationSection.Providers(Some providers) ])

    let field name (value: ProviderSettings option) =
        match value with
        | None -> ""
        | Some value ->
            match name with
            | SettingField.Provider -> value.provider
            | SettingField.Model -> value.model
            | SettingField.BaseUrl -> value.base_url
            | SettingField.KeyEnvironment -> defaultArg value.key_env ""
            | SettingField.AuthFile -> defaultArg value.auth_file ""
            | SettingField.ContextWindow -> string<int64> value.context_window
            | SettingField.MaxTokens -> string<int64> value.max_tokens
            | SettingField.ReasoningEffort -> defaultArg value.reasoning_effort ""
            | _ -> ""

    let savedField name settings =
        field name (settings |> Option.bind _.saved)

    let modelChoices settings =
        settings |> Option.map _.model_choices |> Option.defaultValue []

    let modelChoicesFor provider settings =
        match provider with
        | Some name -> providerModels settings name
        | None -> modelChoices settings

    let reasoningChoices settings =
        match
            settings
            |> Option.map _.reasoning_choices
            |> Option.defaultValue []
            |> List.filter ((<>) "")
        with
        | [] -> [ "low"; "medium"; "high" ]
        | choices -> choices

    let choices settings =
        function
        | PanelField.Default SettingField.Provider ->
            providerChoices settings @ (presets |> List.map (fun (kind, _, _) -> kind.key))
            |> List.distinct
        | PanelField.Session SettingField.Provider -> providerChoices settings
        | PanelField.Default SettingField.Model
        | PanelField.Session SettingField.Model -> modelChoices settings
        | PanelField.Default SettingField.ReasoningEffort
        | PanelField.Session SettingField.ReasoningEffort -> "" :: reasoningChoices settings
        | _ -> []

    let defaultEdit (name: SettingField) (draft: string) =
        let value = if draft = "" then None else Some draft

        let integer create =
            match value with
            | None -> Ok(create None)
            | Some text ->
                match
                    Int64.TryParse(text, Globalization.NumberStyles.Integer, Globalization.CultureInfo.InvariantCulture)
                with
                | true, number -> Ok(create (Some number))
                | _ -> Error(name.key + " must be an integer.")

        match name with
        | SettingField.Provider -> Ok(SettingEdit.Provider value)
        | SettingField.Model -> Ok(SettingEdit.Model value)
        | SettingField.BaseUrl -> Ok(SettingEdit.BaseUrl value)
        | SettingField.KeyEnvironment -> Ok(SettingEdit.KeyEnvironment value)
        | SettingField.AuthFile -> Ok(SettingEdit.AuthFile value)
        | SettingField.ReasoningEffort -> Ok(SettingEdit.ReasoningEffort value)
        | SettingField.ContextWindow -> integer SettingEdit.ContextWindow
        | SettingField.MaxTokens -> integer SettingEdit.MaxTokens
        | _ -> Error "This setting only applies to the current chat."

module internal NotificationSetting =
    let choices =
        [ NotificationMode.Desktop; NotificationMode.Bell; NotificationMode.Off ]

    let label (mode: NotificationMode) =
        match mode with
        | NotificationMode.Desktop -> "Desktop"
        | NotificationMode.Bell -> "Bell"
        | NotificationMode.Off -> "Off"

module internal AvatarSettingFields =
    let defaultsForModel model : AvatarOptions =
        { Model = model
          Display = AvatarDisplay.Auto
          Color = StageColor.Color }

    let rawValue field (avatar: AvatarOptions option) =
        match avatar with
        | None -> ""
        | Some options ->
            match field with
            | AvatarSettingField.Model -> options.Model
            | AvatarSettingField.Display -> AvatarOptions.displayKey options.Display
            | AvatarSettingField.Color -> options.Color.Key

    let displayValue field avatar =
        match avatar, field with
        | None, AvatarSettingField.Model -> "disabled"
        | None, _ -> "not set"
        | _ -> rawValue field avatar

    let choices field =
        match field with
        | AvatarSettingField.Model -> []
        | AvatarSettingField.Display -> AvatarOptions.displays |> List.map AvatarOptions.displayKey
        | AvatarSettingField.Color -> StageColor.Ordered |> List.map _.Key

    let apply field (draft: string) (preferences: ClientPreferences) =
        let validate options =
            AvatarOptions.tryValidate options
            |> Result.map (fun valid -> { preferences with avatar = Some valid })

        match field, preferences.avatar with
        | AvatarSettingField.Model, _ when draft = "" -> Ok { preferences with avatar = None }
        | AvatarSettingField.Model, None -> validate (defaultsForModel draft)
        | AvatarSettingField.Model, Some options -> validate { options with Model = draft }
        | (AvatarSettingField.Display | AvatarSettingField.Color), None ->
            Error "Choose a PMX file in the Avatar Model row first."
        | AvatarSettingField.Display, Some options ->
            AvatarOptions.parseDisplay draft
            |> Result.map (fun display ->
                { preferences with
                    avatar = Some { options with Display = display } })
        | AvatarSettingField.Color, Some options ->
            StageColor.Parse draft
            |> Result.map (fun color ->
                { preferences with
                    avatar = Some { options with Color = color } })
