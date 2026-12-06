namespace Galatea.App.Providers

open System
open System.IO
open System.Net.Http
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Agent
open Galatea.App.Common

/// What the stream consumer wants after one event.
[<RequireQualifiedAccess>]
type internal Next =
    | Continue
    | Stop
    | Fail of Fault

module internal TransportFailure =
    /// Failed I/O while exchanging a provider request, as a failure. Other exceptions are bugs and stay exceptions.
    let (|Recognized|_|) (error: exn) =
        match error with
        | :? InvalidDataException -> Some(Fault.malformed error.Message)
        | :? HttpRequestException
        | :? IOException
        | :? TimeoutException
        | :? OperationCanceledException ->
            Some(Fault.create ProviderErrorKind.Unavailable ("Provider transport failed: " + error.Message))
        | _ -> None

[<NoComparison>]
type internal ProviderBody = { json: JsonObject; hasImages: bool }

/// HTTP streaming for every dialect. Each SSE payload is parsed once and passed to the consumer.
module internal ProviderHttpStream =
    let responseHeadersTimeout = TimeSpan.FromSeconds 120.
    let bodyInactivityTimeout = TimeSpan.FromSeconds 180.
    let responseTimeout = TimeSpan.FromMinutes 15.

    /// Error bodies are diagnostics; they share the per-event bound and a failed read leaves them empty.
    let private failureDetails inactivity maxBytes (content: HttpContent) cancellation =
        task {
            try
                return! HttpBody.readUtf8With (Some inactivity) maxBytes content cancellation
            with
            | :? HttpRequestException
            | :? IOException
            | :? InvalidDataException
            | :? TimeoutException
            | :? OperationCanceledException -> return ""
        }

    let private send
        (client: HttpClient)
        headerTimeout
        (url: string)
        (headers: (string * string) list)
        (body: ProviderBody)
        cancellation
        =
        task {
            let content: HttpContent =
                if body.hasImages then
                    new RequestContent(body.json)
                else
                    new ReadOnlyMemoryContent(
                        JsonCodec.writeMemory JsonCodec.compact (fun writer -> body.json.WriteTo writer)
                    )

            content.Headers.ContentType <- Headers.MediaTypeHeaderValue("application/json", "utf-8")
            use request = new HttpRequestMessage(HttpMethod.Post, url, Content = content)

            let headers = ("Accept", "text/event-stream") :: headers

            let invalid =
                headers
                |> List.tryPick (fun (name, value) ->
                    let validName =
                        name.Length > 0
                        && name
                           |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || "!#$%&'*+-.^_`|~".Contains c)

                    let validValue = value |> Seq.forall (fun c -> c >= ' ' && c <= '~')

                    if validName && validValue && request.Headers.TryAddWithoutValidation(name, value) then
                        None
                    else
                        Some(
                            Fault.create
                                ProviderErrorKind.Authentication
                                "Provider authorization produced an invalid HTTP header."
                        ))

            match invalid with
            | Some failure -> return Error failure
            | None ->
                let! response =
                    HttpBody.withDeadline (Some headerTimeout) cancellation (fun token ->
                        client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token))

                return Ok response
        }

    /// Posts `body` and passes each parsed event to `onEvent` until it stops or the stream ends.
    let readWith
        client
        (clock: TimeProvider)
        headerTimeout
        inactivity
        totalTimeout
        (model: RequestModel)
        (url: string)
        (headers: (string * string) list)
        (body: ProviderBody)
        (onEvent: JsonElement -> Next)
        (cancellation: CancellationToken)
        : Task<Result<unit, Fault>> =
        task {
            use deadline = new CancellationTokenSource(totalTimeout, clock)

            use lifetime =
                CancellationTokenSource.CreateLinkedTokenSource(cancellation, deadline.Token)

            let requestToken = lifetime.Token
            let inactivity = inactivity, clock
            let mutable submitted = false

            try
                match! send client (headerTimeout, clock) url headers body requestToken with
                | Error failure -> return Error failure
                | Ok response when not response.IsSuccessStatusCode ->
                    use failed = response

                    let! details =
                        failureDetails inactivity model.maxEventBytes failed.Content requestToken

                    cancellation.ThrowIfCancellationRequested()
                    return Error(ProviderErrors.statusFailure (RequestModel.kind model) failed details |> fst)
                | Ok response ->
                    submitted <- true
                    use response = response

                    let withHeaders =
                        ProviderErrors.withStreamHeaders (RequestModel.kind model) response.Headers
                    // Owned by this read: the first failure reported by the consumer or the parser.
                    let failure = ref None

                    let onJson raw =
                        match Json.withParsed raw onEvent with
                        | Ok Next.Continue -> true
                        | Ok Next.Stop -> false
                        | Ok(Next.Fail reason)
                        | Error reason ->
                            failure.Value <- Some(withHeaders reason)
                            false

                    let onData raw =
                        String.IsNullOrWhiteSpace raw || (raw <> "[DONE]" && onJson raw)

                    let media = response.Content.Headers.ContentType |> Option.ofObj

                    let hasType expected =
                        media
                        |> Option.exists (fun value ->
                            String.Equals(value.MediaType, expected, StringComparison.OrdinalIgnoreCase))

                    if hasType "application/json" then
                        let! complete =
                            HttpBody.readUtf8With (Some inactivity) model.maxResponseBytes response.Content requestToken

                        onJson complete |> ignore
                    elif
                        hasType "text/event-stream"
                        || not (response.Content.Headers.Contains "Content-Type")
                    then
                        do!
                            HttpBody.readSseEventsWith
                                (Some inactivity)
                                model.maxEventBytes
                                model.maxResponseBytes
                                response.Content
                                onData
                                requestToken
                    else
                        failure.Value <- Some(Fault.malformed "Expected application/json or text/event-stream.")

                    return
                        match failure.Value with
                        | Some reason -> Error reason
                        | None -> Ok()
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | :? OperationCanceledException when deadline.IsCancellationRequested ->
                return
                    Error
                        { Fault.create ProviderErrorKind.Unavailable "Provider response exceeded the total deadline." with
                            submitted = submitted
                        }
            | TransportFailure.Recognized reason -> return Error { reason with submitted = submitted }
        }

    let read model url headers body onEvent cancellation =
        readWith
            ProviderClient.http
            TimeProvider.System
            responseHeadersTimeout
            bodyInactivityTimeout
            responseTimeout
            model
            url
            headers
            body
            onEvent
            cancellation
