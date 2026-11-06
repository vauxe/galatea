namespace Galatea.App

open System
open System.IO
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

type DelegationPreset =
    { model: string option
      reasoningEffort: string option
      tools: string list option
      workingDirectory: string option }

type HostConfiguration =
    { context: ContextPolicy
      model: ProviderConfiguration
      presets: Map<string, DelegationPreset>
      maxClients: int
      limits: ExecutionLimits
      historyBytes: int64 option
      contentBytes: int64 option
      operationTimeout: TimeSpan
      inlineResultBytes: int64
      notesRoot: string option
      localRoot: string option
      localEnabled: bool
      localExcluded: string list
      mcp: McpMountOptions list
      sandbox: DockerSandboxConfig option
      toolAccess: Map<string, ToolAccess>
      hostExecution: bool
      approvalMode: ApprovalMode
      reviewLimits: ApprovalLimits
      plugins: string list }

module Config =

    let private fields names (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            invalidOp "Configuration section must be an object."

        for field in value.EnumerateObject() do
            if not (List.contains field.Name names) then
                invalidOp ("Unknown configuration field: " + field.Name)

    let private optional root name = JsonValue.field root name
    let private text root name = JsonValue.optionalString root name

    let private number root name fallback =
        match optional root name with
        | None -> fallback
        | Some value ->
            match value.TryGetInt64() with
            | true, number when number > 0L -> number
            | _ -> invalidOp (name + " must be a positive integer.")

    let private integer root name fallback =
        let number = number root name (int64 fallback)

        if number > int64 Int32.MaxValue then
            invalidOp (name + " exceeds the supported integer range.")

        int number

    let private flag root name fallback =
        optional root name |> Option.map _.GetBoolean() |> Option.defaultValue fallback

    let private required root name =
        text root name
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.defaultWith (fun () -> invalidOp (name + " is required."))

    let parse raw =
        try
            let root =
                MachineJson.parseObject "configuration" raw |> Result.defaultWith invalidOp

            fields
                [ "model"
                  "limits"
                  "tools"
                  "mcp"
                  "sandbox"
                  "plugins"
                  "compaction"
                  "presets" ]
                root

            let model = root.GetProperty("model")

            fields
                [ "kind"
                  "model"
                  "base_url"
                  "key_env"
                  "auth_file"
                  "max_tokens"
                  "context_window"
                  "reasoning_effort"
                  "max_concurrent_turns"
                  "capabilities" ]
                model

            let kind = required model "kind" |> ProviderKind.ofKey

            let stub = kind = ProviderKind.Stub
            let subscription = ProviderKind.isSubscription kind

            let key =
                if stub || subscription then
                    None
                else
                    Some(required model "key_env")

            key
            |> Option.iter (fun name ->
                if
                    name
                    |> Seq.exists (fun character -> not (Char.IsAsciiLetterOrDigit character || character = '_'))
                then
                    invalidOp "key_env must name an environment variable.")

            let auth =
                if subscription then
                    Some(text model "auth_file" |> Option.defaultWith ChatGptCredentials.defaultAuthPath)
                else
                    None

            auth
            |> Option.iter (fun path ->
                if not (Path.IsPathFullyQualified path) then
                    invalidOp "auth_file must be absolute.")

            if (stub || subscription) && (optional model "key_env").IsSome then
                invalidOp "This model does not use key_env."

            if not subscription && (optional model "auth_file").IsSome then
                invalidOp "This model does not use auth_file."

            let baseUrl =
                text model "base_url" |> Option.defaultValue (ProviderKind.defaultBaseUrl kind)

            let uri = Uri(baseUrl, UriKind.Absolute)

            if
                (uri.Scheme <> "http" && uri.Scheme <> "https")
                || uri.UserInfo <> ""
                || uri.Query <> ""
                || uri.Fragment <> ""
            then
                invalidOp "base_url must be an HTTP(S) endpoint without credentials, query, or fragment."

            if subscription && baseUrl.TrimEnd('/') <> ChatGptOAuth.resource then
                invalidOp
                    "openai-chatgpt requires https://api.openai.com/v1; private Codex and custom endpoints are not supported."

            let chat = ProviderKind.dialect kind = "chat"
            let defaults = ProviderKind.defaultCapabilities kind

            let capabilities =
                match optional model "capabilities" with
                | None -> defaults
                | Some value ->
                    fields
                        [ "image_input"
                          "image_detail_original"
                          "unified_image_budget"
                          "websockets"
                          "adaptive_thinking"
                          "parallel_tool_calls"
                          "strict_schema"
                          "reasoning_replay"
                          "reasoning_field"
                          "reasoning_summary" ]
                        value

                    let replay =
                        match text value "reasoning_replay" with
                        | None -> defaults.reasoningReplay
                        | Some "none" -> ReasoningReplay.None
                        | Some "same_model" -> ReasoningReplay.SameModel
                        | Some "always" -> ReasoningReplay.Always
                        | _ -> invalidOp "Unknown reasoning replay rule."

                    let summary =
                        match text value "reasoning_summary" with
                        | None -> defaults.reasoningSummary
                        | Some "none" -> ReasoningSummary.Disabled
                        | Some name when chat && not (String.IsNullOrWhiteSpace name) -> ReasoningSummary.ChatField name
                        | Some("summary" | "summarized") when kind = ProviderKind.Anthropic ->
                            ReasoningSummary.Summarized
                        | Some name when kind = ProviderKind.Responses || kind = ProviderKind.ChatGpt ->
                            match name with
                            | "summary"
                            | "auto" -> ReasoningSummary.Auto
                            | "concise" -> ReasoningSummary.Concise
                            | "detailed" -> ReasoningSummary.Detailed
                            | _ -> invalidOp "Responses reasoning_summary must be auto, concise, detailed, or none."
                        | _ -> invalidOp "Unsupported reasoning_summary for this provider."

                    let field = text value "reasoning_field" |> Option.orElse defaults.reasoningField

                    field
                    |> Option.iter (fun value ->
                        if not (List.contains value [ "reasoning"; "reasoning_content" ]) then
                            invalidOp "Unsupported Chat reasoning field.")

                    if not chat && field.IsSome then
                        invalidOp "reasoning_field is only supported by Chat providers."

                    if chat && replay <> ReasoningReplay.None && field.IsNone then
                        invalidOp "Chat reasoning replay requires its field name."

                    if (optional value "websockets").IsSome && ProviderKind.dialect kind <> "responses" then
                        invalidOp "websockets is only supported by Responses providers."

                    if (optional value "adaptive_thinking").IsSome && kind <> ProviderKind.Anthropic then
                        invalidOp "adaptive_thinking is only supported by Messages."

                    { imageInput = optional value "image_input" |> Option.map _.GetBoolean()
                      imageDetailOriginal = optional value "image_detail_original" |> Option.map _.GetBoolean()
                      unifiedImageBudget = flag value "unified_image_budget" defaults.unifiedImageBudget
                      websockets = flag value "websockets" defaults.websockets
                      adaptiveThinking = flag value "adaptive_thinking" defaults.adaptiveThinking
                      parallelTools = flag value "parallel_tool_calls" defaults.parallelTools
                      strictSchema = flag value "strict_schema" defaults.strictSchema
                      reasoningReplay = replay
                      reasoningField = field
                      reasoningSummary = summary }

            if ProviderKind.isDeepSeek kind then
                if capabilities.websockets then
                    invalidOp "DeepSeek providers use HTTP streaming; websockets is not supported."

                if capabilities.strictSchema then
                    invalidOp "DeepSeek beta strict schemas are not supported by these adapters."

                if not capabilities.parallelTools then
                    invalidOp "DeepSeek does not support disabling parallel tool calls."

                if
                    kind = ProviderKind.DeepSeekChat
                    && capabilities.reasoningField <> Some "reasoning_content"
                then
                    invalidOp "deepseek-chat requires reasoning_field reasoning_content."

            if
                capabilities.imageDetailOriginal = Some true
                && capabilities.imageInput = Some false
            then
                invalidOp "image_detail_original requires image_input."

            if
                capabilities.imageDetailOriginal = Some true
                && ProviderKind.dialect kind <> "responses"
            then
                invalidOp "image_detail_original is only supported by Responses providers."

            use emptyDocument = JsonDocument.Parse "{}"
            let limits = optional root "limits" |> Option.defaultValue emptyDocument.RootElement

            if optional limits "max_attempts" |> Option.isSome then
                invalidOp
                    "limits.max_attempts is no longer supported. Interrupted operations are not replayed; resume the Session explicitly."

            fields
                [ "max_running_calls"
                  "max_pending_inputs"
                  "max_root_sessions"
                  "max_clients"
                  "max_subagents"
                  "max_output_repairs"
                  "max_goal_continuations"
                  "operation_timeout_ms"
                  "max_provider_response_bytes"
                  "max_model_envelope_bytes"
                  "max_history_bytes"
                  "max_content_bytes" ]
                limits

            let byteLimit name =
                optional limits name
                |> Option.map (fun value ->
                    let amount = value.GetInt64()

                    if amount < 0L then
                        invalidOp (name + " must be nonnegative.")

                    amount)

            let execution = ExecutionLimits.defaults
            let outputTokens = number model "max_tokens" 8192L

            let execution =
                { execution with
                    maxRunningCalls = integer limits "max_running_calls" execution.maxRunningCalls
                    maxProviderTurns = integer model "max_concurrent_turns" execution.maxProviderTurns
                    maxPendingInputs = integer limits "max_pending_inputs" execution.maxPendingInputs
                    maxRootSessions = integer limits "max_root_sessions" execution.maxRootSessions
                    maxSubagents = integer limits "max_subagents" execution.maxSubagents
                    maxOutputRepairs = integer limits "max_output_repairs" execution.maxOutputRepairs
                    maxGoalContinuations = integer limits "max_goal_continuations" execution.maxGoalContinuations
                    maxOutputTokens = outputTokens }

            let tools = optional root "tools" |> Option.defaultValue emptyDocument.RootElement

            if optional tools "result_window_ms" |> Option.isSome then
                invalidOp
                    "tools.result_window_ms is no longer supported. Tools return an initial result before the next model request; long operations need an adapter handle."

            fields
                [ "inline_result_bytes"
                  "local"
                  "host_execution"
                  "host_approval"
                  "host_review"
                  "approval"
                  "review"
                  "authorization" ]
                tools

            let approvalSetting current legacy =
                match optional tools current, optional tools legacy with
                | Some _, Some _ -> invalidOp ("Specify tools." + current + " or its legacy alias, not both.")
                | Some value, _
                | _, Some value -> Some value
                | _ -> None

            let access =
                optional tools "authorization"
                |> Option.map (fun value ->
                    value.EnumerateObject()
                    |> Seq.map (fun entry ->
                        let mode =
                            match entry.Value.GetString() with
                            | "allow" -> ToolAccess.Allow
                            | "deny" -> ToolAccess.Deny
                            | "call" -> ToolAccess.ReviewCall
                            | "task" -> ToolAccess.ReviewTask
                            | _ -> invalidOp "Tool authorization must be allow, deny, call, or task."

                        if String.IsNullOrWhiteSpace entry.Name then
                            invalidOp "Tool authorization needs a tool name."

                        if
                            List.contains entry.Name [ "shell"; UserQuestions.toolName ]
                            && mode <> ToolAccess.Allow
                            && mode <> ToolAccess.Deny
                        then
                            invalidOp
                                "Shell and user questions use their own control contracts; configure allow or deny."

                        entry.Name, mode)
                    |> Map.ofSeq)
                |> Option.defaultValue Map.empty

            let review =
                approvalSetting "review" "host_review"
                |> Option.defaultValue emptyDocument.RootElement

            fields [ "max_attempts"; "timeout_ms"; "max_tokens" ] review

            let reviewLimits =
                { maxAttempts = integer review "max_attempts" ApprovalLimits.defaults.maxAttempts
                  timeout =
                    TimeSpan.FromMilliseconds(
                        float (integer review "timeout_ms" (int ApprovalLimits.defaults.timeout.TotalMilliseconds))
                    )
                  maxTokens = number review "max_tokens" ApprovalLimits.defaults.maxTokens }

            let local = optional tools "local" |> Option.defaultValue emptyDocument.RootElement
            fields [ "enabled"; "root"; "excluded"; "notes" ] local
            let localRoot = text local "root"
            let notesRoot = text local "notes"

            notesRoot
            |> Option.iter (fun path ->
                if not (Path.IsPathFullyQualified path) then
                    invalidOp "tools.local.notes must be absolute.")

            localRoot
            |> Option.iter (fun path ->
                if not (Path.IsPathFullyQualified path) then
                    invalidOp "tools.local.root must be absolute.")

            let localExcluded =
                optional local "excluded"
                |> Option.map (fun value ->
                    value.EnumerateArray()
                    |> Seq.map (fun item ->
                        item.GetString()
                        |> Option.ofObj
                        |> Option.defaultWith (fun () -> invalidOp "Excluded paths must be strings."))
                    |> Seq.toList)
                |> Option.defaultValue []

            localExcluded
            |> List.iter (fun path ->
                if not (Path.IsPathFullyQualified path) then
                    invalidOp "Excluded paths must be absolute.")

            let plugins =
                optional root "plugins"
                |> Option.map (fun value ->
                    value.EnumerateArray()
                    |> Seq.map (fun item ->
                        item.GetString()
                        |> Option.ofObj
                        |> Option.defaultWith (fun () -> invalidOp "Plugin selections must be strings."))
                    |> Seq.toList)
                |> Option.defaultValue []

            if plugins.Length > 64 then
                invalidOp "At most 64 plugins can be selected."

            let sandbox =
                optional root "sandbox"
                |> Option.map (fun value ->
                    fields [ "cli"; "name"; "workspace" ] value
                    let cli = required value "cli"
                    let workspace = required value "workspace"

                    if not (Path.IsPathFullyQualified cli && Path.IsPathFullyQualified workspace) then
                        invalidOp "Sandbox CLI and workspace must be absolute."

                    { cli = cli
                      name = required value "name"
                      workspace = workspace })

            let mounts =
                optional root "mcp"
                |> Option.map (fun value -> value.EnumerateArray() |> Seq.toList)
                |> Option.defaultValue []

            if mounts.Length > 32 then
                invalidOp "At most 32 MCP mounts can be activated."

            let mounts =
                mounts
                |> List.map (fun mount ->
                    fields
                        [ "prefix"
                          "required"
                          "auth"
                          "command"
                          "args"
                          "url"
                          "max_message_bytes"
                          "discovery_timeout_ms"
                          "call_timeout_ms" ]
                        mount

                    let prefix = required mount "prefix"

                    if
                        prefix.Length > 32
                        || prefix
                           |> Seq.exists (fun value -> not (Char.IsAsciiLetterOrDigit value || value = '_'))
                    then
                        invalidOp "MCP prefix must use 1 to 32 ASCII letters, digits, or underscores."

                    let maximum = integer mount "max_message_bytes" 4_194_304

                    let transport =
                        match text mount "command", text mount "url" with
                        | Some command, None ->
                            let args =
                                optional mount "args"
                                |> Option.map (fun value ->
                                    value.EnumerateArray()
                                    |> Seq.map (fun item ->
                                        item.GetString()
                                        |> Option.ofObj
                                        |> Option.defaultWith (fun () -> invalidOp "MCP args must be strings."))
                                    |> Seq.toList)
                                |> Option.defaultValue []

                            McpMountTransport.Stdio(maximum, command, args)
                        | None, Some url ->
                            if (optional mount "args").IsSome then
                                invalidOp "HTTP MCP does not accept args."

                            let uri = Uri(url, UriKind.Absolute)

                            if
                                (uri.Scheme <> "http" && uri.Scheme <> "https")
                                || uri.UserInfo <> ""
                                || uri.Fragment <> ""
                            then
                                invalidOp "MCP URL must be HTTP(S) without embedded credentials or a fragment."

                            McpMountTransport.Http(maximum, url)
                        | _ -> invalidOp "Each MCP mount needs exactly one of command or url."

                    let auth =
                        optional mount "auth"
                        |> Option.map (fun value ->
                            fields [ "env"; "file" ] value

                            match text value "env", text value "file" with
                            | Some name, None when not (String.IsNullOrWhiteSpace name) -> McpAuth.Environment name
                            | None, Some path when Path.IsPathFullyQualified path -> McpAuth.File path
                            | _ -> invalidOp "MCP auth needs one environment name or absolute token-file path.")

                    match transport, auth with
                    | McpMountTransport.Stdio _, Some _ -> invalidOp "MCP bearer auth is only supported for HTTP."
                    | _ -> ()

                    { prefix = prefix
                      required = flag mount "required" false
                      auth = auth
                      transport = transport
                      discoveryTimeout = TimeSpan.FromMilliseconds(float (integer mount "discovery_timeout_ms" 30_000))
                      callTimeout = TimeSpan.FromMilliseconds(float (integer mount "call_timeout_ms" 120_000)) })

            if (mounts |> List.map _.prefix |> Set.ofList |> Set.count) <> mounts.Length then
                invalidOp "MCP mount prefixes must be unique."

            let provider =
                { kind = kind
                  model = if stub then "stub" else required model "model"
                  baseUrl = baseUrl.TrimEnd('/')
                  keyEnvironment = key
                  authFile = auth
                  maxOutputTokens = outputTokens
                  contextWindow = number model "context_window" 128_000L
                  reasoningEffort = text model "reasoning_effort"
                  capabilities = capabilities
                  maxResponseBytes = integer limits "max_provider_response_bytes" 4_194_304
                  maxEnvelopeBytes = integer limits "max_model_envelope_bytes" 262_144 }

            if provider.maxOutputTokens >= provider.contextWindow then
                invalidOp "max_tokens must leave room for input within context_window."

            let presets =
                optional root "presets"
                |> Option.map (fun value ->
                    if value.ValueKind <> JsonValueKind.Object then
                        invalidOp "presets must be an object of named defaults."

                    value.EnumerateObject()
                    |> Seq.map (fun entry ->
                        if String.IsNullOrWhiteSpace entry.Name then
                            invalidOp "Preset names cannot be empty."

                        fields [ "model"; "reasoning_effort"; "tools"; "workdir" ] entry.Value

                        let model = text entry.Value "model"

                        model
                        |> Option.iter (fun name ->
                            if String.IsNullOrWhiteSpace name || (stub && name <> "stub") then
                                invalidOp "A preset must select a model on the configured provider.")

                        let strings name =
                            optional entry.Value name
                            |> Option.map (fun values -> JsonValue.items values |> List.map JsonValue.asString)

                        let workdir = text entry.Value "workdir"

                        workdir
                        |> Option.iter (fun path ->
                            if not (Path.IsPathFullyQualified path) then
                                invalidOp "Preset workdir must be absolute.")

                        entry.Name,
                        { model = model
                          reasoningEffort = text entry.Value "reasoning_effort"
                          tools = strings "tools"
                          workingDirectory = workdir })
                    |> Map.ofSeq)
                |> Option.defaultValue Map.empty

            let compaction =
                optional root "compaction" |> Option.defaultValue emptyDocument.RootElement

            for obsolete in [ "model"; "context_window"; "keep_recent_turns"; "max_summary_bytes" ] do
                if (optional compaction obsolete).IsSome then
                    invalidOp (
                        $"compaction.%s{obsolete} is no longer supported. Remove this field. Summaries use the Session model, content limits, and available request space."
                    )

            fields [ "threshold_tokens" ] compaction

            let context =
                { windowTokens = provider.contextWindow
                  thresholdTokens =
                    number
                        compaction
                        "threshold_tokens"
                        (min
                            (provider.contextWindow / 4L * 3L + provider.contextWindow % 4L * 3L / 4L)
                            (provider.contextWindow - outputTokens)) }

            if context.thresholdTokens > context.windowTokens - outputTokens then
                invalidOp "Compaction threshold must leave room for max_tokens."

            Ok
                { context = context
                  model = provider
                  presets = presets
                  maxClients = integer limits "max_clients" 32
                  limits = execution
                  plugins = plugins
                  sandbox = sandbox
                  toolAccess = access
                  hostExecution = flag tools "host_execution" false
                  reviewLimits = reviewLimits
                  approvalMode =
                    match
                        approvalSetting "approval" "host_approval"
                        |> Option.map _.GetString()
                        |> Option.defaultValue "model"
                    with
                    | "model" -> ApprovalMode.Model
                    | "user" -> ApprovalMode.User
                    | _ -> invalidOp "tools.approval must be model or user."
                  mcp = mounts
                  notesRoot = notesRoot
                  localRoot = localRoot
                  localEnabled = flag local "enabled" true
                  localExcluded = localExcluded
                  historyBytes = byteLimit "max_history_bytes"
                  contentBytes = byteLimit "max_content_bytes"
                  operationTimeout = TimeSpan.FromMilliseconds(float (integer limits "operation_timeout_ms" 120_000))
                  inlineResultBytes = number tools "inline_result_bytes" 16_384L }

        with failure ->
            Error failure.Message

    let load directory =
        let path = Path.Combine(directory, "config.json")

        let result =
            try
                BoundedIO.readFile 1_048_576 "configuration" path |> Utf8.decode |> parse
            with failure ->
                Error failure.Message

        result
        |> Result.mapError (fun detail ->
            sprintf "Cannot load configuration at %s: %s Fix this file, then restart Galatea." path detail)

    let projectModel (applicationDirectory: string) (workingDirectory: string) (fallback: ProviderConfiguration) =
        try
            if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
                invalidOp "Project workdir must be an existing absolute directory."

            let workingDirectory = Path.GetFullPath workingDirectory
            let projectDirectory = Path.Combine(workingDirectory, ".galatea")
            let path = Path.Combine(projectDirectory, "config.json")

            if
                HostFilePath.samePath
                    (Path.TrimEndingDirectorySeparator(Path.GetFullPath applicationDirectory))
                    (Path.TrimEndingDirectorySeparator projectDirectory)
            then
                Ok fallback
            elif HostFileAuthority.containsLink path then
                Error "Project configuration must not use links."
            else
                let attributes =
                    try
                        Some(File.GetAttributes path)
                    with
                    | :? FileNotFoundException
                    | :? DirectoryNotFoundException -> None

                match attributes with
                | None -> Ok fallback
                | Some attributes when attributes.HasFlag FileAttributes.Directory ->
                    Error "Project configuration must be a regular file."
                | Some _ ->
                    let root =
                        BoundedIO.readDirectFile 65_536 "project configuration" path
                        |> Utf8.decode
                        |> MachineJson.parseObject "project configuration"
                        |> Result.defaultWith invalidOp

                    fields [ "model"; "reasoning_effort" ] root

                    let setting name =
                        optional root name
                        |> Option.map (fun value ->
                            if value.ValueKind <> JsonValueKind.String then
                                invalidOp (name + " must be text.")

                            let value = value.GetString() |> Option.ofObj |> Option.defaultValue ""

                            if String.IsNullOrWhiteSpace value || Utf8.byteCount value > 256 then
                                invalidOp (name + " must be nonempty and at most 256 UTF-8 bytes.")

                            value)

                    Ok
                        { fallback with
                            model = setting "model" |> Option.defaultValue fallback.model
                            reasoningEffort = setting "reasoning_effort" |> Option.orElse fallback.reasoningEffort }
        with failure ->
            Error failure.Message
