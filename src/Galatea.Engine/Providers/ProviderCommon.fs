module internal Galatea.Engine.ProviderCommon

open System
open System.Buffers
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives

type ResolvedModel =
    {
        config: ModelConfig
        kind: ProviderKind
        baseUrl: string
        key: string option
        scope: ReplayScope
    }

[<NoEquality; NoComparison>]
type ProviderRequest =
    {
        model: ResolvedModel
        context: Context
        tools: ToolSpec list
        toolChoiceNone: bool
        promptCacheKey: string option
        disableCache: bool
        continuationToken: string option
        webSearch: bool
        jsonSchema: string option
        image: MediaRef -> string
        emitDelta: string -> unit
        markStarted: unit -> unit
    }

[<NoEquality; NoComparison>]
type ProviderRuntime =
    {
        http: HttpClient
        gate: SemaphoreSlim
    }

[<Struct>]
type SseEvent = { event: string; data: string }

[<NoEquality; NoComparison>]
type Decoded =
    | Finished of TurnContent
    | Continue of parts: TurnBlock list * resume: (ProviderRequest -> ProviderRequest)
    | Failed of string
    | ContextLimit of string

type ContextMeasure =
    | CurrentWindow of int64 option
    | GeminiInput of initialInput: int64 option * hostedToolUse: bool

let measured step usage =
    step, usage, CurrentWindow(usage |> Option.map (fun u -> u.input + u.output))

[<NoEquality; NoComparison>]
type Decoder =
    {
        receive: string -> JsonElement -> bool
        finish: unit -> Decoded * Usage option * ContextMeasure
    }

[<NoEquality; NoComparison>]
type private Attempt =
    | Complete of Result<Decoded * Usage option * ContextMeasure, InferError>
    | Transient of TimeSpan * InferError

let headersTimeout = TimeSpan.FromSeconds 120.
let streamIdleTimeout = TimeSpan.FromSeconds 180.
let totalTimeout = TimeSpan.FromMinutes 15.

let createClient (custom: HttpMessageHandler option) =
    let rec configure (handler: HttpMessageHandler) =
        match handler with
        | :? SocketsHttpHandler as h ->
            if h.AllowAutoRedirect then
                h.AllowAutoRedirect <- false

            if h.UseCookies then
                h.UseCookies <- false
        | :? HttpClientHandler as h ->
            if h.AllowAutoRedirect then
                h.AllowAutoRedirect <- false

            if h.UseCookies then
                h.UseCookies <- false
        | :? DelegatingHandler as h when not (isNull h.InnerHandler) -> configure (nonNull h.InnerHandler)
        | _ -> ()

    let client =
        match custom with
        | Some handler ->
            configure handler
            new HttpClient(handler, false)
        | None ->
            new HttpClient(
                new SocketsHttpHandler(
                    AllowAutoRedirect = false,
                    UseCookies = false,
                    EnableMultipleHttp2Connections = true,
                    ConnectTimeout = TimeSpan.FromSeconds 10.
                )
            )

    client.Timeout <- Timeout.InfiniteTimeSpan
    client

let digest (value: string) =
    Encoding.UTF8.GetBytes value |> SHA256.HashData |> Convert.ToHexStringLower

let checkPrivate handle =
    if not (UnixFileStatus.isOwnedFile true handle) then
        raise (IOException "Expected an owner-only regular file (0600).")

let readCredential home source =
    match source with
    | CredentialSource.KeyFile file ->
        let root, name =
            if Path.IsPathRooted file then
                let dir =
                    HostPaths.resolveRealPath (Path.GetDirectoryName file |> Option.ofObj |> Option.defaultValue "/")
                    |> Result.defaultWith (IOException >> raise)

                dir, Path.GetFileName file
            elif file.Contains '/' then
                home, file
            else
                Path.Combine(home, "keys"), file

        use handle =
            Workspace.openNoFollowUnderRoot root name
            |> Result.defaultWith (IOException >> raise)

        checkPrivate handle

        use stream = new FileStream(handle, FileAccess.Read)
        UTF8Encoding(false, true).GetString(UnixFileStatus.readBounded stream 16384)
    | CredentialSource.Environment name ->
        if Config.filterLaunchEnv (Map.ofList [ name, "" ]) |> Map.containsKey name then
            raise (InvalidDataException "Use a dedicated API key variable outside the child environment allowlist.")

        Environment.GetEnvironmentVariable name
        |> Option.ofObj
        |> Option.defaultValue ""

