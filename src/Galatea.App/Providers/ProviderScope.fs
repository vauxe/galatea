namespace Galatea.App.Providers

open Galatea.App.Common
open System
open System.Collections.Generic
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
    let load (files: SessionId -> FileRef -> byte array) (request: ModelRequest) : Images =
        Blocks.references request
        |> List.map (fun (session, file) ->
            let loaded =
                try
                    Ok(files session file)
                with
                | :? IOException
                | :? UnauthorizedAccessException as error -> Error error.Message

            (session, file), loaded)
        |> Map.ofList

/// Shares each account binding across Sessions that use the same registration file.
type internal RegistrationSources
    (createSource: string -> Result<ChatGptAuth.Source option, ProviderError * string option>) =
    let gate = obj ()
    let sources = Dictionary<string, ChatGptAuth.Source>(StringComparer.Ordinal)

    member _.Get(path: string) =
        let path = Path.GetFullPath path

        lock gate (fun () ->
            match sources.TryGetValue path with
            | true, value -> Ok value
            | false, _ ->
                match createSource path with
                | Error(error, _) -> Error { error with started = false }
                | Ok None -> Error(Credentials.missingRegistration path)
                | Ok(Some value) ->
                    sources.Add(path, value)
                    Ok value)

module ProviderScope =
    let internal createWithSources
        (configuration: ProviderConfiguration)
        (files: SessionId -> FileRef -> byte array)
        (sources: RegistrationSources)
        =
        let authorize (cancellation: CancellationToken) : Task<Result<(string * string) list, ProviderError>> =
            match configuration.auth with
            | ProviderAuth.ChatGptAuthFile path ->
                match sources.Get path with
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
                        let images = ImageFiles.load files request

                        let render =
                            match dialect with
                            | ProviderDialect.Responses -> ResponsesDialect.render
                            | ProviderDialect.Messages -> MessagesDialect.render
                            | ProviderDialect.Chat -> ChatDialect.render

                        let! transported =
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
                | ProviderErrors.Failure(error, _) ->
                    return
                        Error
                            { error with
                                started = state.Value.generated }
                | TransportFailure.Recognized failure ->
                    return Error(Fault.toProviderError state.Value.generated failure)
            }

        let stream
            (settings: Settings)
            (request: ModelRequest)
            (onDelta: bool -> string -> unit)
            (cancellation: CancellationToken)
            =
            let model = RequestModel.resolve configuration settings

            native (ProviderKinds.dialect configuration.kind) model request onDelta cancellation

        fun settings -> { stream = stream settings }

    let internal createWithSource configuration files createSource =
        createWithSources configuration files (RegistrationSources createSource)

    let create configuration files =
        createWithSource configuration files ChatGptAuth.createSource
