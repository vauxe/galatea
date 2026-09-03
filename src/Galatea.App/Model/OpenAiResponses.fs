namespace Galatea.App

open System
open System.IO
open System.Net
open System.Net.WebSockets
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

module OpenAiResponses =

    open ProviderContent
    open ProviderHttp

    let chatGptBaseUrl = OpenAiResponsesCodec.chatGptBaseUrl

    open OpenAiResponsesCodec
    open OpenAiResponsesStream
    open ChatGptTransport

    type private ResponsesTarget =
        { dialect: ResponsesDialect
          provider: string
          baseUrl: string
          authorize: RequestAuthorizer
          cacheKey: string -> string
          maxTokens: int option
          compressRequest: bool
          webSocketReuseMilliseconds: int64 option }

    // The target owns the few transport differences between the public Responses API and the ChatGPT subscription
    // backend. Its binding key is immutable for the client's lifetime; authorization may rotate an access token only
    // within that stable principal. Request-scoped 401 recovery may update that credential for a later Runtime-owned
    // attempt, never dispatch the rejected model request a second time here.
    let private makeModelSession
        (target: ResponsesTarget)
        (model: string)
        (maxResponseBytes: int)
        (blobs: BlobReader)
        (reasoningEffort: string option)
        : ModelClient * (unit -> unit) =
        let chatGptState =
            match target.dialect with
            | PublicApi -> None
            | ChatGptStandard
            | ChatGptLite -> Some(createChatGptSessionState target.webSocketReuseMilliseconds)

        let httpAuthorize =
            match target.dialect with
            | ChatGptLite ->
                fun ct ->
                    task {
                        let! authorization = target.authorize ct

                        return
                            { authorization with
                                headers = ("x-openai-internal-codex-responses-lite", "true") :: authorization.headers }
                    }
            | PublicApi
            | ChatGptStandard -> target.authorize

        let respond (prompt: ModelFrame) (ct: CancellationToken) =
            captureOutcome ct (fun () ->
                task {
                    ct.ThrowIfCancellationRequested()
                    do! validateFrameBlobs blobs prompt

                    let! recentInput = responsesInput blobs prompt.recent

                    let systemParts = prompt.system
                    let systemText = ProviderFormat.renderParts systemParts

                    let hasSystemImage =
                        systemParts
                        |> List.exists (function
                            | Image _ -> true
                            | Text _
                            | Referenced _ -> false)

                    let! input, instructions =
                        task {
                            match target.dialect with
                            | ChatGptLite ->
                                if List.isEmpty systemParts then
                                    return recentInput, ""
                                else
                                    let! content = responsesContent blobs systemParts

                                    return
                                        (box
                                            {| ``type`` = "message"
                                               role = "developer"
                                               content = content |}
                                         |> nonNull)
                                        :: recentInput,
                                        ""
                            | PublicApi
                            | ChatGptStandard ->
                                if hasSystemImage then
                                    let! content = responsesContent blobs systemParts

                                    return
                                        (box
                                            {| ``type`` = "message"
                                               role = "developer"
                                               content = content |}
                                         |> nonNull)
                                        :: recentInput,
                                        ""
                                else
                                    return recentInput, systemText
                        }

                    let body =
                        responsesBodyWith
                            target.dialect
                            (target.cacheKey systemText)
                            model
                            instructions
                            input
                            (responsesTools prompt.tools)
                            target.maxTokens
                            reasoningEffort

                    let url = target.baseUrl.TrimEnd '/' + "/responses"
                    // Blob reads have no cancellation channel; fence their completed request before provider IO.
                    ct.ThrowIfCancellationRequested()

                    match target.dialect with
                    | PublicApi ->
                        // Authentication is resolved inside sendOnce at the last application-controlled boundary before IO.
                        return! responsesStreamReply maxResponseBytes url httpAuthorize body target.compressRequest ct
                    | ChatGptStandard
                    | ChatGptLite ->
                        match chatGptState with
                        | None -> return invalidOp "ChatGPT transport state is missing"
                        | Some state ->
                            let lite = target.dialect = ChatGptLite

                            let turn = prompt.turn

                            return!
                                withChatGptSession state ct (fun sessionToken ->
                                    task {
                                        let httpReply () =
                                            chatGptHttpReplyUnderLease
                                                state
                                                turn
                                                maxResponseBytes
                                                url
                                                httpAuthorize
                                                body
                                                target.compressRequest
                                                sessionToken

                                        match state.webSocketReuseMilliseconds with
                                        | None -> return! httpReply ()
                                        | Some _ ->
                                            match!
                                                chatGptWebSocketReplyUnderLease
                                                    state
                                                    turn
                                                    lite
                                                    maxResponseBytes
                                                    url
                                                    target.authorize
                                                    body
                                                    sessionToken
                                            with
                                            | Some response -> return response
                                            | None -> return! httpReply ()
                                    })
                })

        let client =
            { adapter = target.provider
              respond = respond }

        let close () =
            chatGptState |> Option.iter closeChatGptSessionState

        client, close

    let create
        (model: string)
        (baseUrl: string)
        (key: string)
        (maxResponseBytes: int)
        (blobs: BlobReader)
        (maxTokens: int option)
        (reasoningEffort: string option)
        : ModelClient =
        makeModelSession
            { dialect = PublicApi
              provider = "openai-responses"
              baseUrl = baseUrl
              authorize =
                fun _ ->
                    Task.FromResult
                        { headers = [ "Authorization", "Bearer " + key ]
                          onUnauthorized = None }
              cacheKey = cacheKey
              maxTokens = maxTokens
              compressRequest = false
              webSocketReuseMilliseconds = None }
            model
            maxResponseBytes
            blobs
            reasoningEffort
        |> fst

    let private makeChatGptSessionAt
        dialect
        provider
        baseUrl
        (model: string)
        (maxResponseBytes: int)
        (maxCallDuration: TimeSpan)
        (source: CodexAuth.Source)
        (blobs: BlobReader)
        (reasoningEffort: string option)
        : ModelClient * (unit -> unit) =
        makeModelSession
            { dialect = dialect
              provider = provider
              baseUrl = baseUrl
              authorize = source.authorize
              cacheKey = fun _ -> source.sessionId
              maxTokens = None
              compressRequest = true
              webSocketReuseMilliseconds = chatGptWebSocketReuseMilliseconds maxCallDuration }
            model
            maxResponseBytes
            blobs
            reasoningEffort

    let internal createChatGptSessionAt
        (baseUrl: string)
        (model: string)
        (maxResponseBytes: int)
        (maxCallDuration: TimeSpan)
        (source: CodexAuth.Source)
        (blobs: BlobReader)
        (reasoningEffort: string option)
        : ModelClient * (unit -> unit) =
        makeChatGptSessionAt
            ChatGptStandard
            "openai-chatgpt"
            baseUrl
            model
            maxResponseBytes
            maxCallDuration
            source
            blobs
            reasoningEffort

    let internal createChatGptSession
        (model: string)
        (maxResponseBytes: int)
        (maxCallDuration: TimeSpan)
        (source: CodexAuth.Source)
        (blobs: BlobReader)
        (reasoningEffort: string option)
        : ModelClient * (unit -> unit) =
        createChatGptSessionAt chatGptBaseUrl model maxResponseBytes maxCallDuration source blobs reasoningEffort

    let internal createChatGptLiteSessionAt
        (baseUrl: string)
        (model: string)
        (maxResponseBytes: int)
        (maxCallDuration: TimeSpan)
        (source: CodexAuth.Source)
        (blobs: BlobReader)
        (reasoningEffort: string option)
        : ModelClient * (unit -> unit) =
        makeChatGptSessionAt
            ChatGptLite
            "openai-chatgpt-lite"
            baseUrl
            model
            maxResponseBytes
            maxCallDuration
            source
            blobs
            reasoningEffort

    let internal createChatGptLiteSession
        (model: string)
        (maxResponseBytes: int)
        (maxCallDuration: TimeSpan)
        (source: CodexAuth.Source)
        (blobs: BlobReader)
        (reasoningEffort: string option)
        : ModelClient * (unit -> unit) =
        createChatGptLiteSessionAt chatGptBaseUrl model maxResponseBytes maxCallDuration source blobs reasoningEffort