let resolveApiKey home (p: ProviderConfig) =
    Storage.protect (fun () ->
        let key =
            match p.keyFile, p.apiKeyEnv, p.apiKey with
            | Some file, _, _ -> Some(readCredential home (CredentialSource.KeyFile file))
            | None, Some name, _ -> Some(readCredential home (CredentialSource.Environment name))
            | None, None, value -> value

        match key |> Option.map _.Trim() with
        | None when p.kind = ProviderKind.OpenAICompat -> None
        | Some k when
            k.Length > 0
            && k.Length <= 16384
            && String.forall (fun c -> c >= '!' && c <= '~') k
            ->
            Some k
        | _ ->
            raise (
                InvalidDataException $"Missing or invalid API key for '{p.name}'. Set key_file, apiKeyEnv or apiKey."
            ))

type private ImageWindowExceeded() =
    inherit IOException("Conversation images exceed 16 MiB.")

let loadImages filesDir =
    let limit = MediaRef.maxWindowBytes
    let mutable remaining = limit

    fun (media: MediaRef) ->
        let name = Storage.safeName media.fileId

        if not (MediaRef.supportedMime media.mimeType) then
            raise (InvalidDataException "Unsupported image type.")

        use handle =
            Workspace.openNoFollowUnderRoot filesDir name
            |> Result.defaultWith (IOException >> raise)

        if UnixFileStatus.handleType handle <> 0x8000 then
            raise (IOException "Expected a regular image file.")

        use file = new FileStream(handle, FileAccess.Read)

        if file.Length <> media.bytes || media.bytes <= 0L then
            raise (IOException "Image length mismatch.")

        if media.bytes > int64 remaining && media.bytes <= int64 limit then
            raise (ImageWindowExceeded())

        let data = UnixFileStatus.readBounded file remaining
        remaining <- remaining - data.Length
        Convert.ToBase64String data

let matches req scope = req.model.scope = scope

let raw (w: Utf8JsonWriter) (name: string) (value: string) =
    w.WritePropertyName name
    w.WriteRawValue value

let schema w name (tool: ToolSpec) =
    let mutable reader = Utf8JsonReader(Encoding.UTF8.GetBytes(tool.schema).AsSpan())

    if not (reader.Read()) || reader.TokenType <> JsonTokenType.StartObject then
        invalid "Expected a tool schema object."

    while reader.Read() do
        if reader.TokenType = JsonTokenType.PropertyName && reader.ValueTextEquals "$ref" then
            invalid "Tool schemas must be $ref-free."

    str w "name" tool.name

    if not (String.IsNullOrWhiteSpace tool.description) then
        str w "description" tool.description

    w.WritePropertyName(name: string)
    w.WriteRawValue(tool.schema, skipInputValidation = true)

let item (w: Utf8JsonWriter) write =
    w.WriteStartObject()
    write w
    w.WriteEndObject()

let messages (ctx: Context) =
    match ctx.summary with
    | Some summary -> Message.Prompt(Notice, summary, []) :: ctx.messages
    | None -> ctx.messages

type private UserGroup =
    | NoUser
    | EmptyPrompt
    | WritingUser

// Anthropic Messages requires a single user turn after each model response.
let grouped (w: Utf8JsonWriter) field modelRole req writeModel writeResult writePrompt =
    let mutable group = NoUser

    let start role =
        w.WriteStartObject()
        str w "role" role
        w.WriteStartArray(field: string)

    let finish () =
        w.WriteEndArray()
        w.WriteEndObject()

    let user () =
        if group <> WritingUser then
            start "user"
            group <- WritingUser

    let finishUser () =
        match group with
        | NoUser -> ()
        | EmptyPrompt ->
            start "user"
            writePrompt " " []
            finish ()
        | WritingUser -> finish ()

        group <- NoUser

    let replayable =
        function
        | TurnBlock.Content(ContentBlock.Opaque(scope, _)) -> matches req scope
        | TurnBlock.Content(ContentBlock.Text s) -> s <> ""
        | TurnBlock.Call _ -> true

    for msg in messages req.context do
        match msg with
        | Message.Model blocks when not (List.exists replayable blocks) -> ()
        | Message.Model blocks ->
            finishUser ()
            start modelRole
            writeModel blocks
            finish ()
        | Message.ToolResults [] -> ()
        | Message.ToolResults results ->
            user ()
            List.iter writeResult results
        | Message.Prompt(_, "", []) ->
            if group = NoUser then
                group <- EmptyPrompt
        | Message.Prompt(_, text, images) ->
            user ()
            writePrompt text images

    finishUser ()

