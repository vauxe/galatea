namespace Galatea.App

open System
open System.IO
open System.Text.Json
open Galatea.Core
open Galatea.Runtime

type DelegationPreset =
    { isolated: bool
      model: string option
      reasoningEffort: string option
      tools: string list option
      workingDirectory: string option
      readScope: string list option
      writeScope: string list option }

[<RequireQualifiedAccess>]
type CheckConfiguration =
    | Tool of tool: string * arguments: ExactText
    | Command of command: ExactText * workingDirectory: string option
    | Review of rubric: ExactText * files: string list * preset: string option

type HttpInputConfiguration =
    { listen: string
      principals: Map<string, string> }

type HostConfiguration =
    { context: ContextPolicy
      model: ProviderConfiguration
      compactionModel: ProviderConfiguration option
      presets: Map<string, DelegationPreset>
      checks: Map<string, CheckConfiguration>
      maxClients: int
      httpInput: HttpInputConfiguration option
      limits: ExecutionLimits
      historyBytes: int64 option
      attemptTimeout: TimeSpan
      inlineResultBytes: int64
      resultWindow: TimeSpan
      notesRoot: string option
      localRoot: string option
      localEnabled: bool
      localExcluded: string list
      mcp: McpMountOptions list
      sandbox: DockerSandboxConfig option
      plugins: string list }

