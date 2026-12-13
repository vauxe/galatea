module internal Galatea.Engine.ProviderCommon

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Runtime.InteropServices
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
type Decoder =
    {
        receive: string -> JsonElement -> bool
        finish: unit -> TurnContent * Usage option
    }

type Attempt =
    | Complete of Result<TurnContent * Usage option, InferError>
    | Transient of TimeSpan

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

[<DllImport("libc", ExactSpelling = true)>]
extern uint32 geteuid()

let checkPrivate handle =
    match UnixFileStatus.statusHandle handle with
    | Some s when
        s.owner = geteuid ()
        && int s.mode &&& 0xf000 = 0x8000
        && int s.mode &&& 0o7777 = 0o600
        ->
        ()
    | _ -> raise (IOException "Expected an owner-only regular file (0600).")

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
        UTF8Encoding(false, true).GetString(Storage.readBounded stream 16384)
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
                InvalidDataException $"Missing or invalid API key for '{p.name}'. Set keyFile, apiKeyEnv or apiKey."
            ))

type private ImageWindowExceeded() =
    inherit IOException("Conversation images exceed 16 MiB.")

let loadImages filesDir =
    let limit = 16 * 1024 * 1024
    let mutable remaining = limit

    fun (media: MediaRef) ->
        let name = Storage.safeName media.fileId

        if not (List.contains media.mimeType [ "image/png"; "image/jpeg"; "image/webp"; "image/gif" ]) then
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

        let data = Storage.readBounded file remaining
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

// Messages and generateContent require a single user turn after each model response.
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

let classify status (body: string) =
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
        InferError.ContextLimit "Provider context limit exceeded."
    elif status = 200 then
        InferError.Other "Provider returned a stream error."
    else
        InferError.Other $"Provider request failed (HTTP {status})."

// Scan bytes before decoding so even a single unterminated line cannot exceed the cap.
let readSseEvents (stream: Stream) receive (ct: CancellationToken) =
    task {
        use line = new MemoryStream()
        let utf8 = UTF8Encoding(false, true)
        let buffer = Array.zeroCreate<byte> 8192
        let data = StringBuilder()
        let mutable event = ""
        let mutable size, total = 0, 0
        let mutable reading = true

        let dispatch () =
            if data.Length > 0 then
                let value = data.ToString(0, data.Length - 1)

                if not (String.IsNullOrWhiteSpace value) then
                    reading <- value.Trim() <> "[DONE]" && not (receive { event = event; data = value })

                data.Clear() |> ignore

            event <- ""
            size <- 0

        let endLine () =
            let s = utf8.GetString(line.GetBuffer(), 0, int line.Length).TrimEnd '\r'
            line.SetLength 0L

            if s = "" then
                dispatch ()
            else
                let i = s.IndexOf ':'
                let field = if i < 0 then s else s.Substring(0, i)
                let value = if i < 0 then "" else s.Substring(i + 1)

                let value =
                    if value.StartsWith(" ", StringComparison.Ordinal) then
                        value.Substring 1
                    else
                        value

                if field = "event" then
                    event <- value
                elif field = "data" then
                    data.Append(value).Append('\n') |> ignore

        while reading do
            let! n = stream.ReadAsync(buffer.AsMemory(), ct)

            if n = 0 then
                if line.Length > 0L then
                    endLine ()

                if reading then
                    dispatch ()

                reading <- false
            else
                total <- total + n

                if total > 32 * 1024 * 1024 then
                    invalid "Provider stream exceeds 32 MiB."

                for i = 0 to n - 1 do
                    if reading then
                        size <- size + 1

                        if size > 4 * 1024 * 1024 then
                            invalid "SSE event exceeds 4 MiB."

                        if buffer[i] = 10uy then
                            endLine ()
                        else
                            line.WriteByte buffer[i]
    }