let count key element =
    tryGetInt64 key element |> Option.defaultValue 0L

let validate (turn, usage: Usage option) =
    match turn with
    | TurnContent.ToolCalls blocks ->
        let ids = HashSet<string>(StringComparer.Ordinal)

        let valid =
            function
            | TurnBlock.Content _ -> true
            | TurnBlock.Call c ->
                not (String.IsNullOrWhiteSpace c.id || String.IsNullOrWhiteSpace c.name)
                && ids.Add c.id
                && (parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes c.args)) ignore
                    |> Result.isOk)

        if List.forall valid blocks && ids.Count > 0 then
            Ok(turn, usage)
        else
            Error(InferError.Other "Invalid, duplicate or incomplete tool call.")
    | TurnContent.FinalText _
    | TurnContent.Truncated _
    | TurnContent.Refused _ -> Ok(turn, usage)

let content blocks =
    blocks
    |> List.choose (function
        | TurnBlock.Content c -> Some c
        | TurnBlock.Call _ -> None)

let completed blocks =
    if
        blocks
        |> List.exists (function
            | TurnBlock.Call _ -> true
            | TurnBlock.Content _ -> false)
    then
        TurnContent.ToolCalls blocks
    else
        TurnContent.FinalText(content blocks)

let private classify status (body: string) detail =
    let has (s: string) =
        body.Contains(s, StringComparison.OrdinalIgnoreCase)

    let outputLimit =
        List.exists has [ "max_output_tokens"; "max_completion_tokens"; "max_tokens" ]

    let oversized =
        List.exists
            has
            [
                "maximum context length"
                "exceeds the maximum"
                "context window"
                "context limit"
                "too many tokens"
                "input too long"
                "input is too long"
                "request too large"
            ]

    let explicit =
        List.exists
            has
            [
                "context_length_exceeded"
                "prompt is too long"
                "request_too_large"
                "exceed context limit"
                "exceeds context limit"
            ]

    if
        status = 413
        || ((status = 400 || status = 200) && (explicit || (oversized && not outputLimit)))
    then
        InferError.ContextLimit $"Provider context limit exceeded (HTTP {status}).{detail}"
    else
        InferError.Other $"Provider request failed (HTTP {status}).{detail}"

type SseSource =
    | ProviderStream
    | ServerStream of limit: int

let private strictUtf8 = UTF8Encoding(false, true)
let private eventField = "event"B
let private dataField = "data"B

