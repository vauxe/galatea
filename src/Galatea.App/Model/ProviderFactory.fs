namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open JsonValue
open ProviderJson

module internal ProviderFactory =
    let private createAuthorizer
        sourceFor
        (configuration: ProviderConfiguration)
        : SessionId -> ProviderHttp.RequestAuthorizer =
        if ProviderKind.isSubscription configuration.kind then
            let source: ChatGptAuth.Source = sourceFor configuration

            fun _ -> source.authorize
        else
            fun _ _ ->
                task {
                    let name =
                        configuration.keyEnvironment
                        |> Option.defaultWith (fun () -> invalidOp "Missing credential binding.")

                    let key =
                        Environment.GetEnvironmentVariable name
                        |> Option.ofObj
                        |> Option.filter (String.IsNullOrWhiteSpace >> not)
                        |> Option.defaultWith (fun () ->
                            raise (
                                ProviderErrors.local
                                    ProviderErrorKind.Authentication
                                    (sprintf
                                        "Credential environment variable is not set: %s. Set it in the environment that starts the backend, then restart the backend. Galatea does not load .env files automatically."
                                        name)
                            ))

                    let headers =
                        if configuration.kind = ProviderKind.Anthropic then
                            [ "x-api-key", key; "anthropic-version", "2026-10-21" ]
                        else
                            [ "Authorization", "Bearer " + key ]

                    return
                        { headers = headers
                          onUnauthorized = None }
                }

    type private ProviderCodec =
        { dialect: ProviderDialect
          body: string
          endpoint: string
          receive: string -> bool
          finish: unit -> TurnResponse
          isComplete: System.Text.Json.JsonElement -> bool
          usage: System.Text.Json.JsonElement -> ModelUsage
          decode: System.Text.Json.JsonElement -> TurnResponse
          continuation: unit -> (string * System.Text.Json.Nodes.JsonNode list) option }

    let private createAdapter
        (connections: ResponsesTransport.Pool)
        limits
        resolve
        (configuration: ProviderConfiguration)
        authorize
        =
        if configuration.kind = ProviderKind.Stub then
            { imageDetailPolicy = ModelCapabilities.imageDetailPolicy configuration configuration.model
              turn =
                fun context request _ ->
                    let body =
                        match List.tryLast request.conversation with
                        | Some(TranscriptItem.Input(source, body)) when source = InputSource.User -> Some body
                        | _ -> None

                    body
                    |> Option.iter (fun body ->
                        context.stream
                            { session = context.session
                              turn = context.callId

                              reasoning = false
                              text = Content.preview body })

                    Task.FromResult(
                        CallOutcome.Returned
                            { items = body |> Option.map ModelItem.Text |> Option.toList
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage =
                                { ModelUsage.unknown with
                                    inputTokens = Some 0L
                                    outputTokens = Some 0L } }
                    ) }
        else
            { imageDetailPolicy = ModelCapabilities.imageDetailPolicy configuration configuration.model
              turn =
                fun context request cancellation ->
                    let mutable execution = ExecutionEvidence.NotStarted

                    ProviderErrors.captureOutcome limits cancellation (fun () -> execution) (fun () ->
                        task {
                            let media = ProviderMedia.bounded limits.maxReferencedBytes resolve

                            let codec =
                                match ProviderKind.dialect configuration.kind with
                                | ProviderDialect.Messages ->
                                    let stream = MessagesCodec.Stream(limits, configuration, request, context)

                                    { dialect = ProviderDialect.Messages
                                      body = MessagesCodec.render configuration media request
                                      endpoint = "/messages"
                                      receive = stream.Receive
                                      finish = stream.Finish
                                      isComplete = MessagesCodec.isComplete
                                      usage = MessagesCodec.usage
                                      decode = MessagesCodec.decode limits configuration request
                                      continuation = fun () -> None }
                                | ProviderDialect.Chat ->
                                    let stream = ChatCodec.Stream(limits, configuration, request, context)

                                    { dialect = ProviderDialect.Chat
                                      body = ChatCodec.render configuration media request
                                      endpoint = "/chat/completions"
                                      receive = stream.Receive
                                      finish = stream.Finish
                                      isComplete = ChatCodec.isComplete
                                      usage = ChatCodec.usage
                                      decode = ChatCodec.decode limits configuration request
                                      continuation = fun () -> None }
                                | ProviderDialect.Responses ->
                                    let stream = ResponsesCodec.Stream(limits, configuration, request, context)

                                    { dialect = ProviderDialect.Responses
                                      body = ResponsesCodec.render configuration media request
                                      endpoint = "/responses"
                                      receive = stream.Receive
                                      finish = stream.Finish
                                      isComplete = ResponsesCodec.isComplete
                                      usage = ResponsesCodec.usage
                                      decode = ResponsesCodec.decode limits configuration request
                                      continuation = fun () -> stream.Continuation }
                                | ProviderDialect.Stub -> invalidOp "The stub provider does not use a native codec."

                            let mutable complete = None
                            let mutable completeContinuation = None

                            let onData raw =
                                if raw = "[DONE]" then
                                    codec.receive raw
                                else
                                    let value = parse raw

                                    if ProviderErrors.generated value then
                                        execution <- ExecutionEvidence.Started

                                    // A provider can answer a streaming request with its complete reply.
                                    if codec.isComplete value then
                                        let usage = codec.usage value

                                        context.observeUsage usage

                                        if ProviderKind.isSubscription configuration.kind then
                                            raise (
                                                JsonValue.InvalidJson
                                                    "ChatGPT plan requests require a response.completed stream event."
                                            )

                                        let response = codec.decode value
                                        complete <- Some response

                                        if codec.dialect = ProviderDialect.Responses then
                                            completeContinuation <- ResponsesCodec.continuation value

                                        false
                                    else
                                        codec.receive raw

                            let finishResponse () =
                                complete |> Option.defaultWith codec.finish

                            return!
                                ProviderHttp.withAuthorizationRecovery
                                    (authorize request.session)
                                    (fun authorization ->
                                        execution <- ExecutionEvidence.Unknown

                                        if codec.dialect = ProviderDialect.Responses then
                                            connections.Read(
                                                configuration,
                                                request.session,
                                                authorization,
                                                codec.body,
                                                onData,
                                                finishResponse,
                                                (fun () ->
                                                    completeContinuation |> Option.orElseWith codec.continuation),
                                                cancellation
                                            )
                                        else
                                            ProviderHttp.readSse
                                                configuration.maxResponseBytes
                                                (configuration.baseUrl + codec.endpoint)
                                                authorization
                                                codec.body
                                                onData
                                                finishResponse
                                                cancellation)
                                    cancellation
                        }) }

    let private bind connections limits resolve configuration authorize =
        let adapter = createAdapter connections limits resolve configuration authorize

        { adapter with
            turn =
                fun context request cancellation ->
                    if
                        request.binding.model <> configuration.model
                        || request.binding.dialect <> dialect configuration
                    then
                        Task.FromResult(
                            CallOutcome.Refused(
                                Problem.notStarted (
                                    Problem.create (
                                        content
                                            limits
                                            "The requested model binding does not match the configured provider. Rebind the Session before continuing."
                                    )
                                )
                            )
                        )
                    else
                        adapter.turn context request cancellation }

    // A host owns this scope so response and compaction adapters share credential
    // rotation without retaining sources beyond that host's lifetime.
    type Scope(createSource: string -> ChatGptAuth.Source option, maximumIdleConnections: int) =
        let connections = new ResponsesTransport.Pool(maximumIdleConnections)

        let comparer =
            if OperatingSystem.IsWindows() then
                StringComparer.OrdinalIgnoreCase
            else
                StringComparer.Ordinal

        let sources = Dictionary<string, ChatGptAuth.Source>(comparer)

        let sourceFor configuration =
            let path =
                configuration.authFile
                |> Option.defaultWith ChatGptCredentials.defaultAuthPath
                |> Path.GetFullPath

            lock sources (fun () ->
                match sources.TryGetValue path with
                | true, source -> source
                | _ ->
                    let source =
                        createSource path
                        |> Option.defaultWith (fun () ->
                            invalidOp (
                                sprintf
                                    "ChatGPT registration is unavailable: %s. Run galatea auth login with this absolute file path, then restart Galatea."
                                    path
                            ))

                    sources.Add(path, source)
                    source)

        new(maximumIdleConnections: int) = new Scope(ChatGptAuth.createSource, maximumIdleConnections)

        member _.ForgetSession session = connections.ForgetSession session

        member _.Create limits resolve configuration =
            bind connections limits resolve configuration (createAuthorizer sourceFor configuration)

        member _.Family limits resolve configuration =
            let authorize = createAuthorizer sourceFor configuration

            fun (binding: SessionBinding) ->
                bind
                    connections
                    limits
                    resolve
                    { configuration with
                        model = binding.model
                        reasoningEffort = binding.reasoningEffort }
                    authorize

        interface IDisposable with
            member _.Dispose() = (connections :> IDisposable).Dispose()
