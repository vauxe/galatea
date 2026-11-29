namespace Galatea.Tui

open Galatea.App.Common
open Galatea.Avatar
open Galatea.Protocol

module internal SettingFields =
    let private preset name =
        [ ProviderKind.Anthropic, "claude-sonnet-4-6"
          ProviderKind.OpenAi, "gpt-5.4"
          ProviderKind.OpenAiCompat, "gpt-4o-mini"
          ProviderKind.ChatGpt, "gpt-5.4" ]
        |> List.tryPick (fun (kind, model) -> if name = kind.key then Some model else None)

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
            |> Option.bind (fun definition -> preset definition.kind))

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
        | PanelField.Session SettingField.Provider -> providerChoices settings
        | PanelField.Session SettingField.Model -> modelChoices settings
        | PanelField.Session SettingField.ReasoningEffort -> "" :: reasoningChoices settings
        | _ -> []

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
