namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal ProviderFactory =
    let preservesReplay (configuration: ProviderConfiguration) (request: TurnRequest) coveredItems =
        let configuration =
            { configuration with
                model = request.binding.model }

        match ProviderKind.dialect configuration.kind with
        | ProviderDialect.Responses -> ResponsesCodec.preservesReplay configuration request coveredItems
        | ProviderDialect.Chat when ProviderKind.isDeepSeek configuration.kind ->
            ChatCodec.preservesReplay configuration request coveredItems
        | ProviderDialect.Chat
        | ProviderDialect.Messages
        | ProviderDialect.Stub -> true

    let private createAuthorizer
        sourceFor
        (configuration: ProviderConfiguration)
        : Result<ProviderHttp.RequestAuthorizer, string> =
        if ProviderKind.isSubscription configuration.kind then
            sourceFor configuration
            |> Result.map (fun (source: ChatGptAuth.Source) -> source.authorize)
        else
            Ok(fun _ ->
                task {
                    let name =
                        configuration.keyEnvironment
                        |> Option.defaultWith (fun () -> invalidOp "Missing credential binding.")

                    match Environment.GetEnvironmentVariable name with
                    | NonNull key when not (String.IsNullOrWhiteSpace key) ->
                        let headers =
                            if configuration.kind = ProviderKind.Anthropic then
                                [ "x-api-key", key; "anthropic-version", "2026-10-21" ]
                            else
                                [ "Authorization", "Bearer " + key ]

                        return
                            { headers = headers
                              onUnauthorized = None }
                    | _ ->
                        return
                            raise (
                                ProviderErrors.local
                                    ProviderErrorKind.Authentication
                                    $"Credential environment variable is not set: %s{name}. Set it in the environment that starts the backend, then restart the backend. Galatea does not load .env files automatically."
                            )
                })

    let private createAdapter
        (connections: ResponsesTransport.Pool)
        limits
        resolve
        (configuration: ProviderConfiguration)
        authorize
        =
        { imageDetailPolicy = ModelCapabilities.imageDetailPolicy configuration configuration.model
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
                elif configuration.kind = ProviderKind.Stub then
                    let body =
                        match List.tryLast request.conversation with
                        | Some(TranscriptItem.Input(source, body)) when source = InputSource.User -> Some body
                        | _ -> None

                    body |> Option.iter (fun body -> emitDelta context false (Content.preview body))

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
                    )
                else
                    let mutable execution = ExecutionEvidence.NotStarted

                    ProviderErrors.captureOutcome limits cancellation (fun () -> execution) (fun () ->
                        task {
                            let media = ProviderMedia.bounded limits.maxReferencedBytes resolve

                            let endpoint, body, receive, finish, continuation =
                                match ProviderKind.dialect configuration.kind with
                                | ProviderDialect.Messages ->
                                    let s = MessagesCodec.Stream(limits, configuration, request, context)

                                    "/messages",
                                    MessagesCodec.render configuration media request,
                                    s.Receive,
                                    s.Finish,
                                    fun () -> None
                                | ProviderDialect.Chat ->
                                    let s = ChatCodec.Stream(limits, configuration, request, context)

                                    "/chat/completions",
                                    ChatCodec.render configuration media request,
                                    s.Receive,
                                    s.Finish,
                                    fun () -> None
                                | ProviderDialect.Responses ->
                                    let s = ResponsesCodec.Stream(limits, configuration, request, context)

                                    "/responses",
                                    ResponsesCodec.render configuration media request,
                                    s.Receive,
                                    s.Finish,
                                    fun () -> s.Continuation
                                | ProviderDialect.Stub -> invalidOp "The stub provider does not use a native codec."

                            let onData (raw: string) =
                                if raw <> "[DONE]" && ProviderErrors.generated (parse raw) then
                                    execution <- ExecutionEvidence.Started

                                receive raw

                            return!
                                ProviderHttp.withAuthorizationRecovery
                                    authorize
                                    (fun authorization ->
                                        execution <- ExecutionEvidence.Unknown

                                        if ProviderKind.dialect configuration.kind = ProviderDialect.Responses then
                                            connections.Read(
                                                configuration,
                                                request.session,
                                                authorization,
                                                body,
                                                onData,
                                                finish,
                                                continuation,
                                                cancellation
                                            )
                                        else
                                            ProviderHttp.readSse
                                                configuration.maxResponseBytes
                                                (configuration.baseUrl + endpoint)
                                                authorization
                                                body
                                                onData
                                                finish
                                                cancellation)
                                    cancellation
                        }) }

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
                | true, source -> Ok source
                | _ ->
                    match createSource path with
                    | None ->
                        Error
                            $"ChatGPT registration is unavailable: %s{path}. Run galatea auth login with this absolute file path, then restart Galatea."
                    | Some source ->
                        sources.Add(path, source)
                        Ok source)

        new(maximumIdleConnections: int) = new Scope(ChatGptAuth.createSource, maximumIdleConnections)

        member _.ForgetSession session = connections.ForgetSession session

        member _.Create limits resolve configuration =
            createAuthorizer sourceFor configuration
            |> Result.map (createAdapter connections limits resolve configuration)

        member _.Family limits resolve configuration =
            createAuthorizer sourceFor configuration
            |> Result.map (fun authorize ->
                fun (binding: SessionBinding) ->
                    createAdapter
                        connections
                        limits
                        resolve
                        { configuration with
                            model = binding.model
                            reasoningEffort = binding.reasoningEffort }
                        authorize)

        interface IDisposable with
            member _.Dispose() = (connections :> IDisposable).Dispose()
