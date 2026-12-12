namespace Galatea.Tui

open Galatea.Core
open System
open System.Globalization
open System.IO
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Terminal
open Galatea.Avatar
open Galatea.Protocol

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
                let polarity = if custom.isLight then "light" else "dark"
                custom.name, $"Custom {polarity} VS Code theme · {custom.fileName}"
            | None -> id + " (missing)", "Theme file unavailable."

    let describe themes =
        function
        | SettingChoice.Effort value -> value, ReasoningEffort.description value
        | SettingChoice.Permission PermissionMode.Default -> "Default", "Allow routine work inside the workspace."
        | SettingChoice.Escalation EscalationPolicy.Auto ->
            "Auto", "Classify out-of-scope calls and ask when uncertain."
        | SettingChoice.Escalation EscalationPolicy.Ask -> "Ask", "Ask before out-of-scope calls."
        | SettingChoice.Escalation EscalationPolicy.Deny ->
            "Deny", "Deny requests that need approval and disable questions."
        | SettingChoice.Permission PermissionMode.Plan -> "Plan", "Allow read-only work while planning."
        | SettingChoice.Permission PermissionMode.Bypass ->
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

    let modelValue fallback (avatar: AvatarOptions option) =
        avatar |> Option.map _.Model |> Option.defaultValue fallback

    let applyModel draft (preferences: ClientPreferences) =
        if draft = "" then
            Ok { preferences with avatar = None }
        else
            let options =
                preferences.avatar |> Option.defaultWith (fun () -> defaultsForModel draft)

            AvatarOptions.tryValidate { options with Model = draft }
            |> Result.map (fun valid -> { preferences with avatar = Some valid })

