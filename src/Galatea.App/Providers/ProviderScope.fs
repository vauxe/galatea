namespace Galatea.App.Providers

open Galatea.App.Common
open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Agent

/// One request's stream decoder, by dialect.
[<RequireQualifiedAccess>]
type internal Decoder =
    | Responses of ResponsesDialect.State
    | Messages of MessagesDialect.State
    | Chat of ChatDialect.State

/// A request's decoding progress: the decoder and whether generation produced output.
type internal StreamState = { decoder: Decoder; generated: bool }

module internal Exchange =
    let initial dialect =
        { decoder =
            match dialect with
            | ProviderDialect.Responses -> Decoder.Responses ResponsesDialect.initial
            | ProviderDialect.Messages -> Decoder.Messages MessagesDialect.initial
            | ProviderDialect.Chat -> Decoder.Chat ChatDialect.initial
          generated = false }

    let isTerminal =
        function
        | Decoder.Responses state -> ResponsesDialect.isTerminal state
        | Decoder.Messages state -> MessagesDialect.isTerminal state
        | Decoder.Chat state -> ChatDialect.isTerminal state

    /// Applies one event. A failed event still records whether it showed generated output.
    let step (model: RequestModel) (state: StreamState) (event: JsonElement) =
        let stepped =
            match state.decoder with
            | Decoder.Responses value ->
                ResponsesDialect.step model value event
                |> Result.map (fun (next, deltas) -> Decoder.Responses next, deltas)
            | Decoder.Messages value ->
                MessagesDialect.step model value event
                |> Result.map (fun (next, deltas) -> Decoder.Messages next, deltas)
            | Decoder.Chat value ->
                ChatDialect.step model value event
                |> Result.map (fun (next, deltas) -> Decoder.Chat next, deltas)

        let generated = state.generated || Failures.generated event

        match stepped with
        | Ok(decoder, deltas) ->
            let deltas = deltas |> List.filter (fun delta -> delta.text <> "")

            Ok(
                { decoder = decoder
                  generated = generated || not deltas.IsEmpty },
                deltas
            )
        | Error failure -> Error({ state with generated = generated }, failure)

    let finish (model: RequestModel) =
        function
        | Decoder.Responses state -> ResponsesDialect.finish state
        | Decoder.Messages state -> MessagesDialect.finish model state
        | Decoder.Chat state -> ChatDialect.finish model state

    let continuation =
        function
        | Decoder.Responses state -> ResponsesDialect.completedContinuation state
        | Decoder.Messages _
        | Decoder.Chat _ -> None

module internal Stub =
    /// Echoes the text of a trailing user input. It selects no tools and needs no credentials.
    let reply (model: RequestModel) (request: ModelRequest) =
        let text =
            match request.messages |> List.tryLast |> Option.map _.body with
            | Some(MessageBody.Input(Source.User, parts)) ->
                parts
                |> List.choose (function
                    | Part.Text value -> Some value
                    | Part.Image _
                    | Part.Saved _ -> None)
                |> String.concat ""
            | Some(MessageBody.Input _)
            | Some(MessageBody.Assistant _)
            | Some(MessageBody.Result _)
            | Some(MessageBody.Summary _)
            | Some(MessageBody.Notice _)
            | None -> ""

        { model = model.model
          parts = if text = "" then [] else [ Part.Text text ]
          calls = []
          reasoning = None
          native = None
          usage = Usage.zero
          stop = StopReason.Natural }

module internal Credentials =
    let apiKeyHeaders (kind: ProviderKind) (key: string) =
        if kind = ProviderKind.Anthropic then
            [ "x-api-key", key; "anthropic-version", "2026-10-21" ]
        else
            [ "Authorization", "Bearer " + key ]

    let missingKey (name: string) : ProviderError =
        { kind = ProviderErrorKind.Authentication
          message =
            $"Credential environment variable is not set: %s{name}. Set it in the environment that starts the backend, then restart the backend. Galatea does not load .env files automatically."
          started = false
          retryAfter = None }

    let missingRegistration (path: string) : ProviderError =
        { kind = ProviderErrorKind.Authentication
          message =
            $"ChatGPT registration is unavailable: %s{path}. Run galatea auth login with this absolute file path, then restart Galatea."
          started = false
          retryAfter = None }

module internal ImageFiles =
    /// Reads each image the request may present once. An unreadable file becomes a note when rendered.
    let load (files: SessionId -> FileRef -> byte array) model (request: ModelRequest) : Images =
        Blocks.references model request
        |> List.map (fun (session, file) ->
            let loaded =
                try
                    Ok(files session file)
                with
                | :? IOException
                | :? UnauthorizedAccessException as error -> Error error.Message

            (session, file), loaded)
        |> Map.ofList

