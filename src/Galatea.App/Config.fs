namespace Galatea.App

open System
open System.IO
open System.Text.Json
open Galatea.Core

[<Struct>]
type PeerName = private PeerName of string

module PeerName =

    let tryCreate (value: string) =
        if String.IsNullOrWhiteSpace value then
            Error "peer name must not be blank"
        else
            match ExactText.tryCreate 128L value with
            | Ok _ -> Ok(PeerName value)
            | Error failure -> Error(sprintf "peer name is invalid: %A" failure)

    let value (PeerName value) = value

type PeerSpec =
    private
        { nameValue: PeerName
          agentDirectoryValue: string }

module PeerSpec =
    let internal create name agentDirectory =
        { nameValue = name
          agentDirectoryValue = agentDirectory }

    let name spec = spec.nameValue
    let agentDirectory spec = spec.agentDirectoryValue

[<RequireQualifiedAccess>]
type PeerConfigFailure =
    | InvalidLimit
    | LimitExceeded
    | Invalid of message: string

module PeerConfig =

    let private invalid message =
        Error(PeerConfigFailure.Invalid message)

    let private normalizePath peer value =
        if String.IsNullOrWhiteSpace value || not (Path.IsPathFullyQualified value) then
            invalid (sprintf "peer '%s' requires an absolute agent directory" peer)
        else
            try
                Ok(Path.GetFullPath value)
            with
            | :? ArgumentException
            | :? NotSupportedException
            | :? PathTooLongException -> invalid (sprintf "peer '%s' has an invalid agent directory" peer)

    let private parsePeer (property: JsonProperty) =
        match PeerName.tryCreate property.Name with
        | Error failure -> invalid failure
        | Ok name when property.Value.ValueKind <> JsonValueKind.Object ->
            invalid (sprintf "peer '%s' must be an object" property.Name)
        | Ok name ->
            let fields = property.Value.EnumerateObject() |> Seq.toList

            match fields with
            | [ field ] when String.Equals(field.Name, "agent", StringComparison.Ordinal) ->
                if
                    field.Value.ValueKind <> JsonValueKind.String
                    || isNull (field.Value.GetString())
                then
                    invalid (sprintf "peer '%s'.agent must be a string" property.Name)
                else
                    normalizePath property.Name (field.Value.GetString())
                    |> Result.map (PeerSpec.create name)
            | _ -> invalid (sprintf "peer '%s' accepts only the required field 'agent'" property.Name)

    let parse maximumPeers config =
        if maximumPeers < 0 then
            Error PeerConfigFailure.InvalidLimit
        else
            let root = AgentConfig.json config

            match root.TryGetProperty "peers" with
            | false, _ -> Ok []
            | true, peers when peers.ValueKind <> JsonValueKind.Object -> invalid "peers must be an object"
            | true, peers ->
                let properties = peers.EnumerateObject() |> Seq.toList

                if properties.Length > maximumPeers then
                    Error PeerConfigFailure.LimitExceeded
                else
                    let rec collect values =
                        function
                        | [] ->
                            values
                            |> List.sortWith (fun left right ->
                                StringComparer.Ordinal.Compare(
                                    left |> PeerSpec.name |> PeerName.value,
                                    right |> PeerSpec.name |> PeerName.value
                                ))
                            |> Ok
                        | head :: tail ->
                            match parsePeer head with
                            | Ok peer -> collect (peer :: values) tail
                            | Error failure -> Error failure

                    collect [] properties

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
      account: string
      model: string
      baseUrl: string option
      keyEnvironment: string option
      authenticationFile: string option
      maximumTokens: int option
      reasoningEffort: string option }

type ConfiguredShell =
    { program: string
      arguments: string list }

type ConfiguredLocal =
    { root: string
      excluded: string list
      files: bool
      shell: ConfiguredShell option }

type ConfiguredSubagents =
    { environment: string
      workingDirectory: string
      tools: string list }

