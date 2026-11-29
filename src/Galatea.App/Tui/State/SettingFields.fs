namespace Galatea.Tui

open Galatea.Avatar
open Galatea.Protocol

module internal SettingFields =
    let providerChoices settings =
        settings
        |> Option.bind (fun (snapshot: SettingsSnapshot) -> snapshot.config.providers)
        |> Option.map (Map.keys >> Seq.toList)
        |> Option.defaultValue []

    let providerModels (settings: SettingsSnapshot option) name =
        settings
        |> Option.bind (fun snapshot -> snapshot.provider_models.TryFind name)
        |> Option.defaultValue []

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

module internal SettingChoices =
    let private cellDisplay =
        function
        | CellDisplay.Chars -> "Draw the character with terminal text cells."
        | CellDisplay.Pixel -> "Draw the character with half-block cells for more vertical detail."
        | CellDisplay.Braille -> "Draw the character with Braille cells for finer shapes."

    let describe =
        function
        | ChoiceValue.Effort "" -> "default", "Use the configured reasoning effort for this chat."
        | ChoiceValue.Effort "none" -> "none", "Request no reasoning where the model supports it."
        | ChoiceValue.Effort "minimal" -> "minimal", "Request the smallest supported reasoning effort."
        | ChoiceValue.Effort "low" -> "low", "Favor faster replies with a small reasoning budget."
        | ChoiceValue.Effort "medium" -> "medium", "Request a moderate reasoning budget."
        | ChoiceValue.Effort "high" -> "high", "Spend more reasoning on difficult tasks."
        | ChoiceValue.Effort "xhigh" -> "xhigh", "Request extra-high reasoning effort."
        | ChoiceValue.Effort "max" -> "max", "Request the maximum reasoning effort."
        | ChoiceValue.Effort value -> value, "Use this reasoning tier offered by the provider."
        | ChoiceValue.Permission SessionPermissionMode.Auto ->
            "Auto", "Use rules and classify tool calls outside the permitted scope."
        | ChoiceValue.Permission SessionPermissionMode.Ask ->
            "Ask", "Allow routine in-scope work and ask before other tool calls."
        | ChoiceValue.Permission SessionPermissionMode.Plan -> "Plan", "Allow read-only work while planning."
        | ChoiceValue.Permission SessionPermissionMode.Bypass ->
            "Bypass", "Allow tool calls within deny rules and tool limits."
        | ChoiceValue.RawPrompt None -> "From profile", "Inherit raw prompt behavior from the selected profile."
        | ChoiceValue.RawPrompt(Some true) -> "true", "Start the chat without the bundled operating instructions."
        | ChoiceValue.RawPrompt(Some false) -> "false", "Start the chat with the normal operating instructions."
        | ChoiceValue.Notifications NotificationMode.Desktop ->
            "desktop", "Request desktop notifications with a bell fallback."
        | ChoiceValue.Notifications NotificationMode.Bell ->
            "bell", "Ring the terminal bell when a background chat needs attention."
        | ChoiceValue.Notifications NotificationMode.Off -> "off", "Silence background chat notifications."
        | ChoiceValue.AvatarDisplay AvatarDisplay.Auto ->
            "auto", "Choose a display mode based on terminal capabilities."
        | ChoiceValue.AvatarDisplay(AvatarDisplay.Cell display) -> display.Key, cellDisplay display
        | ChoiceValue.AvatarDisplay AvatarDisplay.Kitty -> "kitty", "Draw the avatar using the Kitty graphics protocol."
        | ChoiceValue.AvatarDisplay AvatarDisplay.Sixel -> "sixel", "Draw the avatar using Sixel graphics."
        | ChoiceValue.Color StageColor.Color -> "color", "Use the character's original colors."
        | ChoiceValue.Color StageColor.Mono -> "mono", "Draw the character in theme monochrome."
        | ChoiceValue.CompanionMode CompanionMode.Auto -> "auto", "Pick a matching installed companion automatically."
        | ChoiceValue.CompanionMode(CompanionMode.Character id) -> id, "Use the companion pack with this ID."
        | ChoiceValue.CompanionMode CompanionMode.Off -> "off", "Hide the 2D companion."
        | ChoiceValue.CompanionDisplay display -> display.Key, cellDisplay display
        | ChoiceValue.CompanionEmotes true -> "on", "Show companion reactions to chat activity."
        | ChoiceValue.CompanionEmotes false -> "off", "Hide companion reactions to chat activity."
        | ChoiceValue.AllowUnsandboxed true -> "on", "Allow eligible shell commands to request unsandboxed execution."
        | ChoiceValue.AllowUnsandboxed false -> "off", "Keep shell commands in a sandbox."

    let label = describe >> fst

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
