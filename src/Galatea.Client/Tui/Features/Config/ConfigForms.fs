namespace Galatea.Tui

open System
open System.Globalization
open System.IO
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Terminal
open Galatea.Avatar
open Galatea.Protocol

module internal SettingFields =
    let cycleChoice (choices: 'T list) (currentVal: 'T) (delta: int) =
        if choices.IsEmpty then
            None
        else
            let ring =
                if List.contains currentVal choices then
                    choices
                else
                    currentVal :: choices

            let idx = List.findIndex ((=) currentVal) ring
            let nextIdx = (idx + delta + ring.Length) % ring.Length
            Some ring[nextIdx]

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

module internal SettingChoices =
    let private cellDisplay =
        function
        | CellDisplay.Chars -> "Draw the character with terminal text cells."
        | CellDisplay.Pixel -> "Draw the character with half-block cells for more vertical detail."
        | CellDisplay.Braille -> "Draw the character with Braille cells for finer shapes."

    let describeTheme (themes: Map<string, VsCodeTheme.CustomTheme>) theme =
        match theme with
        | ClientTheme.Auto -> theme.label, "Follow the terminal canvas and color scheme."
        | ClientTheme.Dark -> theme.label, "Use the built-in dark palette and canvas."
        | ClientTheme.Light -> theme.label, "Use the built-in light palette and canvas."
        | ClientTheme.Custom id ->
            match themes.TryFind id with
            | Some custom ->
                let polarity = if custom.IsLight then "light" else "dark"
                custom.Name, $"Custom {polarity} VS Code theme · {custom.FileName}"
            | None -> id + " (missing)", "Theme file unavailable."

    let describe themes =
        function
        | SettingChoice.Effort "none" -> "none", "Request no reasoning where the model supports it."
        | SettingChoice.Effort "minimal" -> "minimal", "Request the smallest supported reasoning effort."
        | SettingChoice.Effort "low" -> "low", "Favor faster replies with a small reasoning budget."
        | SettingChoice.Effort "medium" -> "medium", "Request a moderate reasoning budget."
        | SettingChoice.Effort "high" -> "high", "Spend more reasoning on difficult tasks."
        | SettingChoice.Effort "xhigh" -> "xhigh", "Request extra-high reasoning effort."
        | SettingChoice.Effort "max" -> "max", "Request the maximum reasoning effort."
        | SettingChoice.Effort value -> value, "Use this reasoning tier offered by the provider."
        | SettingChoice.Permission SessionPermissionMode.Auto ->
            "Auto", "Use rules and classify tool calls outside the permitted scope."
        | SettingChoice.Permission SessionPermissionMode.Ask ->
            "Ask", "Allow routine in-scope work and ask before other tool calls."
        | SettingChoice.Permission SessionPermissionMode.Plan -> "Plan", "Allow read-only work while planning."
        | SettingChoice.Permission SessionPermissionMode.Bypass ->
            "Bypass", "Allow tool calls within deny rules and tool limits."
        | SettingChoice.RawPrompt None -> "From profile", "Inherit raw prompt behavior from the selected profile."
        | SettingChoice.RawPrompt(Some true) -> "true", "Start the chat without the bundled operating instructions."
        | SettingChoice.RawPrompt(Some false) -> "false", "Start the chat with the normal operating instructions."
        | SettingChoice.Theme value -> describeTheme themes value
        | SettingChoice.Notifications NotificationMode.Desktop ->
            "desktop", "Request desktop notifications with a bell fallback."
        | SettingChoice.Notifications NotificationMode.Bell ->
            "bell", "Ring the terminal bell when a background chat needs attention."
        | SettingChoice.Notifications NotificationMode.Off -> "off", "Silence background chat notifications."
        | SettingChoice.AvatarDisplay AvatarDisplay.Auto ->
            "auto", "Choose a display mode based on terminal capabilities."
        | SettingChoice.AvatarDisplay(AvatarDisplay.Cell display) -> display.Key, cellDisplay display
        | SettingChoice.AvatarDisplay AvatarDisplay.Kitty ->
            "kitty", "Draw the avatar using the Kitty graphics protocol."
        | SettingChoice.AvatarDisplay AvatarDisplay.Sixel -> "sixel", "Draw the avatar using Sixel graphics."
        | SettingChoice.Color StageColor.Color -> "color", "Use the character's original colors."
        | SettingChoice.Color StageColor.Mono -> "mono", "Draw the character in theme monochrome."
        | SettingChoice.CompanionMode CompanionMode.Auto -> "auto", "Pick a matching installed companion automatically."
        | SettingChoice.CompanionMode(CompanionMode.Character id) -> id, "Use the companion pack with this ID."
        | SettingChoice.CompanionMode CompanionMode.Off -> "off", "Hide the 2D companion."
        | SettingChoice.CompanionDisplay display -> display.Key, cellDisplay display
        | SettingChoice.CompanionEmotes true -> "on", "Show companion reactions to chat activity."
        | SettingChoice.CompanionEmotes false -> "off", "Hide companion reactions to chat activity."
        | SettingChoice.AllowUnsandboxed true -> "on", "Allow eligible shell commands to request unsandboxed execution."
        | SettingChoice.AllowUnsandboxed false -> "off", "Keep shell commands in a sandbox."

    let label themes = describe themes >> fst

