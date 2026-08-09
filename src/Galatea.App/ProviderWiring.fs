namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

[<RequireQualifiedAccess>]
type internal ProviderBase =
    | Stub of ModelBinding
    | Wire of account: string * client: ModelClient * close: (unit -> unit)

type internal ActivatedProvider =
    { model: ModelAdapter
      decode: ProposalDecoder
      subagent: SubagentModel }

module internal ProviderWiring =

    open LimitWiring

    let internal digest fields =
        Canonical.fields fields
        |> Utf8.encode
        |> fun bytes -> ContentDigest.compute bytes.LongLength bytes
        |> Result.defaultWith (fun issue -> invalidOp (sprintf "runtime wiring digest failed: %A" issue))

    let internal configDigest config =
        digest [ "galatea-run-policy-v1"; config |> AgentConfig.text |> ExactText.value ]

    let internal exactContent (limits: ContentLimits) value =
        match ExactText.tryCreate limits.maxInlineUtf8Bytes value with
        | Error issue -> Error(sprintf "%A" issue)
        | Ok text ->
            StateContent.tryCreate limits [ AgentContent.Text text ]
            |> Result.mapError (fun issue -> sprintf "%A" issue)

    let internal nonBlank maximum value =
        match ExactText.tryCreate maximum value with
        | Error issue -> Error(sprintf "%A" issue)
        | Ok text -> NonBlankText.tryCreate text |> Result.mapError (fun issue -> sprintf "%A" issue)

    let internal defaultBaseUrl =
        function
        | ConfiguredProviderKind.OpenAiChat
        | ConfiguredProviderKind.OpenAiResponses -> "https://api.openai.com/v1"
        | ConfiguredProviderKind.Anthropic -> "https://api.anthropic.com"
        | ConfiguredProviderKind.OpenAiChatGpt
        | ConfiguredProviderKind.OpenAiChatGptLite -> OpenAiResponses.chatGptBaseUrl
        | ConfiguredProviderKind.Stub -> "local"

    let internal targetBinding account (client: ModelClient) =
        let (ModelIdentity model) = client.binding.identity

        ModelBinding.tryCreate
            client.binding.provider
            account
            model
            client.binding.endpoint
            client.binding.credentialPrincipal
        |> failure "model binding"

    let internal providerBase (limits: ResolvedLimits) (model: ConfiguredModel) (agent: Agent) =
        let blobs = BlobStore.create limits.content.maxReferencedBytes agent

        match model.kind with
        | ConfiguredProviderKind.Stub ->
            ModelBinding.tryCreate "stub" model.account model.model "in-process" "none"
            |> failure "stub model binding"
            |> Result.map ProviderBase.Stub
        | ConfiguredProviderKind.OpenAiChat
        | ConfiguredProviderKind.OpenAiResponses
        | ConfiguredProviderKind.Anthropic ->
            let variable = model.keyEnvironment |> Option.defaultValue ""
            let key = Environment.GetEnvironmentVariable variable

            if String.IsNullOrWhiteSpace key then
                Error(sprintf "model credential environment variable '%s' is unset" variable)
            else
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
                    | _ -> invalidOp "keyed provider kind changed after validation"

                targetBinding model.account client
                |> Result.map (fun _ -> ProviderBase.Wire(model.account, client, ignore))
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

                match targetBinding model.account client with
                | Ok _ -> Ok(ProviderBase.Wire(model.account, client, close))
                | Error issue ->
                    close ()
                    Error issue

    let internal eventText event =
        event
        |> AgentEvent.content
        |> List.choose (function
            | AgentContent.Text text -> Some(ExactText.value text)
            | AgentContent.Media reference
            | AgentContent.Reference reference -> reference |> ExactContentRef.preview |> Option.map ExactText.value)
        |> String.concat "\n"

    let internal stubProposal context =
        let actions = JsonArray()

        let canReply =
            context
            |> ModelContext.capabilities
            |> ContextCapabilities.values
            |> ActionCapabilities.contains ActionCapability.Reply

        let event = ModelContext.event context
        let text = eventText event

        if
            AgentEvent.kind event <> EventKind.Startup
            && canReply
            && not (String.IsNullOrEmpty text)
        then
            let part = JsonObject()
            part["type"] <- JsonValue.Create "text"
            part["text"] <- JsonValue.Create text
            let content = JsonArray()
            content.Add part
            let reply = JsonObject()
            reply["type"] <- JsonValue.Create "reply"
            reply["content"] <- content
            actions.Add reply

        let root = JsonObject()
        root["state_changes"] <- JsonArray()
        root["actions"] <- actions
        root.ToJsonString()

    let internal invalidSubagent contentLimits value =
        exactContent contentLimits value
        |> Result.defaultWith (fun _ ->
            exactContent contentLimits "scratch provider decision is invalid"
            |> Result.defaultWith invalidOp)

    let internal subagentDecision contentLimits bridge (context: SubagentModelContext) cancellation =
        task {
            let identity =
                SubagentId.toText (SubagentModelContext.subagent context)
                + ":"
                + (SubagentModelContext.turn context).ToString(CultureInfo.InvariantCulture)

            let! result = ProviderBridge.decideScratch identity context cancellation bridge

            match result with
            | ProviderDecision.Rejected(reason, usage) ->
                return
                    SubagentModelOutcome.create
                        (SubagentModelDecision.Fail(invalidSubagent contentLimits (ExactText.value reason)))
                        usage
            | ProviderDecision.Proposed(proposal, usage) when not (List.isEmpty (Proposal.stateChanges proposal)) ->
                return
                    SubagentModelOutcome.create
                        (SubagentModelDecision.Fail(
                            invalidSubagent contentLimits "scratch proposals cannot change persistent agent state"
                        ))
                        usage
            | ProviderDecision.Proposed(proposal, usage) ->
                match Proposal.actions proposal with
                | [ ActionIntent.Reply content ] ->
                    return SubagentModelOutcome.create (SubagentModelDecision.Complete content) usage
                | actions when
                    not (List.isEmpty actions)
                    && actions
                       |> List.forall (function
                           | ActionIntent.ToolCall _ -> true
                           | _ -> false)
                    ->
                    let requests =
                        actions
                        |> List.choose (function
                            | ActionIntent.ToolCall request -> Some request
                            | _ -> None)

                    return SubagentModelOutcome.create (SubagentModelDecision.Continue requests) usage
                | _ ->
                    return
                        SubagentModelOutcome.create
                            (SubagentModelDecision.Fail(
                                invalidSubagent
                                    contentLimits
                                    "scratch proposals must contain one reply or one or more tool actions"
                            ))
                            usage
        }

    let internal activateProvider (limits: ResolvedLimits) registry =
        function
        | ProviderBase.Stub binding ->
            let decode _ bytes =
                try
                    ProposalProjection.decode
                        limits.content
                        limits.proposal
                        (ToolRegistry.publications registry)
                        (Utf8.decode bytes)
                    |> Result.mapError (fun issue ->
                        ExactText.tryCreate 4096L issue
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "could not bound stub diagnostic: %A" failure)))
                with failure ->
                    Error(
                        ExactText.tryCreate 4096L failure.Message
                        |> Result.defaultWith (fun issue ->
                            invalidOp (sprintf "could not bound stub failure: %A" issue))
                    )

            let model =
                ModelAdapter.create binding (fun request _ ->
                    let json = request |> ModelRequest.context |> stubProposal
                    Task.FromResult(ModelOutcome.Returned(Utf8.encode json, Some ResourceUsage.zero)))

            let child context _ =
                let report =
                    eventText (SubagentModelContext.event context)
                    |> fun value ->
                        if String.IsNullOrEmpty value then
                            "stub scratch completed"
                        else
                            value
                    |> invalidSubagent limits.content

                Task.FromResult(
                    SubagentModelOutcome.create (SubagentModelDecision.Complete report) (Some ResourceUsage.zero)
                )

            Ok
                { model = model
                  decode = decode
                  subagent = child }
        | ProviderBase.Wire(account, client, close) ->
            match
                ProviderBridge.tryCreate
                    account
                    limits.content
                    limits.proposal
                    limits.modelEnvelopeBytes
                    (ToolRegistry.publications registry)
                    client
            with
            | Error issue -> Error(sprintf "provider bridge is invalid: %A" issue)
            | Ok bridge ->
                Ok
                    { model = ProviderBridge.adapter bridge
                      decode = fun call bytes -> ProviderBridge.decode call bytes bridge
                      subagent = subagentDecision limits.content bridge }