// The rented buffer contains joined data fields followed by the unfinished line.
// Count wire bytes separately, including ignored fields, CRLF and the terminating blank line.
[<Sealed; NoEquality; NoComparison>]
type SseFramer(source: SseSource) =
    let limit, provider =
        match source with
        | ProviderStream -> 4 * 1024 * 1024, true
        | ServerStream limit -> limit, false

    let pool = ArrayPool<byte>.Shared
    let mutable buffer = pool.Rent 1024
    let mutable size = 0
    let mutable dataEnd = 0
    let mutable lineEnd = 0
    let mutable name = ""
    let mutable ready = false

    let endLine () =
        let raw = ReadOnlySpan(buffer, dataEnd, lineEnd - dataEnd)
        let line = raw.TrimEnd 13uy

        // Providers reject invalid UTF-8 even in comments or unknown fields.
        if provider then
            strictUtf8.GetCharCount raw |> ignore

        if line.IsEmpty && (provider || raw.Length <= 1) then
            ready <- true
        else
            let colon = line.IndexOf 58uy
            let field = if colon < 0 then line else line.Slice(0, colon)
            let mutable start = if colon < 0 then line.Length else colon + 1

            if start < line.Length && line[start] = 32uy then
                start <- start + 1

            if provider || colon >= 0 then
                if field.SequenceEqual eventField then
                    name <- Encoding.UTF8.GetString(line.Slice start)
                elif field.SequenceEqual dataField then
                    let value = if provider then line.Slice start else raw.Slice start
                    value.CopyTo(buffer.AsSpan dataEnd)
                    dataEnd <- dataEnd + value.Length
                    buffer[dataEnd] <- 10uy
                    dataEnd <- dataEnd + 1

        lineEnd <- dataEnd

    member _.Name = name
    member _.Ready = ready
    member _.HasPending = size > 0

    // Borrowed until Reset or Dispose. Providers strip the final separator before dispatch.
    member _.Data = ReadOnlyMemory(buffer, 0, dataEnd)

    member _.Reset() =
        size <- 0
        dataEnd <- 0
        lineEnd <- 0
        name <- ""
        ready <- false

    member _.FinishLine() =
        if lineEnd > dataEnd then
            endLine ()

    // Consume only through the first event, leaving subsequent frames with the caller.
    member _.Read(input: ReadOnlySpan<byte>) =
        let mutable offset = 0

        while not ready && offset < input.Length do
            let rest = input.Slice offset
            let lf = rest.IndexOf 10uy
            let count = if lf < 0 then rest.Length else lf
            let consumed = if lf < 0 then count else count + 1

            if consumed > limit - size then
                match source with
                | ProviderStream -> invalid "SSE event exceeds 4 MiB."
                | ServerStream _ -> raise (InvalidDataException "SSE frame too large.")

            if count > buffer.Length - lineEnd then
                let larger = pool.Rent(lineEnd + count)
                buffer.AsSpan(0, lineEnd).CopyTo larger
                pool.Return buffer
                buffer <- larger

            rest.Slice(0, count).CopyTo(buffer.AsSpan lineEnd)
            lineEnd <- lineEnd + count
            offset <- offset + consumed
            size <- size + consumed

            if lf >= 0 then
                endLine ()

        offset

    interface IDisposable with
        member _.Dispose() =
            pool.Return buffer
            buffer <- Array.empty

let readSseEvents (stream: Stream) receive (ct: CancellationToken) =
    task {
        use idle = CancellationTokenSource.CreateLinkedTokenSource ct
        use frame = new SseFramer(ProviderStream)
        let buffer = Array.zeroCreate<byte> 8192
        let mutable total = 0
        let mutable reading = true

        let dispatch () =
            let data = frame.Data

            if not data.IsEmpty then
                let value = strictUtf8.GetString(data.Span.Slice(0, data.Length - 1))

                if not (String.IsNullOrWhiteSpace value) then
                    reading <- value.Trim() <> "[DONE]" && not (receive { event = frame.Name; data = value })

            frame.Reset()

        while reading do
            idle.CancelAfter streamIdleTimeout
            let! n = stream.ReadAsync(buffer.AsMemory(), idle.Token)

            if n = 0 then
                frame.FinishLine()
                dispatch ()
                reading <- false
            else
                total <- total + n

                if total > 32 * 1024 * 1024 then
                    invalid "Provider stream exceeds 32 MiB."

                let mutable offset = 0

                while reading && offset < n do
                    offset <- offset + frame.Read(ReadOnlySpan(buffer, offset, n - offset))

                    if frame.Ready then
                        dispatch ()
    }

let private requestId (response: HttpResponseMessage) =
    [ "request-id"; "x-request-id"; "openai-request-id"; "anthropic-request-id" ]
    |> List.tryPick (fun key ->
        match response.Headers.TryGetValues key with
        | true, NonNull values -> Seq.tryHead values
        | _ -> None)

