namespace Galatea.App

open System
open System.IO
open System.Text.Json

[<RequireQualifiedAccess>]
type ConfiguredProviderKind =
    | Stub
    | OpenAiChat
    | OpenAiResponses
    | Anthropic
    | OpenAiChatGpt
    | OpenAiChatGptLite

type ConfiguredModel =
    { kind: ConfiguredProviderKind
      model: string
      baseUrl: string option
      keyEnvironment: string option
      authenticationFile: string option
      maximumTokens: int option
      reasoningEffort: string option }

[<RequireQualifiedAccess>]
type ConfiguredMcpTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list
    | Http of maximumResponseBytes: int * url: string

type ConfiguredMcp =
    { prefix: string
      discoveryTimeoutMilliseconds: int
      callTimeoutMilliseconds: int
      transport: ConfiguredMcpTransport }

type ConfiguredSandbox =
    { cli: string
      name: string
      workspace: string }

type ConfiguredLocal =
    { root: string
      excluded: string list
      files: bool
      shell: bool }

type ConfiguredSubagents =
    { environment: string
      workingDirectory: string
      tools: string list }

type ConfiguredTools =
    { skills: bool
      local: ConfiguredLocal option
      subagents: ConfiguredSubagents option
      mcp: ConfiguredMcp list }

type ConfiguredPeer =
    { name: string; agentDirectory: string }

type LimitSettings =
    { maximumInlineUtf8Bytes: int64
      maximumReferencedBytes: int64
      maximumInputUtf8Bytes: int
      maximumProviderResponseBytes: int
      maximumModelEnvelopeBytes: int64
      modelAttemptMilliseconds: int
      operationAttemptMilliseconds: int
      maximumPendingEvents: int
      maximumActiveOperations: int
      maximumReminders: int
      maximumSubagents: int
      maximumConcurrentCalls: int
      maximumTools: int
      maximumCadenceSteps: int
      maximumContextUtf8Bytes: int64
      maximumHistoryFacts: int
      maximumHistoryBytes: int64 option
      maximumActions: int
      maximumGoals: int
      maximumMemories: int }

type HostConfig =
    { model: ConfiguredModel
      sandbox: ConfiguredSandbox option
      plugins: string list
      tools: ConfiguredTools
      peers: ConfiguredPeer list
      limits: LimitSettings }