/// Owns the shared state of one configured provider: the Responses connection pool and the ChatGPT
/// credential source. Adapters it creates share that state; disposing it closes the connections.
type ProviderScope
    internal
    (
        configuration: ProviderConfiguration,
        files: SessionId -> FileRef -> byte array,
        maximumIdleConnections: int,
        createSource: string -> Result<ChatGptAuth.Source option, ProviderError * string option>
    ) =
    let connections = new ResponsesSocket.Pool(maximumIdleConnections)
    let gate = obj ()
    let mutable source: ChatGptAuth.Source option = None

    let subscriptionSource path =
        lock gate (fun () ->
            match source with
            | Some value -> Ok value
            | None ->
                match createSource path with
                | Error(error, _) -> Error { error with started = false }
                | Ok None -> Error(Credentials.missingRegistration path)
                | Ok(Some value) ->
                    source <- Some value
                    Ok value)

    let authorize (cancellation: CancellationToken) : Task<Result<(string * string) list, ProviderError>> =
        match configuration.auth with
        | ProviderAuth.NoAuth -> Task.FromResult(Ok [])
        | ProviderAuth.ChatGptAuthFile path ->
            match subscriptionSource (Path.GetFullPath path) with
            | Error error -> Task.FromResult(Error error)
            | Ok source ->
                task {
                    let! headers = source.authorize cancellation
                    return headers |> Result.mapError (fun (error, _) -> { error with started = false })
                }
        | ProviderAuth.ApiKeyEnv name ->
            match Environment.GetEnvironmentVariable name with
            | NonNull key when not (String.IsNullOrWhiteSpace key) ->
                Task.FromResult(Ok(Credentials.apiKeyHeaders configuration.kind key))
            | _ -> Task.FromResult(Error(Credentials.missingKey name))

    /// The imperative shell of one request: credentials, image files, transport, and delta delivery.
    let native
        dialect
        model
        (request: ModelRequest)
        (onDelta: bool -> string -> unit)
        (cancellation: CancellationToken)
        =
        task {
            // Owned by this request: the decoder state the transport's events advance.
            let state = ref (Exchange.initial dialect)

            let onEvent event =
                match Exchange.step model state.Value event with
                | Ok(next, deltas) ->
                    state.Value <- next

                    for delta in deltas do
                        onDelta delta.reasoning delta.text

                    if Exchange.isTerminal next.decoder then
                        Next.Stop
                    else
                        Next.Continue
                | Error(next, failure) ->
                    state.Value <- next
                    Next.Fail failure

            try
                cancellation.ThrowIfCancellationRequested()

                match! authorize cancellation with
                | Error error -> return Error error
                | Ok headers ->
                    let images = ImageFiles.load files model request

                    let! transported =
                        match dialect with
                        | ProviderDialect.Responses ->
                            connections.Read(
                                model,
                                ResponsesDialect.session request,
                                headers,
                                ResponsesDialect.prepare model images request,
                                onEvent,
                                (fun () -> Exchange.continuation state.Value.decoder),
                                cancellation
                            )
                        | ProviderDialect.Messages
                        | ProviderDialect.Chat ->
                            let render =
                                if dialect = ProviderDialect.Messages then
                                    MessagesDialect.render
                                else
                                    ChatDialect.render

                            ProviderHttpStream.read
                                model
                                (RequestModel.endpoint model (ProviderDialect.path dialect))
                                headers
                                (render model images request)
                                onEvent
                                cancellation

                    return
                        transported
                        |> Result.bind (fun () -> Exchange.finish model state.Value.decoder)
                        |> Result.mapError (Fault.toProviderError state.Value.generated)
            with
            | :? OperationCanceledException when cancellation.IsCancellationRequested ->
                return raise (OperationCanceledException cancellation)
            | TransportFailure.Recognized failure -> return Error(Fault.toProviderError state.Value.generated failure)
        }

    let stream
        (settings: Settings)
        (request: ModelRequest)
        (onDelta: bool -> string -> unit)
        (cancellation: CancellationToken)
        =
        let model = RequestModel.resolve configuration settings

        match ProviderKinds.dialect configuration.kind with
        | None ->
            let turn = Stub.reply model request

            for part in turn.parts do
                match part with
                | Part.Text text -> onDelta false text
                | Part.Image _
                | Part.Saved _ -> ()

            Task.FromResult(Ok turn)
        | Some dialect -> native dialect model request onDelta cancellation

    new(configuration, files, maximumIdleConnections) =
        new ProviderScope(configuration, files, maximumIdleConnections, ChatGptAuth.createSource)

    new(configuration, files) = new ProviderScope(configuration, files, 16)

    /// The adapter for one Session's settings; `settings.model` and `settings.effort` select the model.
    member _.Adapter(settings: Settings) : ModelAdapter = { stream = stream settings }

    /// Releases a Session's cached WebSocket connection and fallback decision.
    member _.ForgetSession(SessionId id) = connections.ForgetSession id

    interface IDisposable with
        member _.Dispose() = (connections :> IDisposable).Dispose()
