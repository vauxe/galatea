namespace Galatea.Tui

open System
open System.Globalization
open System.IO
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow
open Galatea.Protocol
open Galatea.Terminal

[<RequireQualifiedAccess>]
type internal DetailInput =
    | Text
    | Multiline
    | Choices of (string * string) list
    | Path

type internal DetailField =
    { key: string
      label: string
      value: string
      input: DetailInput }

module internal DetailForms =
    let text key label value =
        { key = key
          label = label
          value = value
          input = DetailInput.Text }

    let multiline key label value =
        { text key label value with
            input = DetailInput.Multiline }

    let path key label value =
        { text key label value with
            input = DetailInput.Path }

    let choice key label value choices =
        { text key label value with
            input = DetailInput.Choices choices }

    let private options values =
        values |> List.map (fun value -> value, value)

    let private toggle key label value =
        choice key label value (options [ "false"; "true" ])

    let private raw value = defaultArg value ""

    let private number value =
        value |> Option.map string<int64> |> raw

    let private boolText value = if value then "true" else "false"
    let private optional value = if value = "" then None else Some value
    let private listText = Option.defaultValue [] >> String.concat "\n"

    let private lines (value: string) =
        value.ReplaceLineEndings("\n").Split('\n') |> Array.toList

    let private entries value =
        lines value |> List.map _.Trim() |> List.filter ((<>) "")

    let modes =
        [ SessionPermissionMode.Auto
          SessionPermissionMode.Ask
          SessionPermissionMode.Bypass ]

    let private modeChoices = modes |> List.map (fun mode -> mode.key, mode.key)

    let private mode value =
        modes |> List.find (fun mode -> mode.key = value)

    let private toolsFields tools =
        [ choice
              "tools-mode"
              "Allowed tools"
              (if Option.isSome tools then "list" else "all")
              [ "all", "Default"; "list", "Explicit list (empty for chat only)" ]
          multiline "tools" "Tool names · one per line" (listText tools) ]

    let toolsLabel =
        function
        | None -> "Default"
        | Some [] -> "Chat only"
        | Some tools -> sprintf "%d selected" (List.length tools)

    let tools read =
        if read "tools-mode" = "list" then
            Some(entries (read "tools"))
        else
            None

    let emptyPermissions =
        { mode = None
          allow = None
          ask = None
          deny = None }

    let emptyHooks =
        { pre_tool_use = None
          post_tool_use = None
          stop = None }

    let ruleKey =
        function
        | RuleGroup.Allow -> "allow"
        | RuleGroup.Ask -> "ask"
        | RuleGroup.Deny -> "deny"

    let rules group (permissions: PermissionsDto) =
        match group with
        | RuleGroup.Allow -> permissions.allow
        | RuleGroup.Ask -> permissions.ask
        | RuleGroup.Deny -> permissions.deny

    let setRules group value (permissions: PermissionsDto) =
        match group with
        | RuleGroup.Allow -> { permissions with allow = value }
        | RuleGroup.Ask -> { permissions with ask = value }
        | RuleGroup.Deny -> { permissions with deny = value }

    let hookKey =
        function
        | HookGroup.PreToolUse -> "pre_tool_use"
        | HookGroup.PostToolUse -> "post_tool_use"
        | HookGroup.Stop -> "stop"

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

    let hookList group (config: ConfigDto) =
        defaultArg (config.hooks |> Option.bind (hooks group)) []

    let private modelFields (value: ModelDto option) =
        [ text "provider" "Provider" (value |> Option.map _.provider |> raw)
          text "model" "Model" (value |> Option.map _.model |> raw)
          text "reasoning-effort" "Reasoning effort" (value |> Option.bind _.reasoning_effort |> raw)
          text "context-window" "Context window" (value |> Option.bind _.context_window |> number)
          text "max-tokens" "Max output tokens" (value |> Option.bind _.max_tokens |> number) ]

    let private argText (arg: string) =
        if arg = "" || arg.Contains '\n' || arg.Contains '\r' || arg.StartsWith('"') then
            HostJson.serialize arg
        else
            arg

    let settingsFields (detail: SettingsDetail) (settings: SettingsSnapshot option) (setup: SessionSetup) =
        let config = settings |> Option.map _.config

        match detail, config with
        | SettingsDetail.Provider original, Some config ->
            let saved = original |> Option.bind (providers config).TryFind

            [ text "name" "Provider name" (raw original)
              choice
                  "kind"
                  "Dialect"
                  (saved |> Option.map _.kind |> Option.defaultValue "openai")
                  (options [ "openai"; "openai-compat"; "anthropic"; "chatgpt" ])
              text "key-env" "API key environment variable" (saved |> Option.bind _.key_env |> raw)
              text "base-url" "Base URL" (saved |> Option.bind _.base_url |> raw)
              path "auth-file" "Auth file" (saved |> Option.bind _.auth_file |> raw) ]
        | SettingsDetail.Model classifier, Some config ->
            modelFields (if classifier then config.classifier_model else config.model)
        | SettingsDetail.PermissionsMode, Some config ->
            [ choice
                  "permission-mode"
                  "Permission mode"
                  (config.permissions |> Option.bind _.mode |> Option.defaultValue "auto")
                  modeChoices ]
        | SettingsDetail.Rules group, Some config ->
            [ multiline "rules" "Rules · one per line" (config.permissions |> Option.bind (rules group) |> listText) ]
        | SettingsDetail.Shell, Some config ->
            [ multiline
                  "pass-env"
                  "Environment names · one per line"
                  (config.shell |> Option.bind _.pass_env |> listText) ]
        | SettingsDetail.Mount index, Some config ->
            let saved = index |> Option.bind (fun index -> List.tryItem index (mounts config))
            let auth = saved |> Option.bind _.auth

            let transport =
                if (saved |> Option.bind _.url).IsSome then
                    "http"
                else
                    "stdio"

            let authKind =
                match auth with
                | Some { env = Some _ } -> "env"
                | Some { file = Some _ } -> "file"
                | _ -> "none"

            [ text "prefix" "Prefix" (saved |> Option.map _.prefix |> raw)
              choice "transport" "Transport" transport (options [ "stdio"; "http" ])
              toggle "required" "Required" (saved |> Option.bind _.required |> Option.defaultValue false |> boolText)
              text "command" "Command" (saved |> Option.bind _.command |> raw)
              multiline
                  "args"
                  "Arguments · one per line"
                  (saved |> Option.bind _.args |> Option.map (List.map argText) |> listText)
              multiline "env" "Environment names · one per line" (saved |> Option.bind _.env |> listText)
              text "url" "URL" (saved |> Option.bind _.url |> raw)
              choice "auth" "Authentication" authKind [ "none", "None"; "env", "Environment"; "file", "Token file" ]
              text "auth-env" "Token environment variable" (auth |> Option.bind _.env |> raw)
              path "token-file" "Token file" (auth |> Option.bind _.file |> raw) ]
        | SettingsDetail.Hook(group, index), Some config ->
            let value =
                index |> Option.bind (fun index -> List.tryItem index (hookList group config))

            [ text "command" "Command" (value |> Option.map _.command |> raw)
              text "timeout" "Timeout (ms)" (value |> Option.bind _.timeout_ms |> number)
              if group <> HookGroup.Stop then
                  text "matcher" "Matcher" (value |> Option.bind _.matcher |> raw) ]
        | SettingsDetail.Instructions, _ -> [ multiline "instructions" "Instructions" (raw setup.instructions) ]
        | SettingsDetail.SessionTools, _ -> toolsFields setup.tools
        | _ -> []

    let profileFields (profile: Profile option) =
        [ if profile.IsNone then
              text "name" "Name" ""
          text "display-name" "Display name" (profile |> Option.bind _.display_name |> raw)
          text "provider" "Provider" (profile |> Option.bind _.provider |> raw)
          text "model" "Model" (profile |> Option.bind _.model |> raw)
          text "reasoning-effort" "Reasoning effort" (profile |> Option.bind _.reasoning_effort |> raw)
          choice
              "permission-mode"
              "Permission mode"
              (profile |> Option.bind _.permission_mode |> Option.map _.key |> raw)
              (("", "Inherit") :: modeChoices)
          yield! toolsFields (profile |> Option.bind _.tools)
          choice
              "raw-prompt"
              "Raw prompt"
              (profile |> Option.bind _.raw_prompt |> Option.map boolText |> raw)
              ([ "", "Inherit" ] @ options [ "false"; "true" ])
          multiline "system-prompt" "System prompt" (profile |> Option.map _.system_prompt |> raw) ]

    let seed fields (panel: ClientPanel) =
        { panel with
            editors =
                fields
                |> List.map (fun field -> PanelField.Detail field.key, TextEditor field.value)
                |> Map.ofList }

    let read panel key =
        ClientEditors.pageText panel (PanelField.Detail key) ""

    let visible read (field: DetailField) =
        match field.key with
        | "key-env"
        | "base-url" -> read "kind" <> "chatgpt"
        | "auth-file" -> read "kind" = "chatgpt"
        | "command"
        | "args"
        | "env" -> read "transport" <> "http"
        | "url"
        | "auth" -> read "transport" = "http"
        | "auth-env" -> read "transport" = "http" && read "auth" = "env"
        | "token-file" -> read "transport" = "http" && read "auth" = "file"
        | "tools" -> read "tools-mode" = "list"
        | _ -> true

    let profile original read =
        { name = original |> Option.defaultWith (fun () -> read "name")
          display_name = optional (read "display-name")
          provider = optional (read "provider")
          model = optional (read "model")
          reasoning_effort = optional (read "reasoning-effort")
          permission_mode = optional (read "permission-mode") |> Option.map mode
          tools = tools read
          raw_prompt = optional (read "raw-prompt") |> Option.map ((=) "true")
          system_prompt = read "system-prompt" }
        |> Profile.validate

    [<RequireQualifiedAccess>]
    type private ApiDialect =
        | OpenAi
        | OpenAiCompat
        | Anthropic

    [<RequireQualifiedAccess>]
    type private ProviderDraft =
        | ApiKey of ApiDialect * keyEnv: string * baseUrl: string option
        | ChatGpt of authFile: string option

    [<RequireQualifiedAccess>]
    type private HttpAuth =
        | None
        | Environment of string
        | File of string

    [<RequireQualifiedAccess>]
    type private MountDraft =
        | Stdio of command: string * args: string list * env: string list
        | Http of url: string * auth: HttpAuth

    let private providerDraft read =
        let api kind =
            ProviderDraft.ApiKey(kind, read "key-env", optional (read "base-url"))

        match read "kind" with
        | "chatgpt" -> ProviderDraft.ChatGpt(optional (read "auth-file"))
        | "anthropic" -> api ApiDialect.Anthropic
        | "openai-compat" -> api ApiDialect.OpenAiCompat
        | _ -> api ApiDialect.OpenAi

    let private providerDto =
        function
        | ProviderDraft.ChatGpt file ->
            { kind = ProviderKind.ChatGpt.key
              key_env = None
              base_url = None
              auth_file = file }
        | ProviderDraft.ApiKey(dialect, key, url) ->
            let kind =
                match dialect with
                | ApiDialect.OpenAi -> ProviderKind.OpenAi
                | ApiDialect.OpenAiCompat -> ProviderKind.OpenAiCompat
                | ApiDialect.Anthropic -> ProviderKind.Anthropic

            { kind = kind.key
              key_env = Some key
              base_url = url
              auth_file = None }

    let private mountDraft read =
        let argument (value: string) =
            if value.StartsWith('"') then
                StrictJson.decode<string> value
            else
                Ok value

        if read "transport" = "http" then
            let auth =
                match read "auth" with
                | "env" -> HttpAuth.Environment(read "auth-env")
                | "file" -> HttpAuth.File(read "token-file")
                | _ -> HttpAuth.None

            Ok(MountDraft.Http(read "url", auth))
        else
            let args = read "args"
            let args = if args = "" then [] else lines args

            traverse argument args
            |> Result.map (fun args -> MountDraft.Stdio(read "command", args, entries (read "env")))

    let private mountDto prefix required =
        let draft =
            { prefix = prefix
              required = Some required
              auth = None
              command = None
              args = None
              env = None
              url = None }

        function
        | MountDraft.Stdio(command, args, env) ->
            { draft with
                command = Some command
                args = Some args
                env = Some env }
        | MountDraft.Http(url, auth) ->
            let auth =
                match auth with
                | HttpAuth.None -> None
                | HttpAuth.Environment name -> Some { env = Some name; file = None }
                | HttpAuth.File path -> Some { env = None; file = Some path }

            { draft with
                url = Some url
                auth = auth }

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
            let provider = read "provider"
            do! check ((providers config).ContainsKey provider) "Choose a configured provider."
            do! check (not (String.IsNullOrWhiteSpace(read "model"))) "Enter a model ID."
            let! window = integer read "context-window" "Context window"
            let! tokens = integer read "max-tokens" "Max output tokens"

            match tokens, window with
            | Some tokens, Some window ->
                do! check (tokens < window) "Max output tokens must be below the context window."
            | _ -> ()

            return
                { provider = provider
                  model = read "model"
                  reasoning_effort = optional (read "reasoning-effort")
                  context_window = window
                  max_tokens = tokens }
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

        [ ConfigurationSection.Providers(Some updated)
          yield! repair config.model ConfigurationSection.Model |> Option.toList
          yield!
              repair config.classifier_model ConfigurationSection.ClassifierModel
              |> Option.toList ]

    let hookSection group config items =
        ConfigurationSection.Hooks(Some(setHooks group (Some items) (defaultArg config.hooks emptyHooks)))

    let sections detail config read =
        let single make value = Ok [ make (Some value) ]

        match detail with
        | SettingsDetail.Provider original ->
            let name = read "name"

            if original <> Some name && (providers config).ContainsKey name then
                Error "That provider name is already in use."
            else
                Ok(providerChanges config original (Some(name, providerDraft read |> providerDto)))
        | SettingsDetail.Model classifier ->
            model config read
            |> Result.map (fun dto -> [ modelSection classifier (Some dto) ])
        | SettingsDetail.PermissionsMode ->
            single
                ConfigurationSection.Permissions
                { defaultArg config.permissions emptyPermissions with
                    mode = Some(read "permission-mode") }
        | SettingsDetail.Rules group ->
            single
                ConfigurationSection.Permissions
                (setRules group (Some(entries (read "rules"))) (defaultArg config.permissions emptyPermissions))
        | SettingsDetail.Shell -> single ConfigurationSection.Shell { pass_env = Some(entries (read "pass-env")) }
        | SettingsDetail.Mount index ->
            mountDraft read
            |> Result.map (fun draft ->
                let value = mountDto (read "prefix") (read "required" = "true") draft
                [ ConfigurationSection.Mcp(Some(replace index value (mounts config))) ])
        | SettingsDetail.Hook(group, index) ->
            integer read "timeout" "Timeout"
            |> Result.map (fun timeout ->
                let value =
                    { command = read "command"
                      timeout_ms = timeout
                      matcher =
                        if group = HookGroup.Stop then
                            None
                        else
                            optional (read "matcher") }

                [ hookSection group config (replace index value (hookList group config)) ])
        | _ -> Error "This page has no global settings to save."

    let channelFields (snapshot: ChannelSnapshot option) =
        [ text "title" "Title" (snapshot |> Option.map _.title |> raw)
          text
              "ttl"
              "Relay budget (1–32)"
              (snapshot
               |> Option.map _.ttl_budget
               |> Option.defaultValue ChannelLimits.defaultTtl
               |> string<int>)
          for channel in Option.toList snapshot do
              toggle "archived" "Archived" (boolText channel.archived) ]

    let channelMemberFields source workdir =
        [ match source with
          | ChannelMemberSource.Human -> text "handle" "Human handle" ""
          | ChannelMemberSource.Session ->
              text "session" "Open root Session ID" ""
              text "handle" "Handle (optional)" ""
          | ChannelMemberSource.Profile ->
              text "profile" "Profile" ""
              path "channel-workdir" "Working directory" workdir
              text "handle" "Handle (optional)" ""
              text "provider" "Provider override" ""
              text "model" "Model override" ""
              text "effort" "Reasoning effort override" "" ]

    let channelValues panel =
        result {
            let! title = ChannelLimits.title ((read panel "title").Trim())

            let! ttl =
                match Int32.TryParse(read panel "ttl", NumberStyles.Integer, CultureInfo.InvariantCulture) with
                | true, value -> ChannelLimits.ttl value
                | _ -> Error "Relay budget must be an integer between 1 and 32."

            return title, ttl, read panel "archived" = "true"
        }

    let channelMember source panel (sessions: Map<string, SessionSnapshot>) =
        let value key = (read panel key).Trim()
        let handle = value "handle" |> optional

        result {
            for name in Option.toList handle do
                let! _ = CollaborationChecks.handle "Handle" name
                ()

            match source with
            | ChannelMemberSource.Human ->
                let! name = handle |> ofOption "Enter a human handle."
                return ChannelMemberSpec.Human name
            | ChannelMemberSource.Session ->
                let sid = value "session"

                let openRoot =
                    sessions.TryFind sid
                    |> Option.exists (fun s -> s.parent.IsNone && s.state <> SessionRunState.Closed)

                do! check openRoot "Choose an open root Session."
                return ChannelMemberSpec.Session(sid, handle)
            | ChannelMemberSource.Profile ->
                let! name = CollaborationChecks.profileName "Profile" (value "profile")
                let directory = value "channel-workdir"
                do! check (System.IO.Path.IsPathFullyQualified directory) "Choose a working directory."

                let provider, model, effort =
                    value "provider" |> optional, value "model" |> optional, value "effort" |> optional

                do! RequestChecks.modelOptions provider model effort
                return ChannelMemberSpec.Profile(name, directory, handle, provider, model, effort)
        }