module HostConfig =

    let defaults =
        { maximumInlineUtf8Bytes = 64L * 1024L
          maximumReferencedBytes = 64L * 1024L * 1024L
          maximumInputUtf8Bytes = 64 * 1024
          maximumProviderResponseBytes = 8 * 1024 * 1024
          maximumModelEnvelopeBytes = 16L * 1024L * 1024L
          modelAttemptMilliseconds = 10 * 60 * 1000
          operationAttemptMilliseconds = 10 * 60 * 1000
          maximumPendingEvents = 128
          maximumActiveOperations = 512
          maximumReminders = 64
          maximumSubagents = 8
          maximumConcurrentCalls = 8
          maximumTools = 256
          maximumCadenceSteps = 256
          maximumContextUtf8Bytes = 8L * 1024L * 1024L
          maximumHistoryFacts = 256
          maximumHistoryBytes = None
          maximumActions = 64
          maximumGoals = 64
          maximumMemories = 256 }

    let private invalid path expected =
        raise (FormatException(sprintf "configuration field '%s' must be %s" path expected))

    let private objectValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            invalid path "an object"

        value

    let private known path accepted (value: JsonElement) =
        value
        |> objectValue path
        |> _.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name accepted))
        |> Option.iter (fun property -> invalid (path + "." + property.Name) "a recognized field")

    let private required path (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, field -> field
        | false, _ -> invalid (path + "." + name) "present"

    let private stringValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String then
            invalid path "a string"

        value.GetString()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalid path "a string")

    let private nonBlank path value =
        let text = stringValue path value

        if String.IsNullOrWhiteSpace text then
            invalid path "a non-blank string"

        text

    let private optionalString path (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> None
        | true, field -> Some(nonBlank (path + "." + name) field)

    let private positiveInt64 path (value: JsonElement) =
        let mutable parsed = 0L

        if not (value.TryGetInt64(&parsed)) || parsed <= 0L then
            invalid path "a positive whole number"

        parsed

    let private positiveInt path value =
        let parsed = positiveInt64 path value

        if parsed > int64 Int32.MaxValue then
            invalid path "a positive whole number no greater than 2147483647"

        int parsed

    let private optionalPositiveInt64 path (name: string) fallback (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> fallback
        | true, field -> positiveInt64 (path + "." + name) field

    let private optionalPositiveInt64Value path (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> None
        | true, field -> Some(positiveInt64 (path + "." + name) field)

    let private optionalPositiveInt path (name: string) fallback (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> fallback
        | true, field -> positiveInt (path + "." + name) field

    let private optionalBoolean path (name: string) fallback (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> fallback
        | true, field when field.ValueKind = JsonValueKind.True -> true
        | true, field when field.ValueKind = JsonValueKind.False -> false
        | true, _ -> invalid (path + "." + name) "a boolean"

    let private absolutePath path value =
        let text = nonBlank path value

        if not (Path.IsPathFullyQualified text) then
            invalid path "an absolute path"

        try
            Path.GetFullPath text
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> invalid path "a valid absolute path"

    let private absolutePaths path maximum (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            invalid path "an array"

        let items = value.EnumerateArray() |> Seq.toList

        if items.Length > maximum then
            invalid path (sprintf "an array of at most %d absolute paths" maximum)

        items
        |> List.mapi (fun index item -> absolutePath (sprintf "%s[%d]" path index) item)

    let private url path value =
        let text = nonBlank path value

        match Uri.TryCreate(text, UriKind.Absolute) with
        | true, uri ->
            match Option.ofObj uri with
            | Some uri when
                (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
                && not (String.IsNullOrWhiteSpace uri.Host)
                ->
                text
            | _ -> invalid path "an absolute HTTP or HTTPS URL"
        | false, _ -> invalid path "an absolute HTTP or HTTPS URL"

    let private strings path maximum (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Array then
            invalid path "an array"

        let items = value.EnumerateArray() |> Seq.toList

        if items.Length > maximum then
            invalid path (sprintf "an array of at most %d strings" maximum)

        items
        |> List.mapi (fun index item -> nonBlank (sprintf "%s[%d]" path index) item)

    let private providerKind path =
        function
        | "stub" -> ConfiguredProviderKind.Stub
        | "openai-chat" -> ConfiguredProviderKind.OpenAiChat
        | "openai-responses" -> ConfiguredProviderKind.OpenAiResponses
        | "anthropic" -> ConfiguredProviderKind.Anthropic
        | "openai-chatgpt" -> ConfiguredProviderKind.OpenAiChatGpt
        | "openai-chatgpt-lite" -> ConfiguredProviderKind.OpenAiChatGptLite
        | _ ->
            invalid path "one of stub, openai-chat, openai-responses, anthropic, openai-chatgpt, or openai-chatgpt-lite"

    let private parseModel root =
        let path = "model"
        let value = required "$" path root |> objectValue path

        let kind =
            required path "kind" value
            |> nonBlank (path + ".kind")
            |> providerKind (path + ".kind")

        match kind with
        | ConfiguredProviderKind.Stub ->
            known path (set [ "kind" ]) value

            { kind = kind
              model = "deterministic-stub"
              baseUrl = None
              keyEnvironment = None
              authenticationFile = None
              maximumTokens = None
              reasoningEffort = None }
        | ConfiguredProviderKind.OpenAiChat
        | ConfiguredProviderKind.OpenAiResponses
        | ConfiguredProviderKind.Anthropic ->
            known path (set [ "kind"; "model"; "base_url"; "key_env"; "max_tokens"; "reasoning_effort" ]) value

            let maximumTokens =
                match value.TryGetProperty "max_tokens" with
                | false, _ -> None
                | true, field -> Some(positiveInt (path + ".max_tokens") field)

            if kind = ConfiguredProviderKind.Anthropic && maximumTokens.IsNone then
                invalid (path + ".max_tokens") "present for Anthropic"

            let keyEnvironment = required path "key_env" value |> nonBlank (path + ".key_env")

            if
                keyEnvironment
                |> Seq.exists (fun character -> not (Char.IsAsciiLetterOrDigit character || character = '_'))
            then
                invalid (path + ".key_env") "an environment-variable name"

            { kind = kind
              model = required path "model" value |> nonBlank (path + ".model")
              baseUrl =
                match value.TryGetProperty "base_url" with
                | false, _ -> None
                | true, field -> Some(url (path + ".base_url") field)
              keyEnvironment = Some keyEnvironment
              authenticationFile = None
              maximumTokens = maximumTokens
              reasoningEffort = optionalString path "reasoning_effort" value }
        | ConfiguredProviderKind.OpenAiChatGpt
        | ConfiguredProviderKind.OpenAiChatGptLite ->
            known path (set [ "kind"; "model"; "auth_file"; "reasoning_effort" ]) value

            { kind = kind
              model = required path "model" value |> nonBlank (path + ".model")
              baseUrl = None
              keyEnvironment = None
              authenticationFile =
                match value.TryGetProperty "auth_file" with
                | false, _ -> None
                | true, field -> Some(absolutePath (path + ".auth_file") field)
              maximumTokens = None
              reasoningEffort = optionalString path "reasoning_effort" value }

    let private parseMcp index value =
        let path = sprintf "tools.mcp[%d]" index
        let value = objectValue path value

        known path (set [ "prefix"; "discovery_timeout_ms"; "call_timeout_ms"; "transport" ]) value

        let transportPath = path + ".transport"
        let transport = required path "transport" value |> objectValue transportPath

        let kind =
            required transportPath "kind" transport |> nonBlank (transportPath + ".kind")

        let configuredTransport =
            match kind with
            | "stdio" ->
                known transportPath (set [ "kind"; "command"; "arguments"; "max_message_bytes" ]) transport

                ConfiguredMcpTransport.Stdio(
                    required transportPath "max_message_bytes" transport
                    |> positiveInt (transportPath + ".max_message_bytes"),
                    required transportPath "command" transport
                    |> nonBlank (transportPath + ".command"),
                    match transport.TryGetProperty "arguments" with
                    | false, _ -> []
                    | true, arguments -> strings (transportPath + ".arguments") 64 arguments
                )
            | "http" ->
                known transportPath (set [ "kind"; "url"; "max_response_bytes" ]) transport

                ConfiguredMcpTransport.Http(
                    required transportPath "max_response_bytes" transport
                    |> positiveInt (transportPath + ".max_response_bytes"),
                    required transportPath "url" transport |> url (transportPath + ".url")
                )
            | _ -> invalid (transportPath + ".kind") "stdio or http"

        { prefix = required path "prefix" value |> nonBlank (path + ".prefix")
          discoveryTimeoutMilliseconds =
            required path "discovery_timeout_ms" value
            |> positiveInt (path + ".discovery_timeout_ms")
          callTimeoutMilliseconds = required path "call_timeout_ms" value |> positiveInt (path + ".call_timeout_ms")
          transport = configuredTransport }

    let private parseShell value =
        let path = "tools.local.shell"
        let value = objectValue path value
        known path (set [ "kind" ]) value

        match required path "kind" value |> nonBlank (path + ".kind") with
        | "docker-sandbox" -> true
        | _ -> invalid (path + ".kind") "docker-sandbox"

    let private parseLocal value =
        let path = "tools.local"
        let value = objectValue path value
        known path (set [ "root"; "exclude"; "files"; "shell" ]) value

        { root = required path "root" value |> absolutePath (path + ".root")
          excluded =
            match value.TryGetProperty "exclude" with
            | false, _ -> []
            | true, excluded -> absolutePaths (path + ".exclude") 64 excluded
          files = optionalBoolean path "files" true value
          shell =
            match value.TryGetProperty "shell" with
            | false, _ -> false
            | true, shell -> parseShell shell }

    let private parseSubagents value =
        let path = "tools.subagents"
        let value = objectValue path value
        known path (set [ "environment"; "working_directory"; "tools" ]) value

        let selected =
            match value.TryGetProperty "tools" with
            | false, _ -> []
            | true, tools -> strings (path + ".tools") 128 tools

        if selected.Length <> (selected |> List.distinct |> List.length) then
            invalid (path + ".tools") "an array without duplicate names"

        { environment = required path "environment" value |> nonBlank (path + ".environment")
          workingDirectory =
            required path "working_directory" value
            |> absolutePath (path + ".working_directory")
          tools = selected }

    let private parseTools (root: JsonElement) =
        match root.TryGetProperty "tools" with
        | false, _ ->
            { skills = true
              local = None
              subagents = None
              mcp = [] }
        | true, raw ->
            let path = "tools"
            let value = objectValue path raw
            known path (set [ "skills"; "local"; "subagents"; "mcp" ]) value

            { skills = optionalBoolean path "skills" true value
              local =
                match value.TryGetProperty "local" with
                | false, _ -> None
                | true, local -> Some(parseLocal local)
              subagents =
                match value.TryGetProperty "subagents" with
                | false, _ -> None
                | true, subagents -> Some(parseSubagents subagents)
              mcp =
                match value.TryGetProperty "mcp" with
                | false, _ -> []
                | true, mounts when mounts.ValueKind = JsonValueKind.Array ->
                    mounts.EnumerateArray() |> Seq.mapi parseMcp |> Seq.toList
                | true, _ -> invalid (path + ".mcp") "an array" }

    let private validPeerName path (value: string) =
        if
            value.Length < 1
            || value.Length > 64
            || (value
                |> Seq.exists (fun character ->
                    not (
                        character >= 'a' && character <= 'z'
                        || character >= 'A' && character <= 'Z'
                        || character >= '0' && character <= '9'
                        || character = '_'
                        || character = '-'
                    )))
        then
            invalid path "a 1-64 character name using letters, digits, underscore, or hyphen"

        value

    let private parsePeers (root: JsonElement) =
        match root.TryGetProperty "peers" with
        | false, _ -> []
        | true, raw ->
            let path = "peers"
            let value = objectValue path raw
            let peers = value.EnumerateObject() |> Seq.toList

            if peers.Length > 64 then
                invalid path "an object with at most 64 peers"

            peers
            |> List.map (fun property ->
                let peerPath = path + "." + property.Name
                let peer = objectValue peerPath property.Value
                known peerPath (set [ "agent" ]) peer

                { name = validPeerName peerPath property.Name
                  agentDirectory = required peerPath "agent" peer |> absolutePath (peerPath + ".agent") })
            |> List.sortBy _.name

    let private validPluginName path (value: string) =
        if
            value.Length < 1
            || value.Length > 64
            || not (Char.IsAsciiLetterOrDigit value[0])
            || not (Char.IsAsciiLetterOrDigit value[value.Length - 1])
            || value.Contains("--", StringComparison.Ordinal)
            || value.Contains("..", StringComparison.Ordinal)
            || (value
                |> Seq.exists (fun character ->
                    not (
                        Char.IsAsciiLetterLower character
                        || Char.IsAsciiDigit character
                        || character = '-'
                        || character = '.'
                    )))
        then
            invalid path "a valid Agent Plugins package name"

        value

    let private parsePlugins (root: JsonElement) =
        match root.TryGetProperty "plugins" with
        | false, _ -> []
        | true, value ->
            let selected =
                strings "plugins" 128 value
                |> List.mapi (fun index -> validPluginName (sprintf "plugins[%d]" index))

            if selected.Length <> (selected |> List.distinct |> List.length) then
                invalid "plugins" "an array without duplicate names"

            selected

    let private validSandboxName path (value: string) =
        if
            value.Length < 2
            || value.Length > 64
            || String.Equals(value, "default", StringComparison.Ordinal)
            || not (Char.IsAsciiLetterOrDigit value[0])
            || (value
                |> Seq.exists (fun character ->
                    not (Char.IsAsciiLetterOrDigit character || character = '-' || character = '.')))
        then
            invalid path "a valid Docker Sandbox name"

        value

    let private parseSandbox (root: JsonElement) =
        match root.TryGetProperty "sandbox" with
        | false, _ -> None
        | true, raw ->
            let path = "sandbox"
            let value = objectValue path raw
            known path (set [ "cli"; "name"; "workspace" ]) value

            Some
                { cli = required path "cli" value |> absolutePath (path + ".cli")
                  name =
                    required path "name" value
                    |> nonBlank (path + ".name")
                    |> validSandboxName (path + ".name")
                  workspace = required path "workspace" value |> absolutePath (path + ".workspace") }

    let private parseLimits (root: JsonElement) =
        match root.TryGetProperty "limits" with
        | false, _ -> defaults
        | true, raw ->
            let path = "limits"
            let value = objectValue path raw

            known
                path
                (set
                    [ "max_inline_bytes"
                      "max_referenced_bytes"
                      "max_input_bytes"
                      "max_provider_response_bytes"
                      "max_model_envelope_bytes"
                      "model_attempt_ms"
                      "operation_attempt_ms"
                      "max_pending_events"
                      "max_active_operations"
                      "max_reminders"
                      "max_subagents"
                      "max_concurrent_calls"
                      "max_tools"
                      "max_cadence_steps"
                      "max_context_bytes"
                      "max_history_facts"
                      "max_history_bytes"
                      "max_actions"
                      "max_goals"
                      "max_memories" ])
                value

            { maximumInlineUtf8Bytes =
                optionalPositiveInt64 path "max_inline_bytes" defaults.maximumInlineUtf8Bytes value
              maximumReferencedBytes =
                optionalPositiveInt64 path "max_referenced_bytes" defaults.maximumReferencedBytes value
              maximumInputUtf8Bytes = optionalPositiveInt path "max_input_bytes" defaults.maximumInputUtf8Bytes value
              maximumProviderResponseBytes =
                optionalPositiveInt path "max_provider_response_bytes" defaults.maximumProviderResponseBytes value
              maximumModelEnvelopeBytes =
                optionalPositiveInt64 path "max_model_envelope_bytes" defaults.maximumModelEnvelopeBytes value
              modelAttemptMilliseconds =
                optionalPositiveInt path "model_attempt_ms" defaults.modelAttemptMilliseconds value
              operationAttemptMilliseconds =
                optionalPositiveInt path "operation_attempt_ms" defaults.operationAttemptMilliseconds value
              maximumPendingEvents = optionalPositiveInt path "max_pending_events" defaults.maximumPendingEvents value
              maximumActiveOperations =
                optionalPositiveInt path "max_active_operations" defaults.maximumActiveOperations value
              maximumReminders = optionalPositiveInt path "max_reminders" defaults.maximumReminders value
              maximumSubagents = optionalPositiveInt path "max_subagents" defaults.maximumSubagents value
              maximumConcurrentCalls =
                optionalPositiveInt path "max_concurrent_calls" defaults.maximumConcurrentCalls value
              maximumTools = optionalPositiveInt path "max_tools" defaults.maximumTools value
              maximumCadenceSteps = optionalPositiveInt path "max_cadence_steps" defaults.maximumCadenceSteps value
              maximumContextUtf8Bytes =
                optionalPositiveInt64 path "max_context_bytes" defaults.maximumContextUtf8Bytes value
              maximumHistoryFacts = optionalPositiveInt path "max_history_facts" defaults.maximumHistoryFacts value
              maximumHistoryBytes = optionalPositiveInt64Value path "max_history_bytes" value
              maximumActions = optionalPositiveInt path "max_actions" defaults.maximumActions value
              maximumGoals = optionalPositiveInt path "max_goals" defaults.maximumGoals value
              maximumMemories = optionalPositiveInt path "max_memories" defaults.maximumMemories value }

    let parse config =
        try
            let root = AgentConfig.json config
            known "$" (set [ "model"; "sandbox"; "plugins"; "tools"; "peers"; "limits" ]) root

            let parsed =
                { model = parseModel root
                  sandbox = parseSandbox root
                  plugins = parsePlugins root
                  tools = parseTools root
                  peers = parsePeers root
                  limits = parseLimits root }

            if parsed.limits.maximumInlineUtf8Bytes > int64 Array.MaxLength then
                invalid "limits.max_inline_bytes" "no greater than the runtime array limit"

            if int64 parsed.limits.maximumInputUtf8Bytes > parsed.limits.maximumInlineUtf8Bytes then
                invalid "limits.max_input_bytes" "no greater than max_inline_bytes"

            if parsed.limits.maximumProviderResponseBytes > Array.MaxLength then
                invalid "limits.max_provider_response_bytes" "no greater than the runtime array limit"

            if parsed.limits.maximumModelEnvelopeBytes > int64 Array.MaxLength then
                invalid "limits.max_model_envelope_bytes" "no greater than the runtime array limit"

            if parsed.limits.maximumReminders > parsed.limits.maximumActiveOperations then
                invalid "limits.max_reminders" "no greater than max_active_operations"

            if parsed.tools.mcp.Length > parsed.limits.maximumTools then
                invalid "tools.mcp" "within max_tools"

            let sandboxShell = parsed.tools.local |> Option.exists _.shell

            if sandboxShell && parsed.sandbox.IsNone then
                invalid "sandbox" "present when tools.local.shell is enabled"

            match parsed.tools.local, parsed.sandbox with
            | Some local, Some sandbox when sandboxShell ->
                let comparison =
                    if OperatingSystem.IsWindows() then
                        StringComparison.OrdinalIgnoreCase
                    else
                        StringComparison.Ordinal

                if not (String.Equals(local.root, sandbox.workspace, comparison)) then
                    invalid "sandbox.workspace" "the same path as tools.local.root"
            | _ -> ()

            parsed.tools.mcp
            |> List.countBy _.prefix
            |> List.tryFind (fun (_, count) -> count > 1)
            |> Option.iter (fun (prefix, _) -> invalid "tools.mcp" (sprintf "unique prefixes; '%s' repeats" prefix))

            Ok parsed
        with :? FormatException as failure ->
            Error failure.Message