[<RequireQualifiedAccess>]
type ConfiguredMcpTransport =
    | Stdio of maximumMessageBytes: int * command: string * arguments: string list
    | Http of maximumResponseBytes: int * url: string

type ConfiguredMcp =
    { prefix: string
      authority: string
      credential: string
      discoveryTimeoutMilliseconds: int
      callTimeoutMilliseconds: int
      transport: ConfiguredMcpTransport }

type ConfiguredTools =
    { state: bool
      skills: bool
      local: ConfiguredLocal option
      subagents: ConfiguredSubagents option
      mcp: ConfiguredMcp list }

type LimitSettings =
    { maximumInlineUtf8Bytes: int64
      maximumReferencedBytes: int64
      maximumInputUtf8Bytes: int
      maximumProviderResponseBytes: int
      maximumModelEnvelopeBytes: int64
      modelAttemptMilliseconds: int64
      actionAttemptMilliseconds: int64
      totalCapacityUnits: int64
      recoveryReserveUnits: int64
      maximumPendingEvents: int
      maximumThreads: int
      maximumTools: int
      maximumCadenceSteps: int
      maximumReminders: int
      maximumSubagents: int
      maximumContextUnits: int64
      availableContextUnits: int64
      responseReserveUnits: int64
      contextRecoveryReserveUnits: int64 }

type HostConfig =
    { model: ConfiguredModel
      tools: ConfiguredTools
      limits: LimitSettings }