let private streamResult response started decoder ct =
    task {
        let mutable failure = None

        let receive frame =
            use doc =
                JsonDocument.Parse(frame.data, JsonDocumentOptions(AllowDuplicateProperties = false))

            let root = doc.RootElement
            let kind = tryGetString "type" root |> Option.defaultValue frame.event

            if
                kind = "error"
                || kind = "response.failed"
                || (tryGetProperty "error" root).IsSome
            then
                let response = tryGetProperty "response" root |> Option.defaultValue root
                let error = tryGetProperty "error" response |> Option.defaultValue response

                let code =
                    if error.ValueKind <> JsonValueKind.Object then
                        None
                    else
                        match tryGetProperty "code" error with
                        | Some c when c.ValueKind = JsonValueKind.String -> Some(asString c)
                        | _ -> tryGetString "type" error

                failure <-
                    Some(
                        match code with
                        | Some("rate_limit_exceeded" | "rate_limit_error" | "server_error" | "overloaded_error") when
                            not (started ())
                            ->
                            Transient TimeSpan.Zero
                        | _ -> Complete(Error(classify 200 (error.GetRawText())))
                    )

                true
            else
                decoder.receive kind root

        do! readSseEvents response receive ct
        return failure |> Option.defaultWith (fun () -> Complete(validate (decoder.finish ())))
    }

let private send runtime (request: HttpRequestMessage) started decoder (ct: CancellationToken) =
    task {
        do! runtime.gate.WaitAsync ct

        try
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            deadline.CancelAfter(TimeSpan.FromMinutes 5.)
            let token = deadline.Token

            use! response =
                runtime.http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)

            let status = int response.StatusCode

            if status = 429 || status >= 500 then
                let delay =
                    match response.Headers.RetryAfter with
                    | null -> TimeSpan.Zero
                    | value -> value.Delta.GetValueOrDefault(value.Date.GetValueOrDefault() - DateTimeOffset.UtcNow)

                return Transient delay
            else
                use! stream = response.Content.ReadAsStreamAsync token

                if response.IsSuccessStatusCode then
                    return! streamResult stream started decoder token
                else
                    let buffer = Array.zeroCreate<byte> 65536
                    let! n = stream.ReadAtLeastAsync(buffer.AsMemory(), buffer.Length, false, token)
                    return Complete(Error(classify status (Encoding.UTF8.GetString(buffer, 0, n))))
        finally
            runtime.gate.Release() |> ignore
    }

let private execute runtime resolve prepare model (ct: CancellationToken) =
    task {
        let mutable started = false

        try
            let! resolved = resolve model (fun () -> started <- true)

            match resolved with
            | Error msg -> return Complete(Error(InferError.Other msg))
            | Ok(req: ProviderRequest) ->
                let path, headers, body, decoder = prepare req
                use message = new HttpRequestMessage(HttpMethod.Post, req.model.baseUrl + path)
                message.Content <- new ByteArrayContent(body)
                (nonNull message.Content).Headers.ContentType <- Headers.MediaTypeHeaderValue "application/json"
                message.Headers.Accept.Add(Headers.MediaTypeWithQualityHeaderValue "text/event-stream")

                for (name: string), (value: string) in headers do
                    message.Headers.Add(name, value)

                return! send runtime message (fun () -> started) decoder ct
        with
        | :? ImageWindowExceeded as ex -> return Complete(Error(InferError.ContextLimit ex.Message))
        | :? OperationCanceledException when not ct.IsCancellationRequested ->
            return Complete(Error(InferError.Other "Provider request timed out."))
        | :? JsonException
        | :? FormatException
        | :? InvalidOperationException
        | :? ArgumentException -> return Complete(Error(InferError.Other "Malformed provider request or stream."))
        | :? HttpRequestException
        | :? IOException
        | :? InvalidDataException
        | :? UnauthorizedAccessException as ex -> return Complete(Error(InferError.Other ex.Message))
    }

// Only HTTP failures before streaming and explicit pre-generation errors produce Transient.
let run runtime resolve prepare candidates (ct: CancellationToken) =
    let rec attempt model rest index =
        task {
            ct.ThrowIfCancellationRequested()
            let! result = execute runtime resolve prepare model ct

            match result with
            | Complete value -> return value
            | Transient delay when index < 2 ->
                let ms = min 5000. (max delay.TotalMilliseconds (float (200 <<< index)))
                do! Task.Delay(int ms, ct)
                return! attempt model rest (index + 1)
            | Transient _ ->
                match rest with
                | next :: tail -> return! attempt next tail 0
                | [] -> return Error(InferError.Other "Provider unavailable or rate limited.")
        }

    match candidates with
    | head :: tail -> attempt head tail 0
    | [] -> Task.FromResult(Error(InferError.Other "No model configured."))
