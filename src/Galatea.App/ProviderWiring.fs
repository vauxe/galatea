namespace Galatea.App

open System
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

[<RequireQualifiedAccess>]
type internal ProviderBase =
    | Stub
    | Wire of client: ModelClient * close: (unit -> unit)

type internal ActivatedProvider =
    { model: ModelAdapter
      close: unit -> unit }

module internal ProviderWiring =

    let private exactContent (limits: ContentLimits) value =
        ExactText.tryCreate limits.maxInlineUtf8Bytes value
        |> Result.mapError (sprintf "%A")
        |> Result.bind (fun text ->
            AgentContent.tryCreate limits [ Galatea.Core.ContentPart.Text text ]
            |> Result.mapError (sprintf "%A"))

    let private defaultBaseUrl =
        function
        | ConfiguredProviderKind.OpenAiChat
        | ConfiguredProviderKind.OpenAiResponses -> "https://api.openai.com/v1"
        | ConfiguredProviderKind.Anthropic -> "https://api.anthropic.com"
        | ConfiguredProviderKind.OpenAiChatGpt
        | ConfiguredProviderKind.OpenAiChatGptLite -> OpenAiResponses.chatGptBaseUrl
        | ConfiguredProviderKind.Stub -> "local"

    let private createBase (limits: ResolvedLimits) (model: ConfiguredModel) blobs =
        match model.kind with
        | ConfiguredProviderKind.Stub -> Ok ProviderBase.Stub
        | ConfiguredProviderKind.OpenAiChat
        | ConfiguredProviderKind.OpenAiResponses
        | ConfiguredProviderKind.Anthropic ->
            let variable = model.keyEnvironment |> Option.defaultValue ""

            let key =
                Environment.GetEnvironmentVariable variable
                |> Option.ofObj
                |> Option.filter (String.IsNullOrWhiteSpace >> not)

            match key with
            | None -> Error(sprintf "model credential environment variable '%s' is unset" variable)
            | Some key ->
                let baseUrl = model.baseUrl |> Option.defaultValue (defaultBaseUrl model.kind)

                let client =
                    match model.kind with
                    | ConfiguredProviderKind.OpenAiChat ->
                        OpenAiChat.create
                            model.model
                            baseUrl
                            key
                            limits.providerResponseBytes
                            blobs
                            model.maximumTokens
                            model.reasoningEffort
                    | ConfiguredProviderKind.OpenAiResponses ->
                        OpenAiResponses.create
                            model.model
                            baseUrl
                            key
                            limits.providerResponseBytes
                            blobs
                            model.maximumTokens
                            model.reasoningEffort
                    | ConfiguredProviderKind.Anthropic ->
                        Anthropic.create
                            model.model
                            baseUrl
                            key
                            limits.providerResponseBytes
                            blobs
                            (model.maximumTokens |> Option.defaultValue 1)
                            model.reasoningEffort
                    | _ -> invalidOp "provider kind changed after validation"

                Ok(ProviderBase.Wire(client, ignore))
        | ConfiguredProviderKind.OpenAiChatGpt
        | ConfiguredProviderKind.OpenAiChatGptLite ->
            let authFile =
                model.authenticationFile |> Option.defaultWith CodexAuth.defaultAuthPath

            match CodexAuth.createSource limits.providerResponseBytes authFile "galatea" with
            | None -> Error(sprintf "ChatGPT credential '%s' is unavailable; run `codex login`" authFile)
            | Some source ->
                let session = source.newSession ()

                let client, close =
                    if model.kind = ConfiguredProviderKind.OpenAiChatGptLite then
                        OpenAiResponses.createChatGptLiteSession
                            model.model
                            limits.providerResponseBytes
                            (TimeSpan.FromMilliseconds(float limits.modelAttemptMilliseconds))
                            session
                            blobs
                            model.reasoningEffort
                    else
                        OpenAiResponses.createChatGptSession
                            model.model
                            limits.providerResponseBytes
                            (TimeSpan.FromMilliseconds(float limits.modelAttemptMilliseconds))
                            session
                            blobs
                            model.reasoningEffort

                Ok(ProviderBase.Wire(client, close))

    let create (limits: ResolvedLimits) (model: ConfiguredModel) store =
        AgentStoreBlobReader.create limits.content.maxReferencedBytes store
        |> createBase limits model

    let private eventText event =
        event
        |> AgentEvent.content
        |> List.choose (function
            | Galatea.Core.ContentPart.Text text -> Some(ExactText.value text)
            | Galatea.Core.ContentPart.Media reference
            | Galatea.Core.ContentPart.Reference reference ->
                reference |> ExactContentRef.preview |> Option.map ExactText.value)
        |> String.concat "\n"

    let private stubResponse context =
        let canReply =
            context
            |> ModelContext.permissions
            |> DecisionPermissions.contains (DecisionPermission.Call Capability.Reply)

        let event = ModelContext.event context
        let text = eventText event

        if
            AgentEvent.kind event <> EventKind.Startup
            && canReply
            && not (String.IsNullOrEmpty text)
        then
            text
        else
            ""

    let activate clock (limits: ResolvedLimits) publications =
        function
        | ProviderBase.Stub ->
            Ok
                { model =
                    { adapter = "stub"
                      decide =
                        fun _ context _ ->
                            let response = stubResponse context

                            let decision =
                                if String.IsNullOrEmpty response then
                                    Decision.tryCreate limits.decision [] [] None |> Result.mapError (sprintf "%A")
                                else
                                    exactContent limits.content response
                                    |> Result.bind (fun content ->
                                        Decision.tryCreate limits.decision [] [ CapabilityCall.Reply content ] None
                                        |> Result.mapError (sprintf "%A"))

                            match decision with
                            | Ok value ->
                                let evidence =
                                    exactContent limits.content response
                                    |> Result.defaultWith (fun error -> invalidOp error)

                                Threading.Tasks.Task.FromResult(
                                    CallOutcome.Returned
                                        { decision = value
                                          evidence = evidence }
                                )
                            | Error error ->
                                let problem =
                                    exactContent limits.content error
                                    |> Result.defaultWith (fun failure -> invalidOp failure)
                                    |> Problem.create

                                Threading.Tasks.Task.FromResult(CallOutcome.Failed problem) }
                  close = ignore }
        | ProviderBase.Wire(client, close) ->
            match
                ProviderBridge.tryCreate
                    clock
                    limits.content
                    limits.decision
                    limits.modelEnvelopeBytes
                    publications
                    client
            with
            | Ok model -> Ok { model = model; close = close }
            | Error error ->
                close ()
                Error(sprintf "provider bridge is invalid: %A" error)