// Only expose bounded diagnostic fields. Never echo arbitrary request data or a raw error body.
let private diagnostic status id key (body: string) =
    let decode root =
        let err = tryGetProperty "error" root |> Option.defaultValue root

        let code =
            match tryGetProperty "code" err with
            | Some c when c.ValueKind = JsonValueKind.Number -> Some(c.GetRawText())
            | Some c when c.ValueKind = JsonValueKind.String -> Some(asString c)
            | _ -> tryGetString "type" err

        code, tryGetString "message" err, tryGetString "request_id" root

    let code, message, serverId =
        parseObject (ReadOnlyMemory(Encoding.UTF8.GetBytes body)) decode
        |> Result.defaultValue (None, None, None)

    let redact isMessage (s: string) =
        let clean =
            match key with
            | Some k -> s.Replace(k, "[redacted]", StringComparison.Ordinal)
            | None -> s

        let sensitive =
            [
                "bearer "
                "sk-"
                "AIza"
                "eyJ"
                "secret"
                "password"
                "authorization"
                if isMessage then
                    "api key"
                    "api_key"
                    "api-key"
                    "token="
                    "token:"
                    "token "
                    "data:"
                    "https://"
                    "http://"
                    "@"
            ]

        let mutable stop = min 180 clean.Length

        for marker in sensitive do
            let i = clean.IndexOf(marker, StringComparison.OrdinalIgnoreCase)

            if i >= 0 then
                stop <- min i stop

        String(Array.init stop (fun i -> if Char.IsControl clean[i] then ' ' else clean[i]))
        + (if stop < clean.Length then "[redacted]" else "")

    let field label value =
        value
        |> Option.map (fun s -> " " + label + redact (label = "") s)
        |> Option.defaultValue ""

    let detail =
        field "code=" code
        + field "" message
        + field "request_id=" (Option.orElse serverId id)

    code, classify status body detail

let private streamResult response started decoder id key ct =
    task {
        let mutable failure = None

        let receive frame =
            use doc =
                JsonDocument.Parse(frame.data, JsonDocumentOptions(AllowDuplicateProperties = false))

            let root = doc.RootElement

            let kind =
                tryGetString "type" root
                |> Option.orElseWith (fun () -> tryGetString "event_type" root)
                |> Option.defaultValue frame.event

            if
                kind = "error"
                || kind = "response.failed"
                || (tryGetProperty "error" root).IsSome
            then
                let payload = tryGetProperty "response" root |> Option.defaultValue root
                let code, error = diagnostic 200 id key (payload.GetRawText())

                failure <-
                    Some(
                        match code with
                        | Some("rate_limit_exceeded" | "rate_limit_error" | "server_error" | "overloaded_error") when
                            not (started ())
                            ->
                            Transient(TimeSpan.Zero, error)
                        | _ -> Complete(Error error)
                    )

                true
            else
                decoder.receive kind root

        do! readSseEvents response receive ct
        return failure |> Option.defaultWith (fun () -> Complete(Ok(decoder.finish ())))
    }

let private send runtime (request: HttpRequestMessage) started decoder key (ct: CancellationToken) =
    task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
        deadline.CancelAfter headersTimeout

        use! response =
            runtime.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)

        deadline.CancelAfter streamIdleTimeout
        let status = int response.StatusCode
        let id = requestId response
        use! stream = response.Content.ReadAsStreamAsync deadline.Token

        if response.IsSuccessStatusCode then
            deadline.CancelAfter Timeout.InfiniteTimeSpan
            return! streamResult stream started decoder id key ct
        else
            let buffer = Array.zeroCreate<byte> 65536

            let! n =
                stream.ReadAtLeastAsync(buffer.AsMemory(), buffer.Length, false, deadline.Token)

            let _, error = diagnostic status id key (Encoding.UTF8.GetString(buffer, 0, n))

            if status = 429 || (status >= 500 && status <= 599) then
                let delay =
                    match response.Headers.RetryAfter with
                    | null -> TimeSpan.Zero
                    | value -> value.Delta.GetValueOrDefault(value.Date.GetValueOrDefault() - DateTimeOffset.UtcNow)

                return Transient(delay, error)
            else
                return Complete(Error error)
    }

let private execute runtime prepare (req: ProviderRequest) started (ct: CancellationToken) =
    task {
        do! runtime.gate.WaitAsync ct

        try
            let path, headers, body, decoder = prepare req
            use message = new HttpRequestMessage(HttpMethod.Post, req.model.baseUrl + path)
            message.Content <- new ByteArrayContent(body)
            (nonNull message.Content).Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
            message.Headers.Accept.Add(Headers.MediaTypeWithQualityHeaderValue "text/event-stream")

            for (name: string), (value: string) in headers do
                message.Headers.Add(name, value)

            return! send runtime message started decoder req.model.key ct
        finally
            runtime.gate.Release() |> ignore
    }

let private combine prior current =
    match prior, current with
    | None, usage
    | usage, None -> usage
    | Some a, Some b ->
        Some
            {
                input = a.input + b.input
                cachedInput = a.cachedInput + b.cachedInput
                cacheWrite = a.cacheWrite + b.cacheWrite
                output = a.output + b.output
            }

