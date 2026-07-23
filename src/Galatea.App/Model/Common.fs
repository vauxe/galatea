namespace Galatea.App

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module ModelCommon =

    // Redirects are DISABLED: a provider POST never legitimately redirects, and following a 3xx would forward the request
    // body + custom auth headers (e.g. a ChatGPT subscription's account id) to the redirect target — so a 3xx surfaces as
    // a failed call instead. (.NET already strips Authorization cross-origin, so a followed redirect could only ever fail.)
    // AutomaticDecompression is on so the client sends `Accept-Encoding` and transparently inflates responses, like a
    // normal HTTP client (a request with no Accept-Encoding is a minor fingerprint oddity).
    let http =
        new HttpClient(
            new SocketsHttpHandler(
                PooledConnectionLifetime = TimeSpan.FromMinutes 2.0,
                ConnectTimeout = TimeSpan.FromSeconds 10.0,
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = Net.DecompressionMethods.All
            ),
            Timeout = Threading.Timeout.InfiniteTimeSpan
        )

    let wireId (ToolCallId(SemanticSeq sequence, index)) = sprintf "call_%d_%d" sequence index

    let tryProp (el: JsonElement) (name: string) : JsonElement option =
        if el.ValueKind <> JsonValueKind.Object then
            None
        else
            match el.TryGetProperty name with
            | true, v -> Some v
            | _ -> None

    let strProp (el: JsonElement) (name: string) (dflt: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
        | _ -> dflt

    let intProp (el: JsonElement) (name: string) : int =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Number ->
            match v.TryGetInt32() with
            | true, n -> n
            | _ ->
                match v.TryGetInt64() with
                | true, m -> int (min m (int64 Int32.MaxValue))
                | _ -> 0
        | _ -> 0

    // Usage is optional accounting metadata. A malformed count makes the observation unavailable; it must not turn an
    // otherwise valid provider response into a semantic failure.
    let tryTokenProp (el: JsonElement) (name: string) : int64 option =
        match tryProp el name with
        | None -> None
        | Some value when value.ValueKind = JsonValueKind.Null -> None
        | Some value when value.ValueKind = JsonValueKind.Number ->
            match value.TryGetInt64() with
            | true, count when count >= 0L -> Some count
            | _ -> None
        | Some _ -> None

    let optionalTokenProp (el: JsonElement) (name: string) : int64 option =
        match tryProp el name with
        | None -> Some 0L
        | Some value when value.ValueKind = JsonValueKind.Null -> Some 0L
        | Some _ -> tryTokenProp el name

    let arrProp (el: JsonElement) (name: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq
        | _ -> []

    let formatUsage (usage: ModelUsage) : string =
        sprintf
            "in=%d out=%d%s%s"
            usage.totalInputTokens
            usage.outputTokens
            (if usage.cacheReadTokens > 0L then
                 sprintf " cache_read=%d" usage.cacheReadTokens
             else
                 "")
            (if usage.cacheWriteTokens > 0L then
                 sprintf " cache_write=%d" usage.cacheWriteTokens
             else
                 "")

    let private objectJson kind (json: string) : obj =
        match MachineJson.parseObject kind json with
        | Ok root -> box root
        | Error reason -> invalidArg kind reason

    let private repairPairs (recent: Message list) : Message list =
        let allParts = recent |> List.collect (fun t -> t.content)

        let callIds =
            allParts
            |> List.choose (function
                | MessagePart.ToolCall call ->
                    let (ToolArgs args) = call.args
                    objectJson "tool arguments" args |> ignore
                    Some call.id
                | _ -> None)
            |> Set.ofList

        let resultIds =
            allParts
            |> List.choose (function
                | MessagePart.ToolResult(c, _) -> Some c
                | _ -> None)
            |> Set.ofList

        if callIds <> resultIds then
            invalidOp "the assembled view split a tool call from its outcome"

        recent

    let imageMarker (b: BlobRef) =
        sprintf "[image %s %s %d]" b.hash b.mediaType b.byteLength

    let private imageBytes (blobs: BlobStore) (b: BlobRef) =
        task {
            match! blobs.get b with
            | Some bytes -> return bytes
            | None -> return raise (InvalidOperationException "image blob is missing")
        }

    // A reference is an exact-recall promise, not decorative text. Verify every frame blob before provider IO so a
    // missing or corrupt handle pauses the model step instead of disclosing a frame that claims unreachable content.
    let validateFrameBlobs (blobs: BlobStore) (frame: ModelFrame) =
        let content =
            Assemble.systemParts frame
            @ (frame.recent
               |> List.collect (fun message ->
                   message.content
                   |> List.collect (function
                       | MessagePart.Content part -> [ part ]
                       | MessagePart.ToolResult(_, outcome) -> ToolOutcome.project outcome
                       | MessagePart.ToolCall _ -> [])))

        let references =
            content
            |> List.choose (function
                | Image blob -> Some blob
                | Referenced reference -> Some reference.blob
                | Text _ -> None)
            |> Set.ofList

        task {
            for reference in references do
                match! blobs.get reference with
                | Some _ -> ()
                | None -> return raise (InvalidOperationException "frame references a missing or invalid blob")
        }

    // Wire-only attribution: provider dialects have no sender-name channel, so the accepted principal is prefixed
    // into the first text part the model sees. Semantic history holds the unprefixed content; the "who: " text
    // exists only on the wire, so the model can quote words that no semantic event contains. This preserves I4's
    // attribution requirement at the representation boundary without rewriting accepted content.
    let private prefixSenders (recent: Message list) : Message list =
        recent
        |> List.map (fun t ->
            match t.role with
            | User(Principal who) when who <> "" ->
                match t.content with
                | MessagePart.Content(Text first) :: rest ->
                    { t with
                        content = MessagePart.Content(Text(who + ": " + first)) :: rest }
                | content ->
                    { t with
                        content = MessagePart.Content(Text(who + ": ")) :: content }
            | _ -> t)

    let private representEmpty (message: Message) : Message =
        if List.isEmpty message.content then
            let text =
                match message.role with
                | User _ -> "(empty input)"
                | Agent -> "(empty reply)"
                | Tool -> "(empty result)"

            { message with
                content = [ MessagePart.Content(Text text) ] }
        else
            message

    let prepare (recent: Message list) : Message list =
        recent |> repairPairs |> List.map representEmpty |> prefixSenders

    let nativeText (x: string) : obj = box {| ``type`` = "text"; text = x |}

    let nativeInputText (x: string) : obj =
        box {| ``type`` = "input_text"; text = x |}

    let openAiImg (blobs: BlobStore) (b: BlobRef) : Task<obj> =
        task {
            let! bytes = imageBytes blobs b

            return
                box
                    {| ``type`` = "image_url"
                       image_url = {| url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |} |}
        }

    let anthropicImg (blobs: BlobStore) (b: BlobRef) : Task<obj> =
        task {
            let! bytes = imageBytes blobs b

            return
                box
                    {| ``type`` = "image"
                       source =
                        {| ``type`` = "base64"
                           media_type = b.mediaType
                           data = Convert.ToBase64String bytes |} |}
        }

    let responsesImg (blobs: BlobStore) (b: BlobRef) : Task<obj> =
        task {
            let! bytes = imageBytes blobs b

            return
                box
                    {| ``type`` = "input_image"
                       image_url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |}
        }

    let partContent (textPart: string -> obj) (img: BlobRef -> Task<obj>) (part: ContentPart) : Task<obj[]> =
        task {
            match part with
            | Text x -> return [| textPart x |]
            | Referenced reference -> return [| textPart (ContentRef.render reference) |]
            | Image im ->
                let! native = img im
                return [| textPart (imageMarker im); native |]
        }

    let contentOf (parts: MessagePart list) =
        parts
        |> List.choose (function
            | MessagePart.Content part -> Some part
            | _ -> None)

    let textOf (parts: MessagePart list) =
        parts
        |> List.choose (function
            | MessagePart.Content(Text text) -> Some text
            | MessagePart.Content(Referenced reference) -> Some(ContentRef.render reference)
            | MessagePart.Content(Image image) -> Some(imageMarker image)
            | _ -> None)
        |> String.concat ""

    let callsOf (parts: MessagePart list) =
        parts
        |> List.choose (function
            | MessagePart.ToolCall call ->
                let (ToolName name) = call.contract.name
                let (ToolArgs args) = call.args
                Some(call.id, name, args)
            | _ -> None)

    let resultsOf (parts: MessagePart list) =
        parts
        |> List.choose (function
            | MessagePart.ToolResult(id, outcome) -> Some(id, outcome)
            | _ -> None)

    let argsObj (a: string) : obj = objectJson "tool arguments" a

    let private anyObj =
        box
            {| ``type`` = "object"
               additionalProperties = true |}

    let schemaObj (s: ToolDefinition) : obj =
        match s.schema with
        | Some j -> objectJson "tool schema" j
        | None -> anyObj

    // Raised after a 401 and any request-scoped credential recovery. Recovery may prepare a later Runtime-owned
    // attempt, but this request is never redispatched here.
    exception ProviderUnauthorized of string

    type UnauthorizedAction =
        | RecordRejection
        | RecoverRejection

    // Authorization and its 401 marker belong to the same HTTP request. Keeping them together prevents a concurrent
    // credential rotation from marking a different request's bearer as rejected. A transport that already spent its
    // one recovery may still record a replacement bearer rejected by the retry without refreshing twice.
    type RequestAuthorization =
        { headers: (string * string) list
          onUnauthorized: (UnauthorizedAction -> Task<RequestAuthorization option>) option }

    type RequestAuthorizer = Threading.CancellationToken -> Task<RequestAuthorization>

    let zstdCompress (s: string) : byte[] =
        use c = new ZstdSharp.Compressor 3
        // Wrap returns a Span into a pooled buffer; ToArray copies it out before the Compressor is disposed.
        (c.Wrap(ReadOnlySpan<byte>(Utf8.encode s))).ToArray()

    let private sendOnce
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (ct: Threading.CancellationToken)
        : Task<HttpResponseMessage> =
        // ChatGPT's Codex endpoint uses zstd request encoding. Encoding failure is a request-preparation failure; silently
        // choosing a different wire would make the dispatched request differ from the selected provider contract.
        let compressed = if compress then Some(zstdCompress body) else None

        let content: HttpContent =
            match compressed with
            | Some bytes ->
                let c = new ByteArrayContent(bytes)
                c.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                c.Headers.ContentEncoding.Add "zstd"
                c
            | None ->
                let c = new ByteArrayContent(Utf8.encode body)
                c.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
                c

        task {
            try
                use req = new HttpRequestMessage(HttpMethod.Post, url)

                req.Content <- content

                // Resolve mutable credential authority at the last application-controlled boundary before external IO.
                // Body compression and request-content construction deliberately happen before this thunk is evaluated.
                let! authorization = authorize ct

                for k, v in authorization.headers do
                    if
                        String.IsNullOrWhiteSpace k
                        || v |> Seq.exists (fun c -> c < '\u0020' || c > '\u007e')
                        || not (req.Headers.TryAddWithoutValidation(k, v))
                    then
                        invalidOp (sprintf "provider authorization produced an invalid HTTP header '%s'" k)

                let! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)

                if resp.IsSuccessStatusCode then
                    return resp
                else
                    use failedResponse = resp
                    let code = int failedResponse.StatusCode

                    // Status is sufficient to reject this request's credential. Body decoding is bounded diagnostic IO
                    // and may itself fail, so it must not decide whether a genuine 401 is remembered.
                    if code = 401 then
                        match authorization.onUnauthorized with
                        | Some recover ->
                            let! _ = recover RecoverRejection
                            ()
                        | None -> ()

                    let! details = HttpBody.readUtf8 maxResponseBytes failedResponse.Content ct

                    let message =
                        if Format.scalarCount details > 300 then
                            Format.prefixScalars 300 details
                        else
                            details

                    if code = 401 then
                        return raise (ProviderUnauthorized(sprintf "provider HTTP 401: %s" message))
                    else
                        return failwithf "provider HTTP %d: %s" code message
            with
            | :? HttpRequestException as error -> return failwithf "provider unavailable: %s" error.Message
            | :? TaskCanceledException when ct.IsCancellationRequested -> return raise (OperationCanceledException ct)
            | :? TaskCanceledException as error -> return failwithf "provider unavailable: %s" error.Message
        }

    let readSseWithHeaders
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (onHeaders: Net.Http.Headers.HttpResponseHeaders -> unit)
        (onData: string -> bool)
        (ct: Threading.CancellationToken)
        : Task<unit> =
        task {
            use! resp =
                sendOnce
                    maxResponseBytes
                    url
                    (fun token ->
                        task {
                            let! authorization = authorize token

                            return
                                { authorization with
                                    headers = ("Accept", "text/event-stream") :: authorization.headers }
                        })
                    body
                    compress
                    ct

            onHeaders resp.Headers
            do! HttpBody.readSse maxResponseBytes resp.Content onData ct
        }

    let readSse
        (maxResponseBytes: int)
        (url: string)
        (authorize: RequestAuthorizer)
        (body: string)
        (compress: bool)
        (onData: string -> bool)
        (ct: Threading.CancellationToken)
        : Task<unit> =
        readSseWithHeaders maxResponseBytes url authorize body compress ignore onData ct

    let renderSystem (frame: ModelFrame) : string =
        let parts = Assemble.systemParts frame

        if
            parts
            |> List.exists (function
                | Image _ -> true
                | Text _
                | Referenced _ -> false)
        then
            invalidOp "this provider cannot represent an image in its text-only system field"

        Format.partsText parts

    let cacheKeyOf (s: string) =
        System.Security.Cryptography.SHA256.HashData(Utf8.encode s)
        |> Array.map (fun b -> b.ToString "x2")
        |> String.concat ""
        |> fun h -> h.Substring(0, 32)

    // A NON-SECRET fingerprint of the credential (baseUrl + key) behind a model call. SHA256 (cacheKeyOf) never exposes
    // the key, so this is safe to store in the ledger. Folded into the reasoning binding below.
    let credFingerprint (baseUrl: string) (key: string) : string = cacheKeyOf (baseUrl + "\n" + key)

    let modelBinding (dialect: string) (model: string) (baseUrl: string) (key: string) : ModelBinding =
        { identity = ModelIdentity model
          provider = dialect
          endpoint = baseUrl.TrimEnd '/'
          credentialPrincipal = credFingerprint baseUrl key
          authorityRevision = AuthorityRevision "unbound" }