module internal AvatarSettingFields =
    let defaultsForModel model : AvatarOptions =
        {
            Model = model
            Display = AvatarDisplay.Auto
            Color = StageColor.Color
        }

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
                    avatar = Some { options with Display = display }
                })
        | AvatarSettingField.Color, Some options ->
            StageColor.Parse draft
            |> Result.map (fun color ->
                { preferences with
                    avatar = Some { options with Color = color }
                })

module internal ConfigForms =
    open DetailForms

    let private pf = ConfigFieldId.Provider
    let private modelField = ConfigFieldId.Model
    let private mount = ConfigFieldId.Mount
    let private hook = ConfigFieldId.Hook

    [<RequireQualifiedAccess>]
    type private McpTransportKind =
        | Stdio
        | Http

        member this.key =
            match this with
            | McpTransportKind.Stdio -> "stdio"
            | McpTransportKind.Http -> "http"

        static member read value =
            if value = McpTransportKind.Http.key then
                McpTransportKind.Http
            else
                McpTransportKind.Stdio

    [<RequireQualifiedAccess>]
    type private HttpAuthKind =
        | None
        | Environment
        | File

        member this.key =
            match this with
            | HttpAuthKind.None -> "none"
            | HttpAuthKind.Environment -> "env"
            | HttpAuthKind.File -> "file"

        static member read value =
            if value = HttpAuthKind.Environment.key then
                HttpAuthKind.Environment
            elif value = HttpAuthKind.File.key then
                HttpAuthKind.File
            else
                HttpAuthKind.None

    let providerKind read =
        read (pf ProviderField.Kind)
        |> ProviderKind.tryParse
        |> Result.defaultValue ProviderKind.OpenAi

    let emptyPermissions =
        {
            mode = None
            allow_unsandboxed = None
            allow = None
            ask = None
            deny = None
        }

    let emptyHooks =
        {
            pre_tool_use = None
            post_tool_use = None
            stop = None
        }

    let rules group (permissions: PermissionsDto) =
        match group with
        | RuleGroup.Allow -> permissions.allow
        | RuleGroup.Ask -> permissions.ask
        | RuleGroup.Deny -> permissions.deny

    let ruleGroups = [ RuleGroup.Allow; RuleGroup.Ask; RuleGroup.Deny ]

    let private setRules group value (permissions: PermissionsDto) =
        match group with
        | RuleGroup.Allow -> { permissions with allow = value }
        | RuleGroup.Ask -> { permissions with ask = value }
        | RuleGroup.Deny -> { permissions with deny = value }

    let hooks group (hooks: HooksDto) =
        match group with
        | HookGroup.PreToolUse -> hooks.pre_tool_use
        | HookGroup.PostToolUse -> hooks.post_tool_use
        | HookGroup.Stop -> hooks.stop

    let setHooks group value (hooks: HooksDto) =
        match group with
        | HookGroup.PreToolUse -> { hooks with pre_tool_use = value }
        | HookGroup.PostToolUse -> { hooks with post_tool_use = value }
        | HookGroup.Stop -> { hooks with stop = value }

    let providers (config: ConfigDto) = defaultArg config.providers Map.empty
    let mounts (config: ConfigDto) = defaultArg config.mcp []

    let hookGroups =
        [
            HookGroup.PreToolUse, "Pre-tool"
            HookGroup.PostToolUse, "Post-tool"
            HookGroup.Stop, "Stop"
        ]

    let hookList group (config: ConfigDto) =
        defaultArg (config.hooks |> Option.bind (hooks group)) []

    let summaryChoices config provider =
        let allowed =
            (providers config).TryFind provider
            |> Option.bind (fun dto -> ProviderKind.tryParse dto.kind |> Result.toOption)
            |> Option.map ReasoningSummary.allowed
            |> Option.defaultValue []

        ("", "Default")
        :: (allowed
            |> List.map (fun setting ->
                setting.key,
                match setting with
                | ReasoningSummary.None
                | ReasoningSummary.Omitted -> "Off"
                | _ -> setting.key))

    let reconcileSummary (panel: ClientPanel) =
        match panel.state with
        | PanelPage.SettingsDetail {
                                       detail = SettingsDetail.Model _
                                       settings = Some settings
                                   } ->
            let read = DetailForms.read panel
            let field = modelField ModelField.ReasoningSummary
            let current = read field
            let choices = summaryChoices settings.config (read (modelField ModelField.Provider))

            if choices |> List.exists (fst >> (=) current) then
                panel
            else
                ClientPanel.withEditors (panel.editors.Remove(FormField.Detail field)) panel
        | _ -> panel

    let fieldsFor settings read =
        function
        | SettingsDetail.AddProvider _
        | SettingsDetail.Provider _ ->
            [
                text (pf ProviderField.Name) "Provider name"
                choice
                    (pf ProviderField.Kind)
                    "Dialect"
                    (options (
                        [
                            ProviderPresets.openAi
                            ProviderPresets.compatible
                            ProviderPresets.anthropic
                            ProviderPresets.chatGpt
                        ]
                        |> List.map (fun preset -> preset.kind.key)
                    ))
                text (pf ProviderField.KeyEnvironment) "API key environment variable"
                text (pf ProviderField.KeyFile) "API key file path"
                text (pf ProviderField.BaseUrl) "Base URL"
                text (pf ProviderField.AuthFile) "Auth file"
            ]
        | SettingsDetail.Model _ ->
            [
                let names =
                    settings
                    |> Option.map (fun (snapshot: SettingsSnapshot) ->
                        providers snapshot.config |> Map.keys |> Seq.toList)
                    |> Option.defaultValue []

                let providerField = modelField ModelField.Provider
                let current = read providerField

                let names =
                    if List.contains current names then
                        names
                    else
                        current :: names

                choice
                    providerField
                    "Provider"
                    (names
                     |> List.map (fun name -> name, if name = "" then "Choose provider" else name))

                text (modelField ModelField.Model) "Model"
                text (modelField ModelField.ReasoningEffort) "Reasoning effort"
                let provider = read (modelField ModelField.Provider)

                let choices =
                    settings
                    |> Option.map (fun (snapshot: SettingsSnapshot) -> summaryChoices snapshot.config provider)
                    |> Option.defaultValue [ "", "Default" ]

                let label =
                    if List.exists (fst >> (=) "summarized") choices then
                        "Reasoning summary · explicit values request adaptive thinking"
                    else
                        "Reasoning summary"

                choice (modelField ModelField.ReasoningSummary) label choices
                text (modelField ModelField.ContextWindow) "Context window"
                text (modelField ModelField.MaxTokens) "Max output tokens"
            ]
        | SettingsDetail.SessionEffort -> [ text ConfigFieldId.SessionEffort "Reasoning effort" ]
        | SettingsDetail.TokenBudget -> [ text ConfigFieldId.TokenBudget "Total token limit" ]
        | SettingsDetail.Rules ->
            [
                for group in ruleGroups -> multiline (ConfigFieldId.Rules group) (group.key + " rules · one per line")
            ]
        | SettingsDetail.Shell -> [ multiline ConfigFieldId.ShellPassEnv "Environment names · one per line" ]
        | SettingsDetail.Mount _ ->
            [
                text (mount MountField.Prefix) "Prefix"
                choice
                    (mount MountField.Transport)
                    "Transport"
                    (options [ McpTransportKind.Stdio.key; McpTransportKind.Http.key ])
                toggle (mount MountField.Required) "Required"
                text (mount MountField.Command) "Command"
                multiline (mount MountField.Arguments) "Arguments · one per line"
                multiline (mount MountField.Environment) "Environment names · one per line"
                text (mount MountField.Url) "URL"
                choice
                    (mount MountField.Auth)
                    "Authentication"
                    [
                        HttpAuthKind.None.key, "None"
                        HttpAuthKind.Environment.key, "Environment"
                        HttpAuthKind.File.key, "Token file"
                    ]
                text (mount MountField.AuthEnvironment) "Token environment variable"
                path (mount MountField.TokenFile) "Token file"
            ]
        | SettingsDetail.Hook(group, _) ->
            [
                text (hook HookField.Command) "Command"
                text (hook HookField.Timeout) "Timeout (ms)"
                if group <> HookGroup.Stop then
                    text (hook HookField.Matcher) "Matcher"
            ]
        | SettingsDetail.Instructions -> [ multiline ConfigFieldId.Instructions "Instructions" ]
        | SettingsDetail.SessionProfile _
        | SettingsDetail.Collection _ -> []

    let private providerVisible read =
        let kind = providerKind read

        function
        | ConfigFieldId.Provider(ProviderField.KeyEnvironment | ProviderField.KeyFile | ProviderField.BaseUrl) ->
            kind <> ProviderKind.ChatGpt
        | ConfigFieldId.Provider ProviderField.AuthFile -> kind = ProviderKind.ChatGpt
        | _ -> true

    let private mountVisible read =
        let transport = McpTransportKind.read (read (mount MountField.Transport))
        let auth = HttpAuthKind.read (read (mount MountField.Auth))

        function
        | ConfigFieldId.Mount(MountField.Command | MountField.Arguments | MountField.Environment) ->
            transport = McpTransportKind.Stdio
        | ConfigFieldId.Mount(MountField.Url | MountField.Auth) -> transport = McpTransportKind.Http
        | ConfigFieldId.Mount MountField.AuthEnvironment ->
            transport = McpTransportKind.Http && auth = HttpAuthKind.Environment
        | ConfigFieldId.Mount MountField.TokenFile -> transport = McpTransportKind.Http && auth = HttpAuthKind.File
        | _ -> true

    let visible detail read =
        match detail with
        | SettingsDetail.Provider _
        | SettingsDetail.AddProvider _ -> providerVisible read
        | SettingsDetail.Mount _ -> mountVisible read
        | _ -> fun _ -> true

    let private number value =
        value |> Option.map string<int64> |> raw

    let private argText (arg: string) =
        if arg = "" || arg.Contains '\n' || arg.Contains '\r' || arg.StartsWith('"') then
            JsonCodec.encodeToString JsonCodec.string arg
        else
            arg

    let providerNameField = pf ProviderField.Name

    let private providerValues name kind keyEnv keyFile baseUrl authFile =
        [
            providerNameField, name
            pf ProviderField.Kind, kind
            pf ProviderField.KeyEnvironment, raw keyEnv
            pf ProviderField.KeyFile, raw keyFile
            pf ProviderField.BaseUrl, raw baseUrl
            pf ProviderField.AuthFile,
            (if kind = ProviderKind.ChatGpt.key then
                 authFile |> Option.defaultWith AgentDirectory.defaultChatGptAuthPath
             else
                 raw authFile)
        ]

    let savedChatGpt detail (settings: SettingsSnapshot) read =
        match detail with
        | SettingsDetail.Provider(Some name) ->
            (providers settings.config).TryFind name
            |> Option.filter (fun dto ->
                dto.kind = ProviderKind.ChatGpt.key
                && providerValues name dto.kind dto.key_env dto.key_file dto.base_url dto.auth_file
                   |> List.forall (fun (field, value) -> read field = value))
            |> Option.map (fun _ -> name)
        | _ -> None

    let seedValues detail (settings: SettingsSnapshot option) (setup: DraftSetup) =
        match detail, settings |> Option.map _.config with
        | SettingsDetail.Provider original, Some config ->
            let saved = original |> Option.bind (providers config).TryFind

            providerValues
                (raw original)
                (saved |> Option.map _.kind |> Option.defaultValue ProviderKind.OpenAi.key)
                (saved |> Option.bind _.key_env)
                (saved |> Option.bind _.key_file)
                (saved |> Option.bind _.base_url)
                (saved |> Option.bind _.auth_file)
        | SettingsDetail.AddProvider preset, Some config ->
            let configured = providers config

            let rec unused index =
                let candidate =
                    if index = 1 then
                        preset.name
                    else
                        preset.name + "-" + string<int> index

                if configured.ContainsKey candidate then
                    unused (index + 1)
                else
                    candidate

            providerValues (unused 1) preset.kind.key preset.keyEnvironment None preset.baseUrl None
        | SettingsDetail.Model classifier, Some config ->
            let value = if classifier then config.classifier_model else config.model

            [
                modelField ModelField.Provider, (value |> Option.map _.provider |> raw)
                modelField ModelField.Model, (value |> Option.map _.model |> raw)
                modelField ModelField.ReasoningEffort, (value |> Option.bind _.reasoning_effort |> raw)
                modelField ModelField.ReasoningSummary, (value |> Option.bind _.reasoning_summary |> raw)
                modelField ModelField.ContextWindow, (value |> Option.bind _.context_window |> number)
                modelField ModelField.MaxTokens, (value |> Option.bind _.max_tokens |> number)
            ]
        | SettingsDetail.Rules, Some config ->
            [
                for group in ruleGroups ->
                    ConfigFieldId.Rules group, (config.permissions |> Option.bind (rules group) |> listText)
            ]
        | SettingsDetail.Shell, Some config ->
            [
                ConfigFieldId.ShellPassEnv, (config.shell |> Option.bind _.pass_env |> listText)
            ]
        | SettingsDetail.Mount index, Some config ->
            let saved = index |> Option.bind (fun index -> List.tryItem index (mounts config))
            let auth = saved |> Option.bind _.auth

            let transport =
                if (saved |> Option.bind _.url).IsSome then
                    McpTransportKind.Http
                else
                    McpTransportKind.Stdio

            let authKind =
                match auth with
                | Some { env = Some _ } -> HttpAuthKind.Environment
                | Some { file = Some _ } -> HttpAuthKind.File
                | _ -> HttpAuthKind.None

            [
                mount MountField.Prefix, (saved |> Option.map _.prefix |> raw)
                mount MountField.Transport, transport.key
                mount MountField.Required, (saved |> Option.bind _.required |> Option.defaultValue false |> boolText)
                mount MountField.Command, (saved |> Option.bind _.command |> raw)
                mount MountField.Arguments, (saved |> Option.bind _.args |> Option.map (List.map argText) |> listText)
                mount MountField.Environment, (saved |> Option.bind _.env |> listText)
                mount MountField.Url, (saved |> Option.bind _.url |> raw)
                mount MountField.Auth, authKind.key
                mount MountField.AuthEnvironment, (auth |> Option.bind _.env |> raw)
                mount MountField.TokenFile, (auth |> Option.bind _.file |> raw)
            ]
        | SettingsDetail.Hook(group, index), Some config ->
            let value =
                index |> Option.bind (fun index -> List.tryItem index (hookList group config))

            [
                hook HookField.Command, (value |> Option.map _.command |> raw)
                hook HookField.Timeout, (value |> Option.bind _.timeout_ms |> number)
                if group <> HookGroup.Stop then
                    hook HookField.Matcher, (value |> Option.bind _.matcher |> raw)
            ]
        | SettingsDetail.Instructions, _ -> [ ConfigFieldId.Instructions, raw setup.instructions ]
        | _ -> []

    let private providerDto read =
        match providerKind read with
        | ProviderKind.ChatGpt ->
            Ok
                {
                    kind = ProviderKind.ChatGpt.key
                    key_env = None
                    key_file = None
                    base_url = None
                    auth_file = optional (read (pf ProviderField.AuthFile))
                }
        | kind ->
            let keyEnv = optional (read (pf ProviderField.KeyEnvironment))
            let keyFile = optional (read (pf ProviderField.KeyFile))

            match keyEnv, keyFile with
            | Some _, None
            | None, Some _ ->
                Ok
                    {
                        kind = kind.key
                        key_env = keyEnv
                        key_file = keyFile
                        base_url = optional (read (pf ProviderField.BaseUrl))
                        auth_file = None
                    }
            | _ -> Error "Enter either an API key environment variable or a file path."

    let private mountDto read =
        let draft =
            {
                prefix = read (mount MountField.Prefix)
                required = Some(read (mount MountField.Required) = "true")
                auth = None
                command = None
                args = None
                env = None
                url = None
            }

        match McpTransportKind.read (read (mount MountField.Transport)) with
        | McpTransportKind.Http ->
            let auth =
                match HttpAuthKind.read (read (mount MountField.Auth)) with
                | HttpAuthKind.None -> None
                | HttpAuthKind.Environment ->
                    Some
                        {
                            env = Some(read (mount MountField.AuthEnvironment))
                            file = None
                        }
                | HttpAuthKind.File ->
                    Some
                        {
                            env = None
                            file = Some(read (mount MountField.TokenFile))
                        }

            Ok
                { draft with
                    url = Some(read (mount MountField.Url))
                    auth = auth
                }
        | McpTransportKind.Stdio ->
            let argument (value: string) =
                if value.StartsWith('"') then
                    JsonCodec.decodeText JsonCodec.string value |> Result.mapError string
                else
                    Ok value

            let args = read (mount MountField.Arguments)
            let args = if args = "" then [] else lines args

            traverse argument args
            |> Result.map (fun args ->
                { draft with
                    command = Some(read (mount MountField.Command))
                    args = Some args
                    env = Some(entries (read (mount MountField.Environment)))
                })

    let private integer read key label =
        match read key |> optional with
        | None -> Ok None
        | Some value ->
            match Int64.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | true, parsed when parsed > 0L -> Ok(Some parsed)
            | _ -> Error(label + " must be a positive integer.")

    let modelSection classifier =
        if classifier then
            ConfigurationSection.ClassifierModel
        else
            ConfigurationSection.Model

    let private model config read =
        result {
            let provider = read (modelField ModelField.Provider)
            do! check ((providers config).ContainsKey provider) "Choose a configured provider."
            do! check (not (String.IsNullOrWhiteSpace(read (modelField ModelField.Model)))) "Enter a model ID."
            let! window = integer read (modelField ModelField.ContextWindow) "Context window"
            let! tokens = integer read (modelField ModelField.MaxTokens) "Max output tokens"

            match tokens, window with
            | Some tokens, Some window ->
                do! check (tokens < window) "Max output tokens must be below the context window."
            | _ -> ()

            return
                {
                    provider = provider
                    model = read (modelField ModelField.Model)
                    reasoning_effort = optional (read (modelField ModelField.ReasoningEffort))
                    reasoning_summary = optional (read (modelField ModelField.ReasoningSummary))
                    context_window = window
                    max_tokens = tokens
                }
        }

    let replace index value items =
        match index with
        | Some index when index >= 0 && index < List.length items -> List.updateAt index value items
        | Some _ -> items
        | None -> items @ [ value ]

    let providerChanges config original replacement =
        let existing = providers config
        let updated = original |> Option.map existing.Remove |> Option.defaultValue existing

        let updated =
            replacement
            |> Option.map (fun (name, dto) -> updated.Add(name, dto))
            |> Option.defaultValue updated

        let repair (value: ModelDto option) section =
            match value, original with
            | Some value, Some name when value.provider = name ->
                let next = replacement |> Option.map (fun (key, _) -> { value with provider = key })
                if next <> Some value then Some(section next) else None
            | _ -> None

        [
            ConfigurationSection.Providers(Some updated)
            yield! repair config.model ConfigurationSection.Model |> Option.toList
            yield!
                repair config.classifier_model ConfigurationSection.ClassifierModel
                |> Option.toList
        ]

    let hookSection group config items =
        ConfigurationSection.Hooks(Some(setHooks group (Some items) (defaultArg config.hooks emptyHooks)))

    let sections detail config read =
        let single make value = Ok [ make (Some value) ]

        let provider original =
            let name = read (pf ProviderField.Name)

            if original <> Some name && (providers config).ContainsKey name then
                Error "That provider name is already in use."
            else
                providerDto read
                |> Result.map (fun dto -> providerChanges config original (Some(name, dto)))

        match detail with
        | SettingsDetail.Provider original -> provider original
        | SettingsDetail.AddProvider _ when
            providerKind read = ProviderKind.OpenAiCompat
            && String.IsNullOrWhiteSpace(read (pf ProviderField.BaseUrl))
            ->
            Error "Enter the Base URL for this compatible provider."
        | SettingsDetail.AddProvider _ -> provider None
        | SettingsDetail.Model classifier ->
            model config read
            |> Result.map (fun dto -> [ modelSection classifier (Some dto) ])
        | SettingsDetail.Rules ->
            let current = defaultArg config.permissions emptyPermissions

            let updated =
                (current, ruleGroups)
                ||> List.fold (fun value group ->
                    let saved = rules group current
                    let edited = entries (read (ConfigFieldId.Rules group))
                    setRules group (if edited = defaultArg saved [] then saved else Some edited) value)

            single ConfigurationSection.Permissions updated
        | SettingsDetail.Shell ->
            single
                ConfigurationSection.Shell
                {
                    pass_env = Some(entries (read ConfigFieldId.ShellPassEnv))
                }
        | SettingsDetail.Mount index ->
            mountDto read
            |> Result.map (fun value -> [ ConfigurationSection.Mcp(Some(replace index value (mounts config))) ])
        | SettingsDetail.Hook(group, index) ->
            integer read (hook HookField.Timeout) "Timeout"
            |> Result.map (fun timeout ->
                let value =
                    {
                        command = read (hook HookField.Command)
                        timeout_ms = timeout
                        matcher =
                            if group = HookGroup.Stop then
                                None
                            else
                                optional (read (hook HookField.Matcher))
                    }

                [ hookSection group config (replace index value (hookList group config)) ])
        | _ -> Error "This page has no global settings to save."
