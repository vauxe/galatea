namespace Galatea.App

open System
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Galatea.Core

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
                AutomaticDecompression = System.Net.DecompressionMethods.All
            ),
            Timeout = TimeSpan.FromSeconds 30.0
        )

    let wireId (ToolCallId(s, k)) = sprintf "call_%d_%d" s k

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
                (match v.TryGetInt64() with
                 | true, m -> int (min m (int64 Int32.MaxValue))
                 | _ -> 0)
        | _ -> 0

    let arrProp (el: JsonElement) (name: string) =
        match tryProp el name with
        | Some v when v.ValueKind = JsonValueKind.Array -> v.EnumerateArray() |> List.ofSeq
        | _ -> []

    let private sameClass (a: Role) (b: Role) =
        match a, b with
        | User _, User _ -> true
        | Agent, Agent -> true
        | Tool, Tool -> true
        | _ -> false

    let private mergeAdjacentMessages (recent: Message list) : Message list =
        ([], recent)
        ||> List.fold (fun acc t ->
            match acc with
            | prev :: rest when sameClass prev.role t.role ->
                { prev with
                    content = prev.content @ t.content
                    reasoning =
                        (match prev.reasoning with
                         | Some _ as r -> r
                         | None -> t.reasoning) }
                :: rest
            | _ -> t :: acc)
        |> List.rev

    let private repairPairs (recent: Message list) : Message list =
        let allParts = recent |> List.collect (fun t -> t.content)

        let callIds =
            allParts
            |> List.choose (function
                | ToolCall(c, _, _) -> Some c
                | _ -> None)
            |> Set.ofList

        let resultIds =
            allParts
            |> List.choose (function
                | ToolResult(c, _, _) -> Some c
                | _ -> None)
            |> Set.ofList

        recent
        |> List.collect (fun t ->
            match t.role with
            | Agent ->
                if List.isEmpty t.content then
                    []
                else
                    let synth =
                        t.content
                        |> List.choose (function
                            | ToolCall(c, tr, _) when not (Set.contains c resultIds) ->
                                Some
                                    { role = Tool
                                      content =
                                        [ ToolResult(
                                              c,
                                              tr,
                                              Refused "no result — the tool call's result is outside the current view"
                                          ) ]
                                      reasoning = None }
                            | _ -> None)

                    t :: synth
            | Tool ->
                let paired =
                    t.content
                    |> List.filter (function
                        | ToolResult(c, _, _) -> Set.contains c callIds
                        | _ -> true)

                if List.isEmpty paired then
                    []
                else
                    [ { t with content = paired } ]
            | User _ -> [ t ])

    let imageMarker (b: BlobRef) =
        sprintf "[image %s %s]" b.hash b.mediaType

    let private prefixSenders (recent: Message list) : Message list =
        recent
        |> List.map (fun t ->
            match t.role with
            | User(Sender who) when who <> "" ->
                match t.content with
                | Text first :: rest ->
                    { t with
                        content = Text(who + ": " + first) :: rest }
                | content ->
                    { t with
                        content = Text(who + ": ") :: content }
            | _ -> t)

    let private ensureNonEmpty (recent: Message list) : Message list =
        match recent with
        | [] ->
            [ { role = User(Sender "")
                content = [ Text "(continuing)" ]
                reasoning = None } ]
        | _ -> recent

    let prepare (recent: Message list) : Message list =
        recent
        |> repairPairs
        |> ensureNonEmpty
        |> prefixSenders
        |> mergeAdjacentMessages

    let nativeText (x: string) : obj = box {| ``type`` = "text"; text = x |}

    let nativeInputText (x: string) : obj =
        box {| ``type`` = "input_text"; text = x |}

    let imageUnavailable: obj = nativeText "[image unavailable]"

    let openAiImg (blobs: BlobStore) (b: BlobRef) : Task<obj> =
        task {
            match! blobs.get b.hash with
            | Some bytes ->
                return
                    box
                        {| ``type`` = "image_url"
                           image_url =
                            {| url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |} |}
            | None -> return imageUnavailable
        }

    let anthropicImg (blobs: BlobStore) (b: BlobRef) : Task<obj> =
        task {
            match! blobs.get b.hash with
            | Some bytes ->
                return
                    box
                        {| ``type`` = "image"
                           source =
                            {| ``type`` = "base64"
                               media_type = b.mediaType
                               data = Convert.ToBase64String bytes |} |}
            | None -> return imageUnavailable
        }

    let responsesImg (blobs: BlobStore) (b: BlobRef) : Task<obj> =
        task {
            match! blobs.get b.hash with
            | Some bytes ->
                return
                    box
                        {| ``type`` = "input_image"
                           image_url = sprintf "data:%s;base64,%s" b.mediaType (Convert.ToBase64String bytes) |}
            | None -> return nativeInputText "[image unavailable]"
        }

    let partContent (textPart: string -> obj) (img: BlobRef -> Task<obj>) (part: Part) : Task<obj[]> =
        task {
            match part with
            | Text x -> return [| textPart x |]
            | Image im ->
                let! native = img im
                return [| textPart (imageMarker im); native |]
            | _ -> return [||]
        }

    let textOf (parts: Part list) =
        parts
        |> List.choose (function
            | Text t -> Some t
            | _ -> None)
        |> String.concat ""

    let callsOf (parts: Part list) =
        parts
        |> List.choose (function
            | ToolCall(id, ToolName t, Args a) -> Some(id, t, a)
            | _ -> None)

    let resultsOf (parts: Part list) =
        parts
        |> List.choose (function
            | ToolResult(id, ToolName t, o) -> Some(id, t, o)
            | _ -> None)

    let outcomeWireText (o: ToolOutcome) : string =
        match o with
        | Refused why -> "refused — " + why
        | Returned ps ->
            ps
            |> List.map (function
                | Text t -> t
                | Image b -> imageMarker b
                | b -> Format.partsText [ b ])
            |> String.concat ""

    let argsObj (a: string) : obj =
        try
            use d = JsonDocument.Parse(if String.IsNullOrWhiteSpace a then "{}" else a)
            box (d.RootElement.Clone())
        with _ ->
            box {| |}

    let private anyObj =
        box
            {| ``type`` = "object"
               additionalProperties = true |}

    let schemaObj (s: ToolDefinition) : obj =
        match s.schema with
        | Some j ->
            (try
                (use d = JsonDocument.Parse j in box (d.RootElement.Clone()))
             with _ ->
                 anyObj)
        | None -> anyObj

    let private retryBudget = TimeSpan.FromSeconds 20.0
    let private baseDelayMs = 500.0
    let private maxDelayMs = 8000.0
    let private streamIdle = TimeSpan.FromSeconds 120.0

    let private isContextOverflow (code: int) (body: string) : bool =
        (code = 400 || code = 413)
        && (let b = body.ToLowerInvariant() in

            [ "context_length_exceeded"
              "maximum context length"
              "context window"
              "prompt is too long"
              "input is too long"
              "reduce the length"
              "request_too_large" ]
            |> List.exists b.Contains)

    let private nextDelayMs (n: int) (after: TimeSpan option) : float =
        match after with
        | Some d when d > TimeSpan.Zero -> d.TotalMilliseconds
        | _ ->
            let exp = min (baseDelayMs * (2.0 ** float (n - 1))) maxDelayMs
            exp * (0.75 + 0.5 * Random.Shared.NextDouble())

    // Raised on a 401 so a caller holding a refreshable credential (the openai-chatgpt path) can refresh + retry once.
    // Uncaught elsewhere it propagates as a normal model error, exactly as a provider HTTP failure did before.
    exception ProviderUnauthorized of string

    // A 429 that is a HARD usage/quota limit (not a transient rate spike) — retrying is pointless, so don't. Keyed on the
    // specific hard-limit signals only; deliberately NOT on generic words like "billing"/"plan_type" that a transient
    // rate-limit body can also carry (which would wrongly suppress a legitimate retry).
    let private isTerminalRateLimit (body: string) : bool =
        let b = body.ToLowerInvariant()

        [ "usage_limit_reached"
          "usage_not_included"
          "usage limit reached"
          "insufficient_quota"
          "quota_exceeded"
          "quota exceeded"
          "out of budget"
          "available balance" ]
        |> List.exists b.Contains

    // A clearer message for a usage-limit 429: the backend's error.message + plan + a "resets in ~N min" hint when present.
    let private usageLimitMessage (body: string) : string =
        let short () =
            if body.Length > 300 then body.Substring(0, 300) else body

        try
            use d = JsonDocument.Parse body

            match tryProp d.RootElement "error" with
            | Some e ->
                let m = strProp e "message" ""
                let plan = strProp e "plan_type" ""

                let resets =
                    match tryProp e "resets_at" with
                    | Some v when v.ValueKind = JsonValueKind.Number ->
                        match v.TryGetInt64() with
                        | true, s ->
                            let mins =
                                (DateTimeOffset.FromUnixTimeSeconds s - DateTimeOffset.UtcNow).TotalMinutes in

                            (if mins > 0.0 then
                                 sprintf " (resets in ~%.0f min)" mins
                             else
                                 "")
                        | _ -> ""
                    | _ -> ""

                (if m <> "" then m else "usage limit reached")
                + (if plan <> "" then sprintf " [%s plan]" plan else "")
                + resets
            | None -> short ()
        with _ ->
            short ()

    // zstd-compress a UTF-8 string; None if compression fails, so the caller falls back to sending it uncompressed.
    let zstdCompress (s: string) : byte[] option =
        try
            use c = new ZstdSharp.Compressor(3)
            // Wrap returns a Span into a pooled buffer; ToArray copies it out before the Compressor is disposed.
            Some((c.Wrap(System.ReadOnlySpan<byte>(Encoding.UTF8.GetBytes s))).ToArray())
        with _ ->
            None

    let sendWithRetry
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (compress: bool)
        (ct: System.Threading.CancellationToken)
        : Task<HttpResponseMessage> =
        // Optionally zstd-compress the request body (Content-Encoding: zstd) — a backend that accepts it (the ChatGPT Codex
        // endpoint) then decompresses; fall back to plain JSON if compression is unavailable, so it never blocks the call.
        let compressed = if compress then zstdCompress body else None

        let makeContent () : HttpContent =
            match compressed with
            | Some bytes ->
                let c = new ByteArrayContent(bytes)
                c.Headers.ContentType <- System.Net.Http.Headers.MediaTypeHeaderValue("application/json", "utf-8")
                c.Headers.ContentEncoding.Add "zstd"
                c
            | None -> new StringContent(body, Encoding.UTF8, "application/json")

        let elapsed = System.Diagnostics.Stopwatch.StartNew()

        let rec attempt (n: int) : Task<HttpResponseMessage> =
            task {
                let! outcome =
                    task {
                        try
                            let req = new HttpRequestMessage(HttpMethod.Post, url)

                            for (k, v) in headers do
                                req.Headers.TryAddWithoutValidation(k, v) |> ignore

                            req.Content <- makeContent ()
                            let! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)

                            if resp.IsSuccessStatusCode then
                                return Ok resp
                            else
                                let! txt = resp.Content.ReadAsStringAsync()
                                let code = int resp.StatusCode

                                let after =
                                    match resp.Headers.RetryAfter with
                                    | null -> None
                                    | ra when ra.Delta.HasValue -> Some ra.Delta.Value
                                    | ra when ra.Date.HasValue -> Some(ra.Date.Value - DateTimeOffset.UtcNow)
                                    | _ -> None

                                resp.Dispose()
                                // A hard usage/plan-limit 429 is NOT retried (retrying a hard limit is pointless); a
                                // transient 429 still is, within the budget. Terminal 429s get a clearer surfaced message.
                                let terminal429 = code = 429 && isTerminalRateLimit txt
                                let retryable = code = 408 || code >= 500 || (code = 429 && not terminal429)

                                let msg =
                                    if terminal429 then
                                        usageLimitMessage txt
                                    else
                                        (if txt.Length > 300 then txt.Substring(0, 300) else txt)

                                return Error(code, retryable, after, msg)
                        with
                        | :? HttpRequestException as ex -> return Error(0, true, None, ex.Message)
                        | :? TaskCanceledException as ex -> return Error(0, true, None, ex.Message)
                    }

                match outcome with
                | Ok resp -> return resp
                | _ when ct.IsCancellationRequested -> return raise (OperationCanceledException ct)
                | Error(code, retryable, after, msg) ->
                    let delay = nextDelayMs n after

                    if
                        retryable
                        && elapsed.Elapsed.TotalMilliseconds + delay <= retryBudget.TotalMilliseconds
                    then
                        do! Task.Delay(int delay, ct)
                        return! attempt (n + 1)
                    elif retryable then
                        return
                            failwithf
                                "provider unavailable (no success within %.0fs): %s"
                                elapsed.Elapsed.TotalSeconds
                                msg
                    elif isContextOverflow code msg then
                        return raise (ContextWindowExceeded msg)
                    elif code = 401 then
                        return raise (ProviderUnauthorized(sprintf "provider HTTP 401: %s" msg))
                    else
                        return failwithf "provider HTTP %d: %s" code msg
            }

        attempt 1

    let readSse
        (url: string)
        (headers: (string * string) list)
        (body: string)
        (compress: bool)
        (onData: string -> unit)
        (ct: System.Threading.CancellationToken)
        : Task<unit> =
        task {
            use! resp = sendWithRetry url (("Accept", "text/event-stream") :: headers) body compress ct
            use! stream = resp.Content.ReadAsStreamAsync ct
            use reader = new System.IO.StreamReader(stream)
            use idle = System.Threading.CancellationTokenSource.CreateLinkedTokenSource ct
            let mutable go = true

            while go do
                idle.CancelAfter streamIdle
                let! line = reader.ReadLineAsync idle.Token

                match line with
                | null -> go <- false
                | l when l.StartsWith("data:", StringComparison.Ordinal) ->
                    let payload = l.Substring(5).Trim()

                    if payload <> "" then
                        onData payload
                | _ -> ()
        }

    let renderSystem (p: Prompt) : string = Format.partsText p.system

    let cacheKeyOf (s: string) =
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes s)
        |> Array.map (fun b -> b.ToString("x2"))
        |> String.concat ""
        |> fun h -> h.Substring(0, 32)

    // A NON-SECRET fingerprint of the credential (baseUrl + key) behind a model call. SHA256 (cacheKeyOf) never exposes
    // the key, so this is safe to store in the ledger. Folded into the reasoning binding below.
    let credFingerprint (baseUrl: string) (key: string) : string = cacheKeyOf (baseUrl + "\n" + key)

    // The identity opaque reasoning is bound to: the provider WIRE DIALECT + model + the credential fingerprint. Reasoning
    // is replayed only where this matches exactly, so it is dropped on a dialect, model, OR credential change (ARCHITECTURE
    // § Provider dialects: replay only under the same provider/model/key). A key rotation or endpoint change (e.g. official
    // Anthropic -> a Bearer-auth proxy) changes the fingerprint; switching kind on a shared gateway (same baseUrl+key+model
    // serving both the Anthropic and OpenAI Responses wires) changes the dialect — either way the stored reasoning no longer
    // matches, so a thinking block is never replayed into a request of the wrong dialect (which the provider would reject).
    let reasoningBinding (dialect: string) (model: string) (baseUrl: string) (key: string) : string =
        dialect + "\n" + model + "\n" + credFingerprint baseUrl key

    let replayReasoning (binding: string) (t: Message) : obj[] =
        let hasTools =
            t.content
            |> List.exists (function
                | ToolCall _ -> true
                | _ -> false)

        if not hasTools then
            [||]
        else
            match t.reasoning with
            | Some env ->
                try
                    use doc = JsonDocument.Parse env
                    let root = doc.RootElement

                    if strProp root "id" "" = binding then
                        match root.TryGetProperty "entries" with
                        | true, b when b.ValueKind = JsonValueKind.Array ->
                            [| for e in b.EnumerateArray() -> box (e.Clone()) |]
                        | _ -> [||]
                    else
                        [||]
                with _ ->
                    [||]
            | None -> [||]

    let envelopeReasoning (binding: string) (reply: ModelResponse) : ModelResponse =
        { reply with
            reasoning =
                reply.reasoning
                |> Option.map (fun entries ->
                    sprintf "{\"id\":%s,\"entries\":%s}" (JsonSerializer.Serialize binding) entries) }