let private prepend previous turn =
    match turn with
    | TurnContent.FinalText parts -> TurnContent.FinalText(content previous @ parts)
    | TurnContent.Truncated parts -> TurnContent.Truncated(content previous @ parts)
    | TurnContent.ToolCalls parts -> TurnContent.ToolCalls(previous @ parts)
    | TurnContent.Refused _ -> turn

// Pin the authorized model during continuations. A retry builds a fresh body only after admission.
let run runtime resolve prepare candidates onPartialUsage canContinue (ct: CancellationToken) =
    // Transfer billing to the caller only on a validated success. Any other exit
    // (including cancellation while waiting for a slot) settles completed hops here.
    let mutable pending: Usage option = None
    let mutable firstInput = None
    let mutable allReported = true

    let occupancy hops measure =
        match measure, pending with
        | CurrentWindow total, _ -> total
        | GeminiInput(initial, hostedToolUse), Some usage when allReported ->
            if hops = 0 && not hostedToolUse then
                Some(defaultArg initial usage.input + usage.output)
            else
                // Hosted tools can already have accumulated input within a single response.
                firstInput
                |> Option.orElse initial
                |> Option.map (fun input -> input + usage.output)
        | GeminiInput _, _ -> None

    let withinBudget () =
        let tokens =
            pending |> Option.map (fun u -> u.input + u.output) |> Option.defaultValue 0L

        canContinue |> Option.forall (fun allowed -> allowed tokens)

    let rec candidate (token: CancellationToken) names =
        task {
            match names with
            | [] -> return Error(InferError.Other "No model configured.")
            | model :: rest ->
                let! resolved = resolve model rest token

                match resolved with
                | Error err -> return Error err
                | Ok make -> return! attempt token make rest 0 [] id 0
        }

    and attempt (token: CancellationToken) make rest hops prior continuation retries =
        task {
            token.ThrowIfCancellationRequested()
            let mutable started = false
            let req: ProviderRequest = make (fun () -> started <- true) |> continuation

            match! execute runtime prepare req (fun () -> started) token with
            | Complete(Error e) -> return Error e
            | Complete(Ok(step, spend, measure)) ->
                pending <- combine pending spend
                allReported <- allReported && spend.IsSome

                match measure with
                | GeminiInput(initial, _) when hops = 0 -> firstInput <- initial
                | GeminiInput _
                | CurrentWindow _ -> ()

                match step with
                | Finished turn ->
                    return
                        validate (prepend prior turn, pending)
                        |> Result.map (fun value -> value, req.model.scope, req.model.config, occupancy hops measure)
                | Failed msg -> return Error(InferError.Other msg)
                | ContextLimit msg -> return Error(InferError.ContextLimit msg)
                | Continue _ when hops >= 5 -> return Error(InferError.Other "Provider continuation limit exceeded.")
                | Continue _ when not (withinBudget ()) ->
                    return Error(InferError.Other "Token budget exhausted before continuation.")
                | Continue(parts, resume) -> return! attempt token make rest (hops + 1) (prior @ parts) resume 0
            | Transient(delay, _) when retries < 3 ->
                let ms =
                    max delay.TotalMilliseconds (float (200 <<< retries))
                    + Random.Shared.NextDouble() * 100.

                do! Task.Delay(TimeSpan.FromMilliseconds(min totalTimeout.TotalMilliseconds ms), token)
                return! attempt token make rest hops prior continuation (retries + 1)
            | Transient(_, error) ->
                if hops = 0 && not rest.IsEmpty then
                    return! candidate token rest
                else
                    return Error error
        }

    task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
        deadline.CancelAfter totalTimeout
        let token = deadline.Token

        try
            try
                let! result = candidate token candidates

                if Result.isOk result then
                    pending <- None

                return result
            finally
                Option.iter (defaultArg onPartialUsage ignore) pending
        with
        | :? ImageWindowExceeded as ex -> return Error(InferError.ContextLimit ex.Message)
        | :? OperationCanceledException when not ct.IsCancellationRequested ->
            return Error(InferError.Other "Provider request timed out.")
        | :? JsonException
        | :? FormatException
        | :? InvalidOperationException
        | :? ArgumentException -> return Error(InferError.Other "Malformed provider request or stream.")
        | :? HttpRequestException
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException as ex -> return Error(InferError.Other ex.Message)
    }