module HostConfig =

    let defaults =
        { maximumInlineUtf8Bytes = 64L * 1024L
          maximumReferencedBytes = 64L * 1024L * 1024L
          maximumInputUtf8Bytes = 64 * 1024
          maximumProviderResponseBytes = 8 * 1024 * 1024
          maximumModelEnvelopeBytes = 16L * 1024L * 1024L
          modelAttemptMilliseconds = 10L * 60L * 1000L
          actionAttemptMilliseconds = 10L * 60L * 1000L
          totalCapacityUnits = 1_000_000_000L
          recoveryReserveUnits = 10_000_000L
          maximumPendingEvents = 128
          maximumThreads = 64
          maximumTools = 256
          maximumCadenceSteps = 256
          maximumReminders = 64
          maximumSubagents = 8
          maximumContextUnits = 8_000_000L
          availableContextUnits = 6_000_000L
          responseReserveUnits = 1_000_000L
          contextRecoveryReserveUnits = 1_000_000L }

    let private invalid path expected =
        raise (FormatException(sprintf "configuration field '%s' must be %s" path expected))

    let private objectValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.Object then
            invalid path "an object"

        value

    let private known path allowed (value: JsonElement) =
        value
        |> objectValue path
        |> _.EnumerateObject()
        |> Seq.tryFind (fun property -> not (Set.contains property.Name allowed))
        |> Option.iter (fun property -> invalid (path + "." + property.Name) "a recognized field")

    let private required (path: string) (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | true, field -> field
        | false, _ -> invalid (path + "." + name) "present"

    let private stringValue path (value: JsonElement) =
        if value.ValueKind <> JsonValueKind.String || isNull (value.GetString()) then
            invalid path "a string"

        value.GetString()

    let private nonBlank path value =
        let text = stringValue path value

        if String.IsNullOrWhiteSpace text then
            invalid path "a non-blank string"

        text

    let private optionalString (path: string) (name: string) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> None
        | true, field -> Some(nonBlank (path + "." + name) field)

    let private optionalBoolean (path: string) (name: string) (fallback: bool) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> fallback
        | true, field when field.ValueKind = JsonValueKind.True -> true
        | true, field when field.ValueKind = JsonValueKind.False -> false
        | true, _ -> invalid (path + "." + name) "a boolean"

    let private positiveInt64 path (value: JsonElement) =
        let mutable parsed = 0L

        if not (value.TryGetInt64(&parsed)) || parsed <= 0L then
            invalid path "a positive whole number"

        parsed

    let private positiveInt path (value: JsonElement) =
        let parsed = positiveInt64 path value

        if parsed > int64 Int32.MaxValue then
            invalid path "a positive whole number no greater than 2147483647"

        int parsed

    let private optionalPositiveInt64 (path: string) (name: string) (fallback: int64) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> fallback
        | true, field -> positiveInt64 (path + "." + name) field

    let private optionalPositiveInt (path: string) (name: string) (fallback: int) (value: JsonElement) =
        match value.TryGetProperty name with
        | false, _ -> fallback
        | true, field -> positiveInt (path + "." + name) field

    let private normalizedAbsoluteText path (text: string) =
        if not (Path.IsPathFullyQualified text) then
            invalid path "an absolute path"

        try
            Path.GetFullPath text
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> invalid path "a valid absolute path"

    let private normalizedAbsolutePath path value =
        nonBlank path value |> normalizedAbsoluteText path

    let private validUrl path value =
        let text = nonBlank path value

        match Uri.TryCreate(text, UriKind.Absolute) with
        | true, uri when
            (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
            && not (String.IsNullOrWhiteSpace uri.Host)
            ->
            text
        | _ -> invalid path "an absolute HTTP or HTTPS URL"

    let private stringArray path maximum (value: JsonElement) =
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
              account = "galatea.model.stub"
              model = "deterministic-stub"
              baseUrl = None
              keyEnvironment = None
              authenticationFile = None
              maximumTokens = None
              reasoningEffort = None }
        | ConfiguredProviderKind.OpenAiChat
        | ConfiguredProviderKind.OpenAiResponses
        | ConfiguredProviderKind.Anthropic ->
            known
                path
                (set
                    [ "kind"
                      "account"
                      "model"
                      "base_url"
                      "key_env"
                      "max_tokens"
                      "reasoning_effort" ])
                value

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
              account = required path "account" value |> nonBlank (path + ".account")
              model = required path "model" value |> nonBlank (path + ".model")
              baseUrl =
                value.TryGetProperty "base_url"
                |> function
                    | false, _ -> None
                    | true, field -> Some(validUrl (path + ".base_url") field)
              keyEnvironment = Some keyEnvironment
              authenticationFile = None
              maximumTokens = maximumTokens
              reasoningEffort = optionalString path "reasoning_effort" value }
        | ConfiguredProviderKind.OpenAiChatGpt
        | ConfiguredProviderKind.OpenAiChatGptLite ->
            known path (set [ "kind"; "account"; "model"; "auth_file"; "reasoning_effort" ]) value

            { kind = kind
              account = required path "account" value |> nonBlank (path + ".account")
              model = required path "model" value |> nonBlank (path + ".model")
              baseUrl = None
              keyEnvironment = None
              authenticationFile =
                value.TryGetProperty "auth_file"
                |> function
                    | false, _ -> None
                    | true, field -> Some(normalizedAbsolutePath (path + ".auth_file") field)
              maximumTokens = None
              reasoningEffort = optionalString path "reasoning_effort" value }

    let private parseShell path value =
        let value = objectValue path value
        known path (set [ "program"; "arguments" ]) value

        { program = required path "program" value |> normalizedAbsolutePath (path + ".program")
          arguments =
            match value.TryGetProperty "arguments" with
            | false, _ -> []
            | true, arguments -> stringArray (path + ".arguments") 64 arguments }

    let private parseLocal path value =
        let value = objectValue path value
        known path (set [ "root"; "exclude"; "files"; "shell" ]) value

        { root = required path "root" value |> normalizedAbsolutePath (path + ".root")
          excluded =
            match value.TryGetProperty "exclude" with
            | false, _ -> []
            | true, excluded ->
                stringArray (path + ".exclude") 64 excluded
                |> List.mapi (fun index item -> normalizedAbsoluteText (sprintf "%s.exclude[%d]" path index) item)
          files = optionalBoolean path "files" true value
          shell =
            match value.TryGetProperty "shell" with
            | false, _ -> None
            | true, shell -> Some(parseShell (path + ".shell") shell) }

    let private parseSubagents path value =
        let value = objectValue path value
        known path (set [ "environment"; "working_directory"; "tools" ]) value

        let tools =
            match value.TryGetProperty "tools" with
            | false, _ -> []
            | true, tools -> stringArray (path + ".tools") 128 tools

        if tools.Length <> (tools |> List.distinct |> List.length) then
            invalid (path + ".tools") "an array without duplicate names"

        { environment = required path "environment" value |> nonBlank (path + ".environment")
          workingDirectory =
            required path "working_directory" value
            |> normalizedAbsolutePath (path + ".working_directory")
          tools = tools }

    let private parseMcp index value =
        let path = sprintf "tools.mcp[%d]" index
        let value = objectValue path value

        known
            path
            (set
                [ "prefix"
                  "authority"
                  "credential"
                  "discovery_timeout_ms"
                  "call_timeout_ms"
                  "transport" ])
            value

        let transportPath = path + ".transport"
        let transport = required path "transport" value |> objectValue transportPath

        let kind =
            required transportPath "kind" transport |> nonBlank (transportPath + ".kind")

        let transportValue =
            match kind with
            | "stdio" ->
                known transportPath (set [ "kind"; "command"; "arguments"; "max_message_bytes" ]) transport

                let maximum =
                    required transportPath "max_message_bytes" transport
                    |> positiveInt (transportPath + ".max_message_bytes")

                let arguments =
                    match transport.TryGetProperty "arguments" with
                    | false, _ -> []
                    | true, values -> stringArray (transportPath + ".arguments") 64 values

                ConfiguredMcpTransport.Stdio(
                    maximum,
                    required transportPath "command" transport
                    |> nonBlank (transportPath + ".command"),
                    arguments
                )
            | "http" ->
                known transportPath (set [ "kind"; "url"; "max_response_bytes" ]) transport

                ConfiguredMcpTransport.Http(
                    required transportPath "max_response_bytes" transport
                    |> positiveInt (transportPath + ".max_response_bytes"),
                    required transportPath "url" transport |> validUrl (transportPath + ".url")
                )
            | _ -> invalid (transportPath + ".kind") "stdio or http"

        { prefix = required path "prefix" value |> nonBlank (path + ".prefix")
          authority = required path "authority" value |> nonBlank (path + ".authority")
          credential = required path "credential" value |> nonBlank (path + ".credential")
          discoveryTimeoutMilliseconds =
            required path "discovery_timeout_ms" value
            |> positiveInt (path + ".discovery_timeout_ms")
          callTimeoutMilliseconds = required path "call_timeout_ms" value |> positiveInt (path + ".call_timeout_ms")
          transport = transportValue }

    let private parseTools (root: JsonElement) =
        match root.TryGetProperty "tools" with
        | false, _ ->
            { state = true
              skills = true
              local = None
              subagents = None
              mcp = [] }
        | true, raw ->
            let path = "tools"
            let value = objectValue path raw
            known path (set [ "state"; "skills"; "local"; "subagents"; "mcp" ]) value

            let mcp =
                match value.TryGetProperty "mcp" with
                | false, _ -> []
                | true, mounts when mounts.ValueKind = JsonValueKind.Array ->
                    mounts.EnumerateArray() |> Seq.mapi parseMcp |> Seq.toList
                | true, _ -> invalid (path + ".mcp") "an array"

            { state = optionalBoolean path "state" true value
              skills = optionalBoolean path "skills" true value
              local =
                match value.TryGetProperty "local" with
                | false, _ -> None
                | true, local -> Some(parseLocal (path + ".local") local)
              subagents =
                match value.TryGetProperty "subagents" with
                | false, _ -> None
                | true, subagents -> Some(parseSubagents (path + ".subagents") subagents)
              mcp = mcp }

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
                      "action_attempt_ms"
                      "total_capacity_units"
                      "recovery_reserve_units"
                      "max_pending_events"
                      "max_threads"
                      "max_tools"
                      "max_cadence_steps"
                      "max_reminders"
                      "max_subagents"
                      "max_context_units"
                      "available_context_units"
                      "response_reserve_units"
                      "context_recovery_reserve_units" ])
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
                optionalPositiveInt64 path "model_attempt_ms" defaults.modelAttemptMilliseconds value
              actionAttemptMilliseconds =
                optionalPositiveInt64 path "action_attempt_ms" defaults.actionAttemptMilliseconds value
              totalCapacityUnits = optionalPositiveInt64 path "total_capacity_units" defaults.totalCapacityUnits value
              recoveryReserveUnits =
                optionalPositiveInt64 path "recovery_reserve_units" defaults.recoveryReserveUnits value
              maximumPendingEvents = optionalPositiveInt path "max_pending_events" defaults.maximumPendingEvents value
              maximumThreads = optionalPositiveInt path "max_threads" defaults.maximumThreads value
              maximumTools = optionalPositiveInt path "max_tools" defaults.maximumTools value
              maximumCadenceSteps = optionalPositiveInt path "max_cadence_steps" defaults.maximumCadenceSteps value
              maximumReminders = optionalPositiveInt path "max_reminders" defaults.maximumReminders value
              maximumSubagents = optionalPositiveInt path "max_subagents" defaults.maximumSubagents value
              maximumContextUnits = optionalPositiveInt64 path "max_context_units" defaults.maximumContextUnits value
              availableContextUnits =
                optionalPositiveInt64 path "available_context_units" defaults.availableContextUnits value
              responseReserveUnits =
                optionalPositiveInt64 path "response_reserve_units" defaults.responseReserveUnits value
              contextRecoveryReserveUnits =
                optionalPositiveInt64 path "context_recovery_reserve_units" defaults.contextRecoveryReserveUnits value }

    let parse config =
        try
            let root = AgentConfig.json config
            known "$" (set [ "model"; "tools"; "limits"; "peers" ]) root

            let parsed =
                { model = parseModel root
                  tools = parseTools root
                  limits = parseLimits root }

            if parsed.limits.maximumInlineUtf8Bytes > int64 Array.MaxLength then
                invalid "limits.max_inline_bytes" "no greater than the runtime array limit"

            if int64 parsed.limits.maximumInputUtf8Bytes > parsed.limits.maximumInlineUtf8Bytes then
                invalid "limits.max_input_bytes" "no greater than max_inline_bytes"

            if parsed.limits.maximumProviderResponseBytes > Array.MaxLength then
                invalid "limits.max_provider_response_bytes" "no greater than the runtime array limit"

            if parsed.limits.maximumModelEnvelopeBytes > int64 Array.MaxLength then
                invalid "limits.max_model_envelope_bytes" "no greater than the runtime array limit"

            if parsed.limits.recoveryReserveUnits >= parsed.limits.totalCapacityUnits then
                invalid "limits.recovery_reserve_units" "less than total_capacity_units"

            let maximumContext = parsed.limits.maximumContextUnits
            let availableContext = parsed.limits.availableContextUnits
            let responseReserve = parsed.limits.responseReserveUnits
            let recoveryReserve = parsed.limits.contextRecoveryReserveUnits

            if
                availableContext > maximumContext
                || responseReserve > maximumContext - availableContext
                || recoveryReserve > maximumContext - availableContext - responseReserve
            then
                invalid "limits" "context availability and reserves whose sum does not exceed max_context_units"

            if parsed.tools.mcp.Length > parsed.limits.maximumTools then
                invalid "tools.mcp" "within max_tools"

            Ok parsed
        with :? FormatException as failure ->
            Error failure.Message
