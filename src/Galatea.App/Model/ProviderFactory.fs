namespace Galatea.App

open System
open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open ProviderJson

module internal ProviderFactory =
    let private fingerprint configuration =
        let capabilities = configuration.capabilities

        Canonical.encodeFields
            [ "native-provider-v3-codex-session"
              ProviderKind.name configuration.kind
              configuration.model
              configuration.baseUrl
              Canonical.encodeOptionalString configuration.keyEnvironment
              Canonical.encodeOptionalString configuration.authFile
              string (configuration.maxOutputTokens: int64)
              Canonical.encodeOptionalString configuration.reasoningEffort
              string (capabilities.parallelTools: bool)
              string (capabilities.strictSchema: bool)
              sprintf "%A" capabilities.reasoningReplay
              Canonical.encodeOptionalString capabilities.reasoningField
              Canonical.encodeOptionalString capabilities.reasoningSummary ]
        |> Utf8.encode
        |> ContentDigest.compute
        |> ContentDigest.toText

    let private createAuthorizer
        sourceFor
        (configuration: ProviderConfiguration)
        : SessionId -> ProviderHttp.RequestAuthorizer =
        if ProviderKind.isCodex configuration.kind then
            let source: CodexAuth.Source = sourceFor configuration

            fun session cancellation ->
                task {
                    let! authorization = source.authorize (SessionId.toText session) cancellation

                    return
                        if configuration.kind = ProviderKind.ChatGptLite then
                            { authorization with
                                headers = ("x-openai-internal-codex-responses-lite", "true") :: authorization.headers }
                        else
                            authorization
                }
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
                                ProviderHttp.ProviderUnauthorized(
                                    "Credential environment variable is not set: " + name
                                )
                            ))

                    let headers =
                        if configuration.kind = ProviderKind.Anthropic then
                            [ "x-api-key", key; "anthropic-version", "2023-06-01" ]
                        else
                            [ "Authorization", "Bearer " + key ]

                    return
                        { headers = headers
                          onUnauthorized = None }
                }

    let private createAdapter limits resolve (configuration: ProviderConfiguration) authorize =
        if configuration.kind = ProviderKind.Stub then
            { adapter = fingerprint configuration
              turn =
                fun context request _ ->
                    let body =
                        match List.tryLast request.conversation with
                        | Some(TranscriptItem.Input(source, body)) when source.origin = InputOrigin.Principal ->
                            Some body
                        | _ -> None

                    body
                    |> Option.iter (fun body ->
                        context.stream
                            { session = context.session
                              turn = context.callId
                              attempt = context.attemptId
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
            let subscription = ProviderKind.isCodex configuration.kind


            { adapter = fingerprint configuration
              turn =
                fun context request cancellation ->
                    ProviderHttp.captureOutcome limits cancellation (fun () ->
                        task {
                            let media =
                                ProviderMedia.bounded limits.maxReferencedBytes (resolve request.session)

                            let body, endpoint, receive, finish, decode =
                                match configuration.kind with
                                | ProviderKind.Anthropic ->
                                    let stream = MessagesCodec.Stream(limits, configuration, request, context)

                                    MessagesCodec.render configuration media request,
                                    "/messages",
                                    stream.Receive,
                                    stream.Finish,
                                    MessagesCodec.decode limits configuration request
                                | ProviderKind.Chat ->
                                    let stream = ChatCodec.Stream(limits, configuration, request, context)

                                    ChatCodec.render configuration media request,
                                    "/chat/completions",
                                    stream.Receive,
                                    stream.Finish,
                                    ChatCodec.decode limits configuration request
                                | ProviderKind.Responses
                                | ProviderKind.ChatGpt
                                | ProviderKind.ChatGptLite ->
                                    let stream = ResponsesCodec.Stream(limits, configuration, request, context)

                                    ResponsesCodec.render configuration media request,
                                    "/responses",
                                    stream.Receive,
                                    stream.Finish,
                                    ResponsesCodec.decode limits configuration request
                                | ProviderKind.Stub -> invalidOp "The stub provider does not use a native codec."

                            let mutable complete = None

                            let onData raw =
                                if raw = "[DONE]" then
                                    receive raw
                                else
                                    let value = parse raw

                                    if
                                        (field value "output").IsSome
                                        || (optionalString value "type" = Some "message")
                                        || ((field value "choices").IsSome
                                            && (optionalString value "object" = Some "chat.completion"))
                                    then
                                        let response = decode value
                                        context.observeUsage response.usage
                                        complete <- Some response
                                        false
                                    else
                                        receive raw

                            do!
                                ProviderHttp.withAuthorizationRecovery
                                    (authorize request.session)
                                    (fun authorization ->
                                        if subscription then
                                            CodexTransport.read
                                                configuration
                                                request.session
                                                authorization
                                                body
                                                onData
                                                cancellation
                                        else
                                            ProviderHttp.readSse
                                                configuration.maxResponseBytes
                                                (configuration.baseUrl + endpoint)
                                                authorization
                                                body
                                                false
                                                onData
                                                cancellation)
                                    cancellation

                            return complete |> Option.defaultWith finish
                        }) }

    let private bind limits resolve configuration authorize =
        let adapter = createAdapter limits resolve configuration authorize

        { adapter with
            turn =
                fun context request cancellation ->
                    if
                        request.binding.model <> configuration.model
                        || request.binding.dialect <> dialect configuration
                    then
                        Task.FromResult(
                            CallOutcome.Refused(
                                Problem.create (
                                    content
                                        limits
                                        "The requested model binding does not match the configured provider. Rebind the Session before continuing."
                                )
                            )
                        )
                    else
                        adapter.turn context request cancellation }

    // A host owns this scope so response and compaction adapters share credential
    // rotation without retaining sources beyond that host's lifetime.
    type Scope(createSource: int -> string -> string -> CodexAuth.Source option) =
        let comparer =
            if OperatingSystem.IsWindows() then
                StringComparer.OrdinalIgnoreCase
            else
                StringComparer.Ordinal

        let sources = Dictionary<string, CodexAuth.Source>(comparer)

        let sourceFor configuration =
            let path =
                configuration.authFile
                |> Option.defaultWith CodexAuth.defaultAuthPath
                |> Path.GetFullPath

            let path =
                match File.ResolveLinkTarget(path, true) with
                | null -> path
                | target -> target.FullName

            lock sources (fun () ->
                match sources.TryGetValue path with
                | true, source -> source
                | _ ->
                    let source =
                        createSource configuration.maxResponseBytes path "galatea"
                        |> Option.defaultWith (fun () ->
                            invalidOp "The selected Codex authentication file is unavailable.")

                    sources.Add(path, source)
                    source)

        new() = Scope(CodexAuth.createSource)

        member _.Create limits resolve configuration =
            bind limits resolve configuration (createAuthorizer sourceFor configuration)

        member _.Family limits resolve configuration =
            let authorize = createAuthorizer sourceFor configuration

            fun (binding: SessionBinding) ->
                bind
                    limits
                    resolve
                    { configuration with
                        model = binding.model
                        reasoningEffort = binding.reasoningEffort }
                    authorize

    let create limits resolve configuration =
        Scope().Create limits resolve configuration

    let family limits resolve configuration =
        Scope().Family limits resolve configuration
