namespace Galatea.App

open System
open System.IO
open System.Diagnostics
open System.Collections.Generic
open System.Collections.Concurrent
open System.Net.Http
open System.Runtime.ExceptionServices
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal McpAdapter =

    open McpDiscovery

    [<RequireQualifiedAccess>]
    type private Request =
        | ToolCall of serverName: string * arguments: JsonElement
        | Resources of ResourceRequest
        | Prompts of PromptRequest

    [<RequireQualifiedAccess>]
    type private Result =
        | ToolCall of JsonElement
        | ResourceList of JsonElement list
        | ResourceRead of JsonElement
        | PromptList of JsonElement list
        | PromptGet of JsonElement

    [<RequireQualifiedAccess>]
    type private ResultPart =
        | Text of string
        | Media of mediaType: string * bytes: byte[]
        | Reference of mediaType: string * bytes: byte[]

    [<Literal>]
    let private minimumResultBytes = 512L

    let private singleText input =
        match StateContent.content input with
        | [ AgentContent.Text text ] -> Ok(ExactText.value text)
        | _ -> Error "MCP input must be one JSON text value"

    let private parseRequest operation input =
        singleText input
        |> Result.bind (fun args ->
            match operation with
            | MountedOperation.ToolCall serverName ->
                parseArguments args
                |> Result.map (fun value -> Request.ToolCall(serverName, value))
            | MountedOperation.Resources -> parseResourceRequest args |> Result.map Request.Resources
            | MountedOperation.Prompts -> parsePromptRequest args |> Result.map Request.Prompts)

    let private invoke (c: Client) request =
        task {
            match request with
            | Request.ToolCall(serverName, arguments) ->
                let! result =
                    c.call
                        "tools/call"
                        {| name = serverName
                           arguments = arguments |}

                return Result.ToolCall result
            | Request.Resources ListResources ->
                let! items = listAll c "resources/list" "resources"
                return Result.ResourceList items
            | Request.Resources(ReadResource uri) ->
                let! result = c.call "resources/read" {| uri = uri |}
                return Result.ResourceRead result
            | Request.Prompts ListPrompts ->
                let! items = listAll c "prompts/list" "prompts"
                return Result.PromptList items
            | Request.Prompts(GetPrompt(name, arguments)) ->
                let! result =
                    c.call
                        "prompts/get"
                        {| name = name
                           arguments = arguments |> Option.map box |> Option.defaultValue emptyObj |}

                return Result.PromptGet result
        }

    let private rawResult =
        function
        | Result.ToolCall result
        | Result.ResourceRead result
        | Result.PromptGet result -> result.GetRawText()
        | Result.ResourceList items -> JsonSerializer.Serialize {| resources = items |}
        | Result.PromptList items -> JsonSerializer.Serialize {| prompts = items |}

    let private toolResultParts (response: JsonElement) =
        if response.ValueKind <> JsonValueKind.Object then
            Error "MCP tools/call result was not an object"
        else
            let parts = ResizeArray<ResultPart>()
            let issues = ResizeArray<string>()

            let structured =
                match response.TryGetProperty "structuredContent" with
                | true, value when value.ValueKind = JsonValueKind.Object -> Some value
                | true, _ ->
                    issues.Add "structuredContent was not an object"
                    None
                | false, _ -> None

            let content =
                match response.TryGetProperty "content" with
                | true, value when value.ValueKind = JsonValueKind.Array -> value.EnumerateArray() |> Seq.toList
                | false, _ when structured.IsSome -> []
                | false, _ ->
                    issues.Add "result.content was missing"
                    []
                | true, _ ->
                    issues.Add "result.content was not an array"
                    []

            for item in content do
                match item.TryGetProperty "type" with
                | true, kind when kind.ValueKind = JsonValueKind.String ->
                    match kind.GetString() with
                    | "text" ->
                        match item.TryGetProperty "text" with
                        | true, text when text.ValueKind = JsonValueKind.String ->
                            parts.Add(ResultPart.Text(text.GetString()))
                        | _ -> issues.Add "a text item had no string text"
                    | "image" ->
                        match item.TryGetProperty "data", item.TryGetProperty "mimeType" with
                        | (true, data), (true, mediaType) when
                            data.ValueKind = JsonValueKind.String
                            && mediaType.ValueKind = JsonValueKind.String
                            ->
                            match decodeImage "an image" (mediaType.GetString()) (data.GetString()) with
                            | Ok bytes -> parts.Add(ResultPart.Media(mediaType.GetString(), bytes))
                            | Error issue -> issues.Add issue
                        | _ -> issues.Add "an image item lacked data or mimeType"
                    | other -> issues.Add("unsupported MCP content type: " + other)
                | _ -> issues.Add "an MCP content item had no string type"

            structured
            |> Option.iter (fun value ->
                let separator = if parts.Count = 0 then "" else "\n"
                parts.Add(ResultPart.Text(separator + value.GetRawText())))

            if issues.Count > 0 then
                Error(String.concat "; " issues)
            elif parts.Count = 0 then
                Ok [ ResultPart.Text "(no content)" ]
            else
                Ok(List.ofSeq parts)

    let private resourceResultParts (response: JsonElement) =
        if response.ValueKind <> JsonValueKind.Object then
            Error "MCP resources/read result was not an object"
        else
            match response.TryGetProperty "contents" with
            | false, _ -> Error "MCP resources/read response was missing contents"
            | true, value when value.ValueKind <> JsonValueKind.Array ->
                Error "MCP resources/read contents was not an array"
            | true, value ->
                let parts = ResizeArray<ResultPart>()
                let issues = ResizeArray<string>()

                for item in value.EnumerateArray() do
                    match item.TryGetProperty "text" with
                    | true, text when text.ValueKind = JsonValueKind.String ->
                        parts.Add(ResultPart.Text(text.GetString()))
                    | _ ->
                        match item.TryGetProperty "blob", item.TryGetProperty "mimeType" with
                        | (true, blob), (true, mediaType) when
                            blob.ValueKind = JsonValueKind.String
                            && mediaType.ValueKind = JsonValueKind.String
                            ->
                            match decodeImage "a binary resource" (mediaType.GetString()) (blob.GetString()) with
                            | Ok bytes -> parts.Add(ResultPart.Media(mediaType.GetString(), bytes))
                            | Error issue -> issues.Add issue
                        | _ -> issues.Add "a resource item was neither text nor a typed blob"

                if issues.Count > 0 then
                    Error(String.concat "; " issues)
                elif parts.Count = 0 then
                    Ok [ ResultPart.Text "(empty resource)" ]
                else
                    Ok(List.ofSeq parts)

    let private promptResultParts (response: JsonElement) =
        if response.ValueKind <> JsonValueKind.Object then
            Error "MCP prompts/get result was not an object"
        else
            match response.TryGetProperty "messages" with
            | false, _ -> Error "MCP prompts/get response was missing messages"
            | true, value when value.ValueKind <> JsonValueKind.Array ->
                Error "MCP prompts/get messages was not an array"
            | true, value ->
                let messages = value.EnumerateArray() |> Seq.toList

                let line (message: JsonElement) =
                    let role = strElem message "role"

                    let text =
                        match message.TryGetProperty "content" with
                        | true, content when content.ValueKind = JsonValueKind.Object ->
                            match content.TryGetProperty "text" with
                            | true, item when item.ValueKind = JsonValueKind.String -> item.GetString()
                            | _ -> content.GetRawText()
                        | true, content -> content.GetRawText()
                        | _ -> ""

                    (if String.IsNullOrEmpty role then "" else role + ": ") + text

                Ok
                    [ ResultPart.Text(
                          if List.isEmpty messages then
                              "(empty prompt)"
                          else
                              messages |> List.map line |> String.concat "\n"
                      ) ]

    let private mapResult result =
        task {
            let isError =
                match result with
                | Result.ToolCall response when response.ValueKind = JsonValueKind.Object ->
                    match response.TryGetProperty "isError" with
                    | false, _ -> Ok false
                    | true, value when value.ValueKind = JsonValueKind.True -> Ok true
                    | true, value when value.ValueKind = JsonValueKind.False -> Ok false
                    | true, _ -> Error "MCP tools/call isError was not a boolean"
                | _ -> Ok false

            match isError with
            | Error issue -> return Error issue
            | Ok failed ->
                try
                    let mapped =
                        match result with
                        | Result.ToolCall response -> toolResultParts response
                        | Result.ResourceList items ->
                            listItemsText items (fun item ->
                                strElem item "uri"
                                + match strElem item "name" with
                                  | "" -> ""
                                  | name -> " — " + name)
                            |> ResultPart.Text
                            |> List.singleton
                            |> Ok
                        | Result.ResourceRead response -> resourceResultParts response
                        | Result.PromptList items ->
                            listItemsText items (fun item ->
                                strElem item "name"
                                + match strElem item "description" with
                                  | "" -> ""
                                  | description -> " — " + description)
                            |> ResultPart.Text
                            |> List.singleton
                            |> Ok
                        | Result.PromptGet response -> promptResultParts response

                    return mapped |> Result.map (fun parts -> failed, parts)
                with issue ->
                    return Error issue.Message
        }

    let private boundedDiagnostic (value: string) =
        if Format.scalarCount value > 256 then
            Format.prefixScalars 256 value
        else
            value

    let private metadata
        (transport: string)
        (mode: string)
        (status: string)
        (delivery: string)
        (isError: bool)
        (reason: string option)
        (digest: string option)
        (byteLength: int64 option)
        =
        let root = JsonObject()
        root["status"] <- JsonValue.Create status
        root["protocol"] <- JsonValue.Create "mcp"
        root["protocol_version"] <- JsonValue.Create protocolVersion
        root["transport"] <- JsonValue.Create transport
        root["mode"] <- JsonValue.Create mode
        root["delivery"] <- JsonValue.Create delivery
        root["is_error"] <- JsonValue.Create isError

        reason
        |> Option.iter (fun value -> root["reason"] <- JsonValue.Create(boundedDiagnostic value))

        digest
        |> Option.iter (fun value -> root["result_digest"] <- JsonValue.Create value)

        byteLength
        |> Option.iter (fun value -> root["result_bytes"] <- JsonValue.Create value)

        root.ToJsonString()

    let private contentSize parts =
        parts
        |> List.sumBy (function
            | ResultPart.Text text -> int64 (Utf8.byteCount text)
            | ResultPart.Media(_, bytes)
            | ResultPart.Reference(_, bytes) -> bytes.LongLength)

    let private tryContent contentLimits maximum agent metadata parts =
        let values = ResultPart.Text metadata :: parts

        if List.length values > contentLimits.maxParts || contentSize values > maximum then
            Error "MCP result exceeds retained-result capacity"
        else
            let inlineBytes =
                values
                |> List.sumBy (function
                    | ResultPart.Text text -> int64 (Utf8.byteCount text)
                    | _ -> 0L)

            let referencedBytes =
                values
                |> List.sumBy (function
                    | ResultPart.Media(_, bytes)
                    | ResultPart.Reference(_, bytes) -> bytes.LongLength
                    | _ -> 0L)

            if inlineBytes > contentLimits.maxInlineUtf8Bytes then
                Error "MCP result exceeds inline-text capacity"
            elif referencedBytes > contentLimits.maxReferencedBytes then
                Error "MCP result exceeds referenced-content capacity"
            else
                let converted = ResizeArray<AgentContent>()
                let mutable failure: string option = None

                for value in values do
                    if failure.IsNone then
                        match value with
                        | ResultPart.Text text ->
                            match ExactText.tryCreate contentLimits.maxInlineUtf8Bytes text with
                            | Ok exact -> converted.Add(AgentContent.Text exact)
                            | Error issue -> failure <- Some(sprintf "MCP text result is invalid: %A" issue)
                        | ResultPart.Media(mediaType, bytes)
                        | ResultPart.Reference(mediaType, bytes) as stored ->
                            match
                                Content.publish contentLimits.maxReferencedBytes (Agent.store agent) mediaType bytes
                            with
                            | Error issue -> failure <- Some(sprintf "MCP content publication failed: %A" issue.reason)
                            | Ok reference ->
                                converted.Add(
                                    match stored with
                                    | ResultPart.Media _ -> AgentContent.Media reference
                                    | ResultPart.Reference _ -> AgentContent.Reference reference
                                    | _ -> invalidOp "stored MCP result part changed kind"
                                )

                match failure with
                | Some issue -> Error issue
                | None ->
                    StateContent.tryCreate contentLimits (List.ofSeq converted)
                    |> Result.mapError (sprintf "MCP result content is invalid: %A")

    let private diagnostic contentLimits maximum agent transport mode status reason =
        let metadataText =
            metadata transport mode status "none" false (Some reason) None None

        match tryContent contentLimits maximum agent metadataText [] with
        | Ok content -> content
        | Error _ ->
            let minimal = metadata transport mode "unavailable" "none" false None None None

            let text =
                ExactText.tryCreate (min contentLimits.maxInlineUtf8Bytes maximum) minimal
                |> Result.defaultWith (fun issue ->
                    invalidOp (sprintf "validated MCP result capacity failed: %A" issue))

            StateContent.tryCreate contentLimits [ AgentContent.Text text ]
            |> Result.defaultWith (fun issue -> invalidOp (sprintf "validated MCP content shape failed: %A" issue))

    let private resultContent contentLimits maximum agent transport mode result =
        task {
            let fallback reason isError =
                let raw = rawResult result
                let rawBytes = Utf8.encode raw

                let digest =
                    ContentDigest.compute Int64.MaxValue rawBytes
                    |> Result.defaultWith (fun issue -> invalidOp (sprintf "MCP result digest failed: %A" issue))
                    |> ContentDigest.toText

                let omitted issue =
                    metadata
                        transport
                        mode
                        "mapping_unavailable"
                        "omitted_limit"
                        isError
                        (Some issue)
                        (Some digest)
                        (Some rawBytes.LongLength)
                    |> fun metadata ->
                        match tryContent contentLimits maximum agent metadata [] with
                        | Ok content -> content
                        | Error failure ->
                            diagnostic contentLimits maximum agent transport mode "mapping_unavailable" failure

                let inlineMetadata =
                    metadata transport mode "mapping_unavailable" "raw_json" isError (Some reason) None None

                match tryContent contentLimits maximum agent inlineMetadata [ ResultPart.Text raw ] with
                | Ok content -> content
                | Error _ ->
                    let referenceMetadata =
                        metadata transport mode "mapping_unavailable" "raw_json_ref" isError (Some reason) None None

                    match
                        tryContent
                            contentLimits
                            maximum
                            agent
                            referenceMetadata
                            [ ResultPart.Reference("application/json", rawBytes) ]
                    with
                    | Ok content -> content
                    | Error issue -> omitted issue

            let! mapped = mapResult result

            return
                match mapped with
                | Error issue ->
                    let isError =
                        match result with
                        | Result.ToolCall response when response.ValueKind = JsonValueKind.Object ->
                            match response.TryGetProperty "isError" with
                            | true, value when value.ValueKind = JsonValueKind.True -> true
                            | _ -> false
                        | _ -> false

                    fallback issue isError
                | Ok(isError, parts) ->
                    let metadataText = metadata transport mode "ok" "mapped" isError None None None

                    match tryContent contentLimits maximum agent metadataText parts with
                    | Ok content -> content
                    | Error issue -> fallback issue isError
        }

    let private implementationDigest implementationId =
        Canonical.fields [ "galatea-mcp-adapter-v1"; implementationId ]
        |> Utf8.encode
        |> ContentDigest.compute Int64.MaxValue
        |> Result.defaultWith (fun issue -> invalidOp (sprintf "MCP implementation digest failed: %A" issue))

    let private mountCredential options =
        let transportFields =
            match options.transport with
            | McpMountTransport.Stdio(maximumMessageBytes, command, arguments) ->
                [ "stdio"
                  maximumMessageBytes.ToString(Globalization.CultureInfo.InvariantCulture)
                  command
                  arguments.Length.ToString(Globalization.CultureInfo.InvariantCulture) ]
                @ arguments
            | McpMountTransport.Http(maximumResponseBytes, url) ->
                [ "http"
                  maximumResponseBytes.ToString(Globalization.CultureInfo.InvariantCulture)
                  url ]

        Canonical.fields (
            [ "galatea-mcp-authority-v1"
              protocolVersion
              options.prefix
              options.credential
              options.callTimeout.Ticks.ToString(Globalization.CultureInfo.InvariantCulture) ]
            @ transportFields
        )
        |> Utf8.encode
        |> ContentDigest.compute Int64.MaxValue
        |> Result.defaultWith (fun issue -> invalidOp (sprintf "MCP authority digest failed: %A" issue))
        |> ContentDigest.toText
        |> fun digest -> "mount:" + digest

    let private validateMount contentLimits attemptLimits (options: McpMountOptions) =
        let maximum =
            min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

        if String.IsNullOrWhiteSpace options.prefix then
            invalidArg (nameof options) "MCP mount prefix must be non-blank"

        if String.IsNullOrWhiteSpace options.authority then
            invalidArg (nameof options) "MCP mount authority must be non-blank"

        if String.IsNullOrWhiteSpace options.credential then
            invalidArg (nameof options) "MCP mount credential must be non-blank"

        match ExactText.tryCreate 64L options.prefix with
        | Ok _ when Format.isValidToolName options.prefix -> ()
        | _ -> invalidArg (nameof options) "MCP mount prefix must be a valid tool-name segment"

        match ExactText.tryCreate 256L options.authority with
        | Ok _ -> ()
        | Error _ -> invalidArg (nameof options) "MCP mount authority exceeds its text boundary"

        match ExactText.tryCreate 4096L options.credential with
        | Ok _ -> ()
        | Error _ -> invalidArg (nameof options) "MCP mount credential exceeds its text boundary"

        if options.discoveryTimeout <= TimeSpan.Zero then
            invalidArg (nameof options) "MCP discovery timeout must be positive"

        if options.callTimeout <= TimeSpan.Zero then
            invalidArg (nameof options) "MCP mount call timeout must be positive"

        if maximum < minimumResultBytes then
            invalidArg (nameof attemptLimits) "MCP mount result capacity must be at least 512 bytes"

        if contentLimits.maxParts < 2 then
            invalidArg (nameof contentLimits) "MCP mount content must allow at least two parts"

        match options.transport with
        | McpMountTransport.Stdio(maximumMessageBytes, command, arguments) ->
            if
                maximumMessageBytes <= 0
                || String.IsNullOrWhiteSpace command
                || arguments.Length > 64
            then
                invalidArg (nameof options) "MCP mount stdio transport is invalid"
        | McpMountTransport.Http(maximumResponseBytes, url) ->
            let validUrl =
                match Uri.TryCreate(url, UriKind.Absolute) with
                | true, uri ->
                    (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
                    && not (String.IsNullOrWhiteSpace uri.Host)
                | false, _ -> false

            if maximumResponseBytes <= 0 || not validUrl then
                invalidArg (nameof options) "MCP mount HTTP transport is invalid"

        mountCredential options

    let private adapter
        contentLimits
        maximum
        agent
        transport
        mode
        (client: Client)
        (declaration: MountedDeclaration)
        implementation
        =
        let diagnostic status reason =
            diagnostic contentLimits maximum agent transport mode status reason

        let prepare input =
            match parseRequest declaration.operation input with
            | Error issue -> Error(diagnostic "refused" issue)
            | Ok request ->
                Ok(fun _ (cancellation: CancellationToken) ->
                    task {
                        if cancellation.IsCancellationRequested then
                            return
                                ToolInvocation.Refused(
                                    diagnostic "refused" "MCP invocation was cancelled before dispatch",
                                    Some ResourceUsage.zero
                                )
                        else
                            try
                                let! result = (invoke client request).WaitAsync(cancellation)

                                let! content =
                                    task {
                                        try
                                            return! resultContent contentLimits maximum agent transport mode result
                                        with issue ->
                                            return
                                                diagnostic
                                                    "mapping_unavailable"
                                                    ("MCP result mapping failed: " + issue.Message)
                                    }

                                return ToolInvocation.Completed(content, Some ResourceUsage.zero)
                            with
                            | :? SessionExpiredException as issue ->
                                return
                                    ToolInvocation.Refused(
                                        diagnostic "session_expired" issue.Message,
                                        Some ResourceUsage.zero
                                    )
                            | :? OperationCanceledException as issue ->
                                return
                                    ToolInvocation.Uncertain(
                                        diagnostic "uncertain" issue.Message,
                                        Some ResourceUsage.zero
                                    )
                            | issue ->
                                return
                                    ToolInvocation.Uncertain(
                                        diagnostic "uncertain" issue.Message,
                                        Some ResourceUsage.zero
                                    )
                    })

        let reconcile _ _ =
            Task.FromResult(
                ToolReconciliation.StillUnknown(
                    Some(
                        diagnostic "recovery_unknown" "the MCP endpoint supplied no call-linked reconciliation evidence"
                    ),
                    Some ResourceUsage.zero
                )
            )

        ToolAdapter.create implementation prepare reconcile

    let private registration
        contentLimits
        maximum
        agent
        client
        bindingCredential
        attemptLimits
        resources
        reservation
        options
        declaration
        =
        let implementation = implementationDigest declaration.implementationId

        let transport, mode, adapterName =
            match options.transport with
            | McpMountTransport.Stdio _ -> "stdio", "unconfined", "galatea-mcp-stdio-unconfined"
            | McpMountTransport.Http _ -> "http", "remote", "galatea-mcp-http"

        let binding =
            ActionBinding.tryCreate adapterName implementation options.authority bindingCredential
            |> Result.defaultWith (fun issue -> invalidOp (sprintf "MCP mount binding is invalid: %A" issue))

        { discovery =
            { name = declaration.publicName
              description = declaration.description
              inputSchema = declaration.schema
              adapter = adapter contentLimits maximum agent transport mode client declaration implementation }
          grant =
            { binding = binding
              limits = attemptLimits
              resources = resources
              reservation = reservation
              notificationRule = None
              safety =
                { effect = Some ActionEffectKind.Mutating
                  repeatability = Some Repeatability.unsafeToRepeat
                  conflicts = Some ConflictScope.broad
                  recovery = Some RecoveryRule.ReconcileOnly } }
          availability = ToolAvailability.Published }

    let internal mountClient
        stateLimits
        publicationLimits
        maximumEntries
        agent
        attemptLimits
        resources
        reservation
        options
        client
        : Task<ToolRegistration list * Client> =
        task {
            let contentLimits = StateLimits.content stateLimits
            let mutable discoveryStarted = false
            let mutable discovered = false

            try
                let bindingCredential = validateMount contentLimits attemptLimits options

                let maximum =
                    min contentLimits.maxInlineUtf8Bytes (ActionAttemptLimits.maximumResultBytes attemptLimits)

                discoveryStarted <- true
                let! declarations, connected = discoverClient options.prefix options.discoveryTimeout client
                discovered <- true

                let registrations =
                    declarations
                    |> List.map (
                        registration
                            contentLimits
                            maximum
                            agent
                            connected
                            bindingCredential
                            attemptLimits
                            resources
                            reservation
                            options
                    )

                match ToolRegistry.tryCreate publicationLimits maximumEntries registrations with
                | Error issue -> return invalidOp (sprintf "MCP discovery cannot be published: %A" issue)
                | Ok _ -> return registrations, connected
            with issue ->
                if not discoveryStarted || discovered then
                    try
                        client.dispose ()
                    with _ ->
                        ()

                let original = ExceptionDispatchInfo.Capture issue
                original.Throw()
                return Unchecked.defaultof<ToolRegistration list * Client>
        }

    let mount
        stateLimits
        publicationLimits
        maximumEntries
        agent
        attemptLimits
        resources
        reservation
        options
        : Task<ToolRegistration list * Client> =
        let contentLimits = StateLimits.content stateLimits
        validateMount contentLimits attemptLimits options |> ignore

        let client =
            match options.transport with
            | McpMountTransport.Stdio(maximumMessageBytes, command, arguments) ->
                stdioTransport maximumMessageBytes command arguments
                |> connect options.callTimeout
            | McpMountTransport.Http(maximumResponseBytes, url) ->
                connectHttp options.callTimeout maximumResponseBytes url

        mountClient
            stateLimits
            publicationLimits
            maximumEntries
            agent
            attemptLimits
            resources
            reservation
            options
            client
