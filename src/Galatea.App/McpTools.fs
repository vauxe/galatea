namespace Galatea.App

open System
open System.Globalization
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

type MountedTools =
    { registrations: ToolRegistration list
      close: unit -> unit }

module McpTools =

    type private ResultPart =
        | Text of string
        | Media of mediaType: string * bytes: byte[]

    let private diagnostic (limits: ContentLimits) value =
        let text =
            if int64 (Utf8.byteCount value) <= limits.maxInlineUtf8Bytes then
                value
            else
                "MCP result could not be retained"

        match ExactText.tryCreate limits.maxInlineUtf8Bytes text with
        | Error failure -> invalidOp (sprintf "invalid MCP diagnostic text: %A" failure)
        | Ok exact ->
            AgentContent.tryCreate limits [ ContentPart.Text exact ]
            |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid MCP diagnostic: %A" failure))

    let private resultParts maximumMediaBytes (response: JsonElement) =
        if response.ValueKind <> JsonValueKind.Object then
            Error "MCP tools/call result must be an object"
        else
            let isError =
                match response.TryGetProperty "isError" with
                | false, _ -> Ok false
                | true, value when value.ValueKind = JsonValueKind.True -> Ok true
                | true, value when value.ValueKind = JsonValueKind.False -> Ok false
                | true, _ -> Error "MCP tools/call result field 'isError' must be a boolean"

            let content =
                match response.TryGetProperty "content" with
                | false, _ -> Ok []
                | true, value when value.ValueKind = JsonValueKind.Array -> Ok(value.EnumerateArray() |> Seq.toList)
                | true, _ -> Error "MCP tools/call result field 'content' must be an array"

            match isError, content with
            | Error failure, _
            | _, Error failure -> Error failure
            | Ok failed, Ok items ->
                let rec convert converted (remaining: JsonElement list) =
                    match remaining with
                    | [] ->
                        let structured =
                            match response.TryGetProperty "structuredContent" with
                            | false, _ -> Ok []
                            | true, value when value.ValueKind = JsonValueKind.Object -> Ok [ Text(value.GetRawText()) ]
                            | true, _ -> Error "MCP tools/call result field 'structuredContent' must be an object"

                        structured
                        |> Result.map (fun values ->
                            let parts = List.rev converted @ values
                            failed, if List.isEmpty parts then [ Text "{}" ] else parts)
                    | item :: tail ->
                        if item.ValueKind <> JsonValueKind.Object then
                            Error "MCP content items must be objects"
                        else
                            match item.TryGetProperty "type" with
                            | true, kind when kind.ValueKind = JsonValueKind.String ->
                                match kind.GetString() with
                                | "text" ->
                                    match item.TryGetProperty "text" with
                                    | true, text when text.ValueKind = JsonValueKind.String ->
                                        convert (Text(text.GetString()) :: converted) tail
                                    | _ -> Error "MCP text content requires string field 'text'"
                                | "image" ->
                                    match item.TryGetProperty "data", item.TryGetProperty "mimeType" with
                                    | (true, data), (true, mediaType) when
                                        data.ValueKind = JsonValueKind.String
                                        && mediaType.ValueKind = JsonValueKind.String
                                        ->
                                        McpDiscovery.decodeImage
                                            maximumMediaBytes
                                            "MCP image"
                                            (mediaType.GetString())
                                            (data.GetString())
                                        |> Result.bind (fun bytes ->
                                            convert (Media(mediaType.GetString(), bytes) :: converted) tail)
                                    | _ -> Error "MCP image content requires string fields 'data' and 'mimeType'"
                                | "audio" ->
                                    match item.TryGetProperty "data", item.TryGetProperty "mimeType" with
                                    | (true, data), (true, mediaType) when
                                        data.ValueKind = JsonValueKind.String
                                        && mediaType.ValueKind = JsonValueKind.String
                                        ->
                                        McpDiscovery.decodeAudio
                                            maximumMediaBytes
                                            "MCP audio"
                                            (mediaType.GetString())
                                            (data.GetString())
                                        |> Result.bind (fun bytes ->
                                            convert (Media(mediaType.GetString(), bytes) :: converted) tail)
                                    | _ -> Error "MCP audio content requires string fields 'data' and 'mimeType'"
                                | value -> Error(sprintf "unsupported MCP content type '%s'" value)
                            | _ -> Error "MCP content items require string field 'type'"

                convert [] items

    let private stateContent (limits: ContentLimits) (clock: unit -> int64) (store: AgentStore) parts =
        let values = ResizeArray<ContentPart>()

        let publish mediaType bytes kind =
            AgentContentStore.publish limits.maxReferencedBytes (clock ()) store mediaType bytes
            |> Result.mapError (sprintf "MCP content publication failed: %A")
            |> Result.map kind

        let rec textFitsInline remaining =
            function
            | [] -> Ok true
            | Media _ :: tail -> textFitsInline remaining tail
            | Text value :: tail ->
                try
                    let length = int64 (Utf8.byteCount value)

                    if length > remaining then
                        Ok false
                    else
                        textFitsInline (remaining - length) tail
                with :? EncoderFallbackException ->
                    Error "MCP text result is not valid UTF-8"

        textFitsInline limits.maxInlineUtf8Bytes parts
        |> Result.bind (fun keepTextInline ->
            let rec addParts =
                function
                | [] -> Ok()
                | Text value :: tail when keepTextInline ->
                    ExactText.tryCreate limits.maxInlineUtf8Bytes value
                    |> Result.mapError (sprintf "MCP text result is invalid: %A")
                    |> Result.bind (fun content ->
                        values.Add(ContentPart.Text content)
                        addParts tail)
                | Text value :: tail ->
                    try
                        publish "text/plain; charset=utf-8" (Utf8.encode value) ContentPart.Reference
                        |> Result.bind (fun content ->
                            values.Add content
                            addParts tail)
                    with :? EncoderFallbackException ->
                        Error "MCP text result is not valid UTF-8"
                | Media(mediaType, bytes) :: tail ->
                    publish mediaType bytes ContentPart.Media
                    |> Result.bind (fun content ->
                        values.Add content
                        addParts tail)

            addParts parts)
        |> Result.bind (fun () ->
            AgentContent.tryCreate limits (List.ofSeq values)
            |> Result.mapError (sprintf "MCP result is invalid: %A"))

    let private mountIdentity (options: McpMountOptions) =
        [ yield "prefix=" + options.prefix
          yield
              "discovery-ms="
              + options.discoveryTimeout.TotalMilliseconds.ToString("R", CultureInfo.InvariantCulture)
          yield
              "call-ms="
              + options.callTimeout.TotalMilliseconds.ToString("R", CultureInfo.InvariantCulture)
          match options.transport with
          | McpMountTransport.Stdio(maximum, command, arguments) ->
              yield "transport=stdio"
              yield "maximum=" + maximum.ToString(CultureInfo.InvariantCulture)
              yield "command=" + command

              for argument in arguments do
                  yield "argument=" + argument
          | McpMountTransport.Http(maximum, url) ->
              yield "transport=http"
              yield "maximum=" + maximum.ToString(CultureInfo.InvariantCulture)
              yield "url=" + url ]

    let private handler (limits: ContentLimits) clock store (client: McpClient) mountIdentity serverName =
        { adapter = "mcp:" + serverName
          fingerprint = CapabilityFingerprint.derive ("mcp" :: serverName :: mountIdentity)
          replayPolicy = ReplayPolicy.AtMostOnce
          createsResultEvent = true
          exclusionKey = fun _ _ -> Ok None
          reconcile = None
          execute =
            fun _ call cancellation ->
                task {
                    match call with
                    | CapabilityCall.Tool request ->
                        match ToolJson.singleText "MCP tool" (ToolRequest.input request) with
                        | Error failure -> return CallOutcome.Refused(diagnostic limits failure)
                        | Ok raw ->
                            match MachineJson.parseObject "MCP tool arguments" raw with
                            | Error failure -> return CallOutcome.Refused(diagnostic limits failure)
                            | Ok arguments ->
                                cancellation.ThrowIfCancellationRequested()

                                try
                                    let! response =
                                        client.call
                                            "tools/call"
                                            {| name = serverName
                                               arguments = arguments |}

                                    match resultParts limits.maxReferencedBytes response with
                                    | Error failure -> return CallOutcome.Indeterminate(diagnostic limits failure)
                                    | Ok(failed, parts) ->
                                        match stateContent limits clock store parts with
                                        | Error failure -> return CallOutcome.Indeterminate(diagnostic limits failure)
                                        | Ok content when failed -> return CallOutcome.Failed content
                                        | Ok content -> return CallOutcome.Returned(Some content)
                                with :? McpSessionExpiredException as failure ->
                                    return CallOutcome.Refused(diagnostic limits failure.Message)
                    | _ -> return CallOutcome.Refused(diagnostic limits "MCP handles tool calls")
                } }

    let internal mountClient limits clock store (options: McpMountOptions) (connected: McpClient) =
        task {
            let! declarations, mounted = McpDiscovery.discoverClient options.prefix options.discoveryTimeout connected

            let registrations =
                declarations
                |> List.map (fun declaration ->
                    { name = declaration.publicName
                      description = declaration.description
                      inputSchema = declaration.schema
                      handler = handler limits clock store mounted (mountIdentity options) declaration.serverName })

            let mutable closed = 0

            return
                { registrations = registrations
                  close =
                    fun () ->
                        if Interlocked.Exchange(&closed, 1) = 0 then
                            mounted.dispose () }
        }

    let mount limits clock store (options: McpMountOptions) : Task<Result<MountedTools, string>> =
        task {
            let mutable client: McpClient option = None

            try
                let connected =
                    match options.transport with
                    | McpMountTransport.Stdio(maximum, command, arguments) ->
                        McpStdioTransport.stdioTransport maximum command arguments
                        |> McpJsonRpcClient.connect options.callTimeout
                    | McpMountTransport.Http(maximum, url) -> McpHttpClient.connectHttp options.callTimeout maximum url

                client <- Some connected
                let! mounted = mountClient limits clock store options connected
                return Ok mounted
            with failure ->
                client
                |> Option.iter (fun value ->
                    try
                        value.dispose ()
                    with _ ->
                        ())

                return Error failure.Message
        }