module internal ConfigForms =
    open DetailForms
    open SettingFields

    let private pf = ConfigFieldId.Provider
    let private modelField = ConfigFieldId.Model
    let private mount = ConfigFieldId.Mount
    let private hook = ConfigFieldId.Hook

    let providerKind read =
        read (pf ProviderField.Kind)
        |> ProviderKind.tryParse
        |> Result.defaultValue ProviderKind.OpenAi

    let emptyHooks =
        {
            pre_tool_use = None
            post_tool_use = None
            stop = None
        }

    let private rules group (permissions: PermissionsDto) =
        match group with
        | RuleGroup.Allow -> permissions.allow
        | RuleGroup.Ask -> permissions.ask
        | RuleGroup.Deny -> permissions.deny

    let private ruleGroups = [ RuleGroup.Allow; RuleGroup.Ask; RuleGroup.Deny ]

    let private setRules group value (permissions: PermissionsDto) =
        match group with
        | RuleGroup.Allow -> { permissions with allow = value }
        | RuleGroup.Ask -> { permissions with ask = value }
        | RuleGroup.Deny -> { permissions with deny = value }

    let private classifierFields =
        [ ClassifierField.Environment; ClassifierField.Allow; ClassifierField.Block ]

    let private classifierEntries field (permissions: PermissionsDto) =
        match field with
        | ClassifierField.Environment -> permissions.classifier_environment
        | ClassifierField.Allow -> permissions.classifier_allow
        | ClassifierField.Block -> permissions.classifier_block

    let permissionCounts permissions =
        let count fields values =
            fields
            |> List.sumBy (fun field -> defaultArg (values field permissions) [] |> List.length)

        count ruleGroups rules, count classifierFields classifierEntries

    let private setClassifierEntries permissions (field, entries) =
        match field with
        | ClassifierField.Environment ->
            { permissions with
                classifier_environment = entries
            }
        | ClassifierField.Allow ->
            { permissions with
                classifier_allow = entries
            }
        | ClassifierField.Block ->
            { permissions with
                classifier_block = entries
            }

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

    let mounts (config: ConfigDto) = defaultArg config.mcp []

    let savedMount index config =
        index |> Option.bind (fun index -> List.tryItem index (mounts config))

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
            |> Option.map _.kind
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

    let reconcileSummary (settings: SettingsSnapshot option) (panel: ClientPanel) =
        match panel.state, settings with
        | PanelPage.SettingsDetail { detail = SettingsDetail.Model _ }, Some settings ->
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
            let kinds =
                [
                    ProviderKind.OpenAi
                    ProviderKind.OpenAiCompat
                    ProviderKind.Anthropic
                    ProviderKind.ChatGpt
                ]

            [
                text (pf ProviderField.Name) "Provider name"
                choice (pf ProviderField.Kind) "Dialect" (kinds |> List.map _.key |> options)
                text (pf ProviderField.KeyEnvironment) "API key environment variable"
                text (pf ProviderField.KeyFile) "API key file path"
                text (pf ProviderField.BaseUrl) "Base URL"
                text (pf ProviderField.AuthFile) "Auth file"
            ]
        | SettingsDetail.Model _ ->
            [
                let names = providerChoices settings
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

                let choices =
                    settings
                    |> Option.map (fun snapshot -> summaryChoices snapshot.config current)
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
                for field in classifierFields ->
                    multiline (ConfigFieldId.Classifier field) (field.label + " · one per line")
            ]
        | SettingsDetail.Shell -> [ multiline ConfigFieldId.ShellPassEnv "Environment names · one per line" ]
        | SettingsDetail.Mount _ ->
            [
                text (mount MountField.Prefix) "Prefix"
                choice (mount MountField.Transport) "Transport" (options [ "stdio"; "http" ])
                toggle (mount MountField.Required) "Required"
                toggle (mount MountField.ReadOnly) "Trust as read-only"
                text (mount MountField.Command) "Command"
                multiline (mount MountField.Arguments) "Arguments · one per line"
                multiline (mount MountField.Environment) "Environment names · one per line"
                text (mount MountField.Url) "URL"
                choice
                    (mount MountField.Auth)
                    "Authentication"
                    [ "none", "None"; "env", "Environment"; "file", "Token file" ]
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
        let transport = read (mount MountField.Transport)
        let auth = read (mount MountField.Auth)

        function
        | ConfigFieldId.Mount(MountField.Command | MountField.Arguments | MountField.Environment) -> transport = "stdio"
        | ConfigFieldId.Mount(MountField.Url | MountField.Auth) -> transport = "http"
        | ConfigFieldId.Mount MountField.AuthEnvironment -> transport = "http" && auth = "env"
        | ConfigFieldId.Mount MountField.TokenFile -> transport = "http" && auth = "file"
        | _ -> true

    let visible detail read =
        match detail with
        | SettingsDetail.Provider _
        | SettingsDetail.AddProvider _ -> providerVisible read
        | SettingsDetail.Mount _ -> mountVisible read
        | _ -> fun _ -> true

    let private number value = mapRaw value string<int64>

    let private quotedLine (value: string) =
        if
            value = ""
            || value.Contains '\n'
            || value.ReplaceLineEndings("\n") <> value
            || value.TrimStart().StartsWith('"')
        then
            JsonCodec.encodeToString JsonCodec.string value
        else
            value

    let private parseQuotedLine (value: string) =
        if value.StartsWith('"') then
            JsonCodec.decodeText JsonCodec.string value |> Result.mapError string
        else
            Ok value

    let private quotedLinesText = Option.map (List.map quotedLine) >> listText

    let providerNameField = pf ProviderField.Name

    let private providerValues defaultChatGptAuthPath name (kind: ProviderKind) keyEnv keyFile baseUrl authFile =
        [
            providerNameField, name
            pf ProviderField.Kind, kind.key
            pf ProviderField.KeyEnvironment, raw keyEnv
            pf ProviderField.KeyFile, raw keyFile
            pf ProviderField.BaseUrl, raw baseUrl
            pf ProviderField.AuthFile,
            (if kind = ProviderKind.ChatGpt then
                 defaultArg authFile defaultChatGptAuthPath
             else
                 raw authFile)
        ]

    let savedChatGpt defaultChatGptAuthPath detail (settings: SettingsSnapshot) read =
        match detail with
        | SettingsDetail.Provider(Some name) ->
            (providers settings.config).TryFind name
            |> Option.filter (fun dto ->
                dto.kind = ProviderKind.ChatGpt
                && providerValues
                    defaultChatGptAuthPath
                    name
                    dto.kind
                    dto.key_env
                    dto.key_file
                    dto.base_url
                    dto.auth_file
                   |> List.forall (fun (field, value) -> read field = value))
            |> Option.map (fun _ -> name)
        | _ -> None

    let seedValues defaultChatGptAuthPath detail (settings: SettingsSnapshot option) (setup: SessionSetup) =
        match detail, settings |> Option.map _.config with
        | SettingsDetail.Provider original, Some config ->
            let saved = original |> Option.bind (providers config).TryFind

            providerValues
                defaultChatGptAuthPath
                (raw original)
                (saved |> Option.map _.kind |> Option.defaultValue ProviderKind.OpenAi)
                (saved |> Option.bind _.key_env)
                (saved |> Option.bind _.key_file)
                (saved |> Option.bind _.base_url)
                (saved |> Option.bind _.auth_file)
        | SettingsDetail.AddProvider preset, Some config ->
            providerValues
                defaultChatGptAuthPath
                (ProviderPresets.unusedName preset.name (providers config))
                preset.kind
                preset.keyEnvironment
                None
                preset.baseUrl
                None
        | SettingsDetail.Model classifier, Some config ->
            let value = if classifier then config.classifier_model else config.model
            let readText = bindRaw value

            [
                modelField ModelField.Provider, mapRaw value _.provider
                modelField ModelField.Model, mapRaw value _.model
                modelField ModelField.ReasoningEffort, readText _.reasoning_effort
                modelField ModelField.ReasoningSummary, readText (_.reasoning_summary >> Option.map _.key)
                modelField ModelField.ContextWindow, (value |> Option.bind _.context_window |> number)
                modelField ModelField.MaxTokens, (value |> Option.bind _.max_tokens |> number)
            ]
        | SettingsDetail.Rules, Some config ->
            [
                for group in ruleGroups ->
                    ConfigFieldId.Rules group, (config.permissions |> Option.bind (rules group) |> listText)
                for field in classifierFields ->
                    ConfigFieldId.Classifier field,
                    (config.permissions |> Option.bind (classifierEntries field) |> quotedLinesText)
            ]
        | SettingsDetail.Shell, Some config ->
            [
                ConfigFieldId.ShellPassEnv, (config.shell |> Option.bind _.pass_env |> listText)
            ]
        | SettingsDetail.Mount index, Some config ->
            let saved = savedMount index config
            let auth = saved |> Option.bind _.auth
            let readText = bindRaw saved

            let transport =
                match saved with
                | Some(McpMountDto.Http _) -> "http"
                | _ -> "stdio"

            let authKind =
                match auth with
                | Some(CredentialSource.Environment _) -> "env"
                | Some(CredentialSource.File _) -> "file"
                | None -> "none"

            [
                mount MountField.Prefix, mapRaw saved _.prefix
                mount MountField.Transport, transport
                mount MountField.Required, (saved |> Option.bind _.required |> Option.defaultValue false |> boolText)
                mount MountField.ReadOnly, (saved |> Option.bind _.read_only |> Option.defaultValue false |> boolText)
                mount MountField.Command, readText _.command
                mount MountField.Arguments, (saved |> Option.bind _.args |> quotedLinesText)
                mount MountField.Environment, (saved |> Option.bind _.env |> listText)
                mount MountField.Url, readText _.url
                mount MountField.Auth, authKind
                mount MountField.AuthEnvironment, bindRaw auth CredentialSource.environment
                mount MountField.TokenFile, bindRaw auth CredentialSource.file
            ]
        | SettingsDetail.Hook(group, index), Some config ->
            let value =
                index |> Option.bind (fun index -> List.tryItem index (hookList group config))

            [
                hook HookField.Command, mapRaw value _.command
                hook HookField.Timeout, (value |> Option.bind _.timeout_ms |> number)
                if group <> HookGroup.Stop then
                    hook HookField.Matcher, bindRaw value _.matcher
            ]
        | SettingsDetail.Instructions, _ -> [ ConfigFieldId.Instructions, raw setup.instructions ]
        | _ -> []

    let private providerDto read =
        let optionalField = pf >> read >> optional

        match ApiKeyDialect.tryOfKind (providerKind read) with
        | None -> Ok(ProviderDto.ChatGpt(optionalField ProviderField.AuthFile))
        | Some dialect ->
            let keyEnv = optionalField ProviderField.KeyEnvironment
            let keyFile = optionalField ProviderField.KeyFile
            let endpoint = optionalField ProviderField.BaseUrl

            CredentialSource.tryOfFields keyEnv keyFile
            |> Result.map (fun source -> ProviderDto.ApiKey(dialect, endpoint, source))
            |> Result.mapError (fun _ -> "Enter either an API key environment variable or a file path.")

    let private mountDto (saved: McpMountDto option) read =
        let field = read << mount
        let prefix = field MountField.Prefix
        let required = Some(field MountField.Required = "true")
        let readOnly = Some(field MountField.ReadOnly = "true")

        match field MountField.Transport with
        | "http" ->
            let auth =
                match field MountField.Auth with
                | "env" -> Some(CredentialSource.Environment(field MountField.AuthEnvironment))
                | "file" -> Some(CredentialSource.File(field MountField.TokenFile))
                | _ -> None

            let headers = saved |> Option.bind _.headers
            Ok(McpMountDto.Http(prefix, required, readOnly, field MountField.Url, auth, headers))
        | _ ->
            let args = field MountField.Arguments
            let args = if args = "" then [] else lines args

            traverse parseQuotedLine args
            |> Result.map (fun args ->
                McpMountDto.Stdio(
                    prefix,
                    required,
                    readOnly,
                    field MountField.Command,
                    Some args,
                    Some(entries (field MountField.Environment))
                ))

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
        let field = read << modelField
        let optionalField = field >> optional

        result {
            let provider = field ModelField.Provider
            do! check ((providers config).ContainsKey provider) "Choose a configured provider."
            let model = field ModelField.Model
            do! check (not (String.IsNullOrWhiteSpace model)) "Enter a model ID."
            let! window = integer field ModelField.ContextWindow "Context window"
            let! tokens = integer field ModelField.MaxTokens "Max output tokens"

            match tokens, window with
            | Some tokens, Some window ->
                do! check (tokens < window) "Max output tokens must be below the context window."
            | _ -> ()

            let! summary =
                optionalField ModelField.ReasoningSummary
                |> traverseOption (fun value ->
                    ReasoningSummary.tryOfKey value |> ofOption "Choose a reasoning summary.")

            return
                {
                    provider = provider
                    model = model
                    reasoning_effort = optionalField ModelField.ReasoningEffort
                    reasoning_summary = summary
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
            let current = defaultArg config.permissions PermissionsDto.empty

            let updated =
                (current, ruleGroups)
                ||> List.fold (fun value group ->
                    let saved = rules group current
                    let edited = entries (read (ConfigFieldId.Rules group))
                    setRules group (if edited = defaultArg saved [] then saved else Some edited) value)

            classifierFields
            |> traverse (fun field ->
                let saved = classifierEntries field current
                let edited = read (ConfigFieldId.Classifier field)

                if edited = quotedLinesText saved then
                    Ok(field, saved)
                else
                    entries edited
                    |> List.map (fun value -> parseQuotedLine value |> Result.defaultValue value)
                    |> PermissionsDto.validateClassifierEntries field.key
                    |> Result.map (fun values -> field, Some values))
            |> Result.bind (
                List.fold setClassifierEntries updated
                >> single ConfigurationSection.Permissions
            )
        | SettingsDetail.Shell ->
            single
                ConfigurationSection.Shell
                {
                    pass_env = Some(entries (read ConfigFieldId.ShellPassEnv))
                }
        | SettingsDetail.Mount index ->
            mountDto (savedMount index config) read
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