module Config =
    let private require =
        function
        | Ok value -> value
        | Error error -> invalidOp (sprintf "%A" error)

    let private fields names (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            invalidOp "Configuration section must be an object."

        for field in value.EnumerateObject() do
            if not (List.contains field.Name names) then
                invalidOp ("Unknown configuration field: " + field.Name)

    let private optional root name = ProviderJson.field root name
    let private text root name = ProviderJson.optionalString root name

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
            let root = MachineJson.parseObject "configuration" raw |> require

            fields
                [ "model"
                  "limits"
                  "tools"
                  "mcp"
                  "sandbox"
                  "plugins"
                  "compaction"
                  "presets"
                  "inputs" ]
                root

            let httpInput =
                optional root "inputs"
                |> Option.bind (fun inputs ->
                    fields [ "http" ] inputs
                    optional inputs "http")
                |> Option.map (fun http ->
                    fields [ "listen"; "principals" ] http
                    let listen = Uri(required http "listen", UriKind.Absolute)
                    let address = Net.IPAddress.TryParse listen.Host

                    if
                        listen.Scheme <> "http"
                        || listen.AbsolutePath <> "/"
                        || listen.Query <> ""
                        || listen.Fragment <> ""
                        || listen.UserInfo <> ""
                        || (match address with
                            | true, value -> value |> Option.ofObj |> Option.forall (Net.IPAddress.IsLoopback >> not)
                            | _ -> true)
                    then
                        invalidOp "inputs.http.listen must be an HTTP loopback IP address with root path."

                    let principals = http.GetProperty("principals")

                    if principals.ValueKind <> JsonValueKind.Object then
                        invalidOp "HTTP principals must map names to token environment variables."

                    let principals =
                        principals.EnumerateObject()
                        |> Seq.map (fun field ->
                            if
                                String.IsNullOrWhiteSpace field.Name
                                || Utf8.byteCount field.Name > 256
                                || field.Name = "operator"
                            then
                                invalidOp
                                    "HTTP principal names must contain 1 to 256 UTF-8 bytes and cannot be operator."

                            let env = field.Value.GetString() |> Option.ofObj |> Option.defaultValue ""

                            if
                                env = ""
                                || env |> Seq.exists (fun c -> not (Char.IsAsciiLetterOrDigit c || c = '_'))
                            then
                                invalidOp "HTTP credentials must name environment variables."

                            field.Name, env)
                        |> Map.ofSeq

                    if principals.IsEmpty || principals.Count > 64 then
                        invalidOp "Configure 1 to 64 HTTP principals."

                    { listen = listen.AbsoluteUri
                      principals = principals })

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

            let kind = required model "kind"

            if
                not (
                    List.contains
                        kind
                        [ "stub"
                          "openai-responses"
                          "openai-chat"
                          "anthropic"
                          "openai-chatgpt"
                          "openai-chatgpt-lite" ]
                )
            then
                invalidOp "Unknown model dialect."

            let stub = kind = "stub"
            let subscription = kind = "openai-chatgpt" || kind = "openai-chatgpt-lite"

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
                    Some(text model "auth_file" |> Option.defaultWith CodexAuth.defaultAuthPath)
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

            let defaultUrl =
                if subscription then "https://chatgpt.com/backend-api/codex"
                elif kind = "anthropic" then "https://api.anthropic.com/v1"
                else "https://api.openai.com/v1"

            let baseUrl = text model "base_url" |> Option.defaultValue defaultUrl
            let uri = Uri(baseUrl, UriKind.Absolute)

            if
                (uri.Scheme <> "http" && uri.Scheme <> "https")
                || uri.UserInfo <> ""
                || uri.Query <> ""
                || uri.Fragment <> ""
            then
                invalidOp "base_url must be an HTTP(S) endpoint without credentials, query, or fragment."

            let chat = kind = "openai-chat"

            let defaults =
                { parallelTools = not chat
                  strictSchema = not chat
                  reasoningReplay =
                    if chat || stub then
                        ReasoningReplay.None
                    else
                        ReasoningReplay.SameModel
                  reasoningField = None
                  reasoningSummary = if chat || stub then None else Some "summary" }

            let capabilities =
                match optional model "capabilities" with
                | None -> defaults
                | Some value ->
                    fields
                        [ "parallel_tool_calls"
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
                        | Some "none" -> None
                        | Some value -> Some value
                        | None -> defaults.reasoningSummary

                    let field = text value "reasoning_field"

                    field
                    |> Option.iter (fun value ->
                        if not (List.contains value [ "reasoning"; "reasoning_content" ]) then
                            invalidOp "Unsupported Chat reasoning field.")

                    if chat && replay <> ReasoningReplay.None && field.IsNone then
                        invalidOp "Chat reasoning replay requires its field name."

                    { parallelTools = flag value "parallel_tool_calls" defaults.parallelTools
                      strictSchema = flag value "strict_schema" defaults.strictSchema
                      reasoningReplay = replay
                      reasoningField = field
                      reasoningSummary = summary }

            use emptyDocument = JsonDocument.Parse "{}"
            let limits = optional root "limits" |> Option.defaultValue emptyDocument.RootElement

            fields
                [ "max_running_calls"
                  "max_attempts"
                  "max_pending_inputs"
                  "max_root_sessions"
                  "max_clients"
                  "max_subagents"
                  "max_output_repairs"
                  "max_goal_continuations"
                  "attempt_timeout_ms"
                  "max_provider_response_bytes"
                  "max_model_envelope_bytes"
                  "max_history_bytes" ]
                limits

            let historyBytes =
                optional limits "max_history_bytes"
                |> Option.map (fun value ->
                    let amount = value.GetInt64()

                    if amount < 0L then
                        invalidOp "max_history_bytes must be nonnegative."

                    amount)

            let execution = ExecutionLimits.defaults
            let outputTokens = number model "max_tokens" 8192L

            let execution =
                { execution with
                    maxRunningCalls = integer limits "max_running_calls" execution.maxRunningCalls
                    maxProviderTurns = integer model "max_concurrent_turns" execution.maxProviderTurns
                    maxAttempts = integer limits "max_attempts" execution.maxAttempts
                    maxPendingInputs = integer limits "max_pending_inputs" execution.maxPendingInputs
                    maxRootSessions = integer limits "max_root_sessions" execution.maxRootSessions
                    maxSubagents = integer limits "max_subagents" execution.maxSubagents
                    maxOutputRepairs = integer limits "max_output_repairs" execution.maxOutputRepairs
                    maxGoalContinuations = integer limits "max_goal_continuations" execution.maxGoalContinuations
                    maxOutputTokens = outputTokens }

            let tools = optional root "tools" |> Option.defaultValue emptyDocument.RootElement
            fields [ "result_window_ms"; "inline_result_bytes"; "local"; "checks" ] tools

            let checks =
                optional tools "checks"
                |> Option.map (fun value ->
                    if value.ValueKind <> JsonValueKind.Object then
                        invalidOp "tools.checks must be an object of named checks."

                    value.EnumerateObject()
                    |> Seq.map (fun entry ->
                        if String.IsNullOrWhiteSpace entry.Name || entry.Name.Length > 256 then
                            invalidOp "Check names must contain 1 to 256 characters."

                        let check =
                            if optional entry.Value "review" |> Option.isSome then
                                fields [ "review" ] entry.Value
                                let review = entry.Value.GetProperty "review"
                                fields [ "rubric"; "files"; "preset" ] review

                                let files =
                                    review.GetProperty "files"
                                    |> ProviderJson.items
                                    |> List.map ProviderJson.asString

                                if files.IsEmpty || files |> List.exists String.IsNullOrWhiteSpace then
                                    invalidOp "A review requires nonempty file paths."

                                if List.distinct files <> files then
                                    invalidOp "Review file paths must be distinct."

                                CheckConfiguration.Review(
                                    ExactText.tryCreate 65_536L (required review "rubric") |> require,
                                    files,
                                    text review "preset"
                                )
                            elif optional entry.Value "command" |> Option.isSome then
                                fields [ "command"; "workdir" ] entry.Value

                                CheckConfiguration.Command(
                                    ExactText.tryCreate 65_536L (required entry.Value "command") |> require,
                                    text entry.Value "workdir"
                                )
                            else
                                fields [ "tool"; "arguments" ] entry.Value
                                let arguments = entry.Value.GetProperty "arguments"

                                if arguments.ValueKind <> JsonValueKind.Object then
                                    invalidOp "Check arguments must be an object."

                                CheckConfiguration.Tool(
                                    required entry.Value "tool",
                                    ExactText.tryCreate 65_536L (arguments.GetRawText()) |> require
                                )

                        entry.Name, check)
                    |> Map.ofSeq)
                |> Option.defaultValue Map.empty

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
                          "writes"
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
                      writes = flag mount "writes" true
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

                        fields
                            [ "model"
                              "reasoning_effort"
                              "tools"
                              "workdir"
                              "read_scope"
                              "write_scope"
                              "isolated" ]
                            entry.Value

                        let model = text entry.Value "model"

                        model
                        |> Option.iter (fun name ->
                            if String.IsNullOrWhiteSpace name || (stub && name <> "stub") then
                                invalidOp "A preset must select a model on the configured provider.")

                        let strings name =
                            optional entry.Value name
                            |> Option.map (fun values -> ProviderJson.items values |> List.map ProviderJson.asString)

                        let paths name =
                            strings name
                            |> Option.map (
                                List.map (fun path ->
                                    if not (Path.IsPathFullyQualified path) then
                                        invalidOp "Preset paths must be absolute."

                                    Path.GetFullPath path)
                            )

                        let workdir = text entry.Value "workdir"

                        workdir
                        |> Option.iter (fun path ->
                            if not (Path.IsPathFullyQualified path) then
                                invalidOp "Preset workdir must be absolute.")

                        entry.Name,
                        { isolated = flag entry.Value "isolated" false
                          model = model
                          reasoningEffort = text entry.Value "reasoning_effort"
                          tools = strings "tools"
                          workingDirectory = workdir
                          readScope = paths "read_scope"
                          writeScope = paths "write_scope" })
                    |> Map.ofSeq)
                |> Option.defaultValue Map.empty

            let compaction =
                optional root "compaction" |> Option.defaultValue emptyDocument.RootElement

            fields
                [ "model"
                  "context_window"
                  "threshold_tokens"
                  "keep_recent_turns"
                  "max_summary_bytes" ]
                compaction

            let compactionModel =
                text compaction "model"
                |> Option.map (fun name ->
                    if String.IsNullOrWhiteSpace name then
                        invalidOp "compaction.model cannot be empty."

                    if stub && name <> "stub" then
                        invalidOp "The stub provider has no other model."

                    let window = number compaction "context_window" provider.contextWindow

                    if window <= outputTokens then
                        invalidOp "Compaction context_window must leave room for input."

                    { provider with
                        model = name
                        contextWindow = window })

            if compactionModel.IsNone && (optional compaction "context_window").IsSome then
                invalidOp "compaction.context_window requires compaction.model."

            let recent =
                match optional compaction "keep_recent_turns" with
                | None -> 2
                | Some value ->
                    let count = value.GetInt32()

                    if count < 0 then
                        invalidOp "keep_recent_turns must be nonnegative."

                    count

            let context =
                { windowTokens = provider.contextWindow
                  thresholdTokens = number compaction "threshold_tokens" (provider.contextWindow / 4L * 3L)
                  keepRecentTurns = recent
                  summaryBytes = number compaction "max_summary_bytes" 4096L }

            if
                context.thresholdTokens >= context.windowTokens
                || context.summaryBytes > 65_024L
            then
                invalidOp "Compaction threshold must be below context_window; max_summary_bytes must not exceed 65024."

            Ok
                { context = context
                  model = provider
                  compactionModel = compactionModel
                  presets = presets
                  checks = checks
                  maxClients = integer limits "max_clients" 32
                  httpInput = httpInput
                  limits = execution
                  plugins = plugins
                  sandbox = sandbox
                  mcp = mounts
                  notesRoot = notesRoot
                  localRoot = localRoot
                  localEnabled = flag local "enabled" true
                  localExcluded = localExcluded
                  historyBytes = historyBytes
                  attemptTimeout = TimeSpan.FromMilliseconds(float (integer limits "attempt_timeout_ms" 120_000))
                  inlineResultBytes = number tools "inline_result_bytes" 16_384L
                  resultWindow = TimeSpan.FromMilliseconds(float (integer tools "result_window_ms" 1000)) }
        with failure ->
            Error failure.Message

    let load directory =
        try
            BoundedIO.readFile 1_048_576 "configuration" (Path.Combine(directory, "config.json"))
            |> Utf8.decode
            |> parse
        with failure ->
            Error failure.Message

    let projectModel (applicationDirectory: string) (workingDirectory: string) (fallback: ProviderConfiguration) =
        try
            if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
                invalidOp "Project workdir must be an existing absolute directory."

            let workingDirectory = Path.GetFullPath workingDirectory
            let projectDirectory = Path.Combine(workingDirectory, ".galatea")
            let path = Path.Combine(projectDirectory, "config.json")

            if
                LocalFilePath.samePath
                    (Path.TrimEndingDirectorySeparator(Path.GetFullPath applicationDirectory))
                    (Path.TrimEndingDirectorySeparator projectDirectory)
            then
                Ok fallback
            elif LocalFilePath.detectedLink workingDirectory path then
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
                        |> require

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
