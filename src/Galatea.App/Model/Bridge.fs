namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open Galatea.Core
open Galatea.Runtime
open Galatea.App.ProviderProtocol

[<RequireQualifiedAccess>]
type ProviderBridgeFailure =
    | InvalidEnvelopeLimit
    | ReservedToolName
    | InvalidBinding of ModelBindingError

type ProviderObservation =
    private
        { responseValue: ModelResponse
          rejectionValue: string option }

module ProviderObservation =
    let response observation = observation.responseValue
    let rejection observation = observation.rejectionValue

[<RequireQualifiedAccess>]
type ProviderDecision =
    | Proposed of proposal: Proposal * usage: ResourceUsage option
    | Rejected of diagnostic: ExactText * usage: ResourceUsage option

type ProviderBridge =
    private
        { adapterValue: ModelAdapter
          decodeValue: ProposalDecoder
          observeValue: ModelCallId -> byte[] -> Result<ProviderObservation, ExactText>
          decideScratchValue:
              string -> SubagentModelContext -> Threading.CancellationToken -> Threading.Tasks.Task<ProviderDecision> }

module ProviderBridge =

    [<Literal>]
    let private envelopeVersion = "galatea-provider-v1"

    [<Literal>]
    let private maximumDiagnosticBytes = 1024L

    type private Envelope =
        { version: string
          callId: string
          targetBinding: ModelBinding
          wireBinding: ProviderBinding
          response: ModelResponse
          proposal: Proposal option
          rejection: string option }

    let private serializerOptions =
        let options = JsonSerializerOptions()
        options.UnmappedMemberHandling <- JsonUnmappedMemberHandling.Disallow
        options.Converters.Add(JsonFSharpConverter())
        options

    let private diagnostic value =
        ExactText.tryCreate maximumDiagnosticBytes value
        |> Result.defaultWith (fun _ ->
            ExactText.tryCreate maximumDiagnosticBytes "provider response is invalid"
            |> Result.defaultWith (fun failure ->
                invalidOp (sprintf "could not construct provider diagnostic: %A" failure)))

    let private usage (response: ModelResponse) =
        response.usage
        |> Option.bind (fun value ->
            if
                value.totalInputTokens < 0L
                || value.outputTokens < 0L
                || value.totalInputTokens > Int64.MaxValue - value.outputTokens
            then
                None
            else
                ResourceUsage.tryCreate (value.totalInputTokens + value.outputTokens))

    let private quoted value = JsonSerializer.Serialize value

    let private revision value =
        value |> Revision.toInt64 |> _.ToString(CultureInfo.InvariantCulture)

    let private instant (Instant value) =
        value.ToString(CultureInfo.InvariantCulture)

    let private referenceText kind reference =
        let preview =
            reference
            |> ExactContentRef.preview
            |> Option.map (ExactText.value >> quoted)
            |> Option.defaultValue "null"

        sprintf
            "[%s digest=%s media_type=%s bytes=%d preview=%s]"
            kind
            (reference |> ExactContentRef.digest |> ContentDigest.toText)
            (reference |> ExactContentRef.mediaType |> quoted)
            (ExactContentRef.byteLength reference)
            preview

    let private renderAgentContent =
        function
        | AgentContent.Text text -> ExactText.value text
        | AgentContent.Media reference -> referenceText "media" reference
        | AgentContent.Reference reference -> referenceText "reference" reference

    let private renderStateContent content =
        content
        |> StateContent.content
        |> List.map renderAgentContent
        |> String.concat "\n"

    let private sourceText source =
        let principal =
            match EventSource.authenticatedPrincipal source with
            | None -> " principal=null assurance=null"
            | Some value ->
                " principal="
                + quoted (AuthenticatedPrincipal.identity value)
                + " assurance="
                + quoted (AuthenticatedPrincipal.assurance value)

        "adapter="
        + quoted (EventSource.adapter source)
        + " channel="
        + quoted (EventSource.channel source)
        + principal

    let private historySourceText =
        function
        | HistorySource.Event source -> "event " + sourceText source
        | HistorySource.Agent id -> "agent=" + quoted (AgentId.toText id)
        | HistorySource.Action id -> "action=" + quoted (ActionId.toText id)

    let private eventKindText =
        function
        | EventKind.Input -> "input"
        | EventKind.Startup -> "startup"
        | EventKind.Reminder -> "reminder"
        | EventKind.OperationChange -> "operation_change"
        | EventKind.Continuation -> "continuation"

    let private historyKindText =
        function
        | HistoryCandidateKind.Event kind -> "event:" + eventKindText kind
        | HistoryCandidateKind.Reply -> "reply"
        | HistoryCandidateKind.StateChange -> "state_change"
        | HistoryCandidateKind.ActionIntent -> "action_intent"
        | HistoryCandidateKind.ActionResult -> "action_result"
        | HistoryCandidateKind.Failure -> "failure"

    let private goalStatusText =
        function
        | GoalStatus.Active -> "active"
        | GoalStatus.Deferred reason -> "deferred:" + (reason |> NonBlankText.text |> ExactText.value)
        | GoalStatus.Completed(reason, _) -> "completed:" + (reason |> NonBlankText.text |> ExactText.value)
        | GoalStatus.Retired reason -> "retired:" + (reason |> NonBlankText.text |> ExactText.value)

    let private candidateReferenceText =
        function
        | CandidateRef.Goal id -> "goal:" + GoalId.toText id
        | CandidateRef.History id -> "history:" + HistoryId.toText id
        | CandidateRef.Memory id -> "memory:" + MemoryItemId.toText id

    let private contextContinuationText =
        function
        | ContextContinuation.At reference -> "at:" + candidateReferenceText reference
        | ContextContinuation.Unavailable reason -> "unavailable:" + (reason |> NonBlankText.text |> ExactText.value)

    let private requiredReferenceText =
        function
        | RequiredContextRef.OpenOperation id -> "open_operation:" + ActionId.toText id
        | RequiredContextRef.Capability name -> "capability:" + ProposalItemName.value name
        | RequiredContextRef.Limit name -> "limit:" + ProposalItemName.value name

    let private capabilityText =
        function
        | ActionCapability.Reply -> "reply"
        | ActionCapability.InternalContinuation -> "internal_continuation"
        | ActionCapability.Tool contract ->
            "tool:"
            + (contract |> ToolContractKey.name |> NonBlankText.text |> ExactText.value)
            + "@"
            + (contract |> ToolContractKey.digest |> ContentDigest.toText)

    let private systemText context =
        let thread = ModelContext.thread context
        let profile = ModelContext.profile context

        let goals =
            ModelContext.goals context
            |> List.map (fun goal ->
                sprintf
                    "goal id=%s revision=%s status=%s"
                    (goal |> GoalHeader.id |> GoalId.toText)
                    (goal |> GoalHeader.revision |> revision)
                    (goal |> GoalHeader.status |> goalStatusText |> quoted))
            |> String.concat "\n"

        let capabilities =
            context
            |> ModelContext.capabilities
            |> ContextCapabilities.values
            |> ActionCapabilities.values
            |> List.map capabilityText
            |> String.concat "\n"

        let required =
            ModelContext.requiredItems context
            |> List.map (fun item ->
                sprintf
                    "required %s revision=%s\n%s"
                    (item |> RequiredContextItem.reference |> requiredReferenceText)
                    (item |> RequiredContextItem.revision |> revision)
                    (item |> RequiredContextItem.content |> renderStateContent))
            |> String.concat "\n"

        let omissions =
            ModelContext.omissions context
            |> List.map (fun omission ->
                let range = ContextOmission.range omission

                sprintf
                    "omitted kind=%A first=%s last=%s count=%d continuation=%s"
                    (ContextOmission.kind omission)
                    (range |> ContextRange.first |> candidateReferenceText)
                    (range |> ContextRange.last |> candidateReferenceText)
                    (ContextOmission.count omission)
                    (omission |> ContextOmission.continuation |> contextContinuationText))
            |> String.concat "\n"

        String.concat
            "\n\n"
            [ "[decision]\n" + (context |> ModelContext.decision |> renderStateContent)
              "[proposal_format]\n"
              + (context |> ModelContext.proposalFormat |> renderStateContent)
              sprintf
                  "[thread]\nid=%s revision=%s event_position=%d working_directory=%s"
                  (thread |> ThreadContext.id |> ThreadId.toText)
                  (thread |> ThreadContext.revision |> revision)
                  (thread |> ThreadContext.position |> EventPosition.toInt64)
                  (thread
                   |> ThreadContext.workingDirectory
                   |> NonBlankText.text
                   |> ExactText.value
                   |> quoted)
              sprintf
                  "[profile]\nrevision=%s\n%s"
                  (profile |> Profile.revision |> revision)
                  (profile |> Profile.content |> renderStateContent)
              "[goal_headers]\n" + goals
              "[capabilities]\n" + capabilities
              "[required]\n" + required
              "[omissions]\n" + omissions ]

    let private toolPublicationText publication =
        let contract = ToolPublication.contract publication

        sprintf
            "tool name=%s digest=%s\ndescription=%s\ninput_schema=%s"
            (contract
             |> ToolContractKey.name
             |> NonBlankText.text
             |> ExactText.value
             |> quoted)
            (contract |> ToolContractKey.digest |> ContentDigest.toText |> quoted)
            (publication |> ToolPublication.description |> ExactText.value |> quoted)
            (publication |> ToolPublication.inputSchema |> ExactText.value |> quoted)

    let private scratchSystemText context =
        let thread = SubagentModelContext.thread context

        let tools =
            context
            |> SubagentModelContext.tools
            |> List.map toolPublicationText
            |> String.concat "\n\n"

        String.concat
            "\n\n"
            [ "[decision]\n"
              + (context |> SubagentModelContext.decision |> renderStateContent)
              "[proposal_format]\n"
              + (context |> SubagentModelContext.proposalFormat |> renderStateContent)
              sprintf
                  "[scratch]\nid=%s thread=%s environment=%s working_directory=%s turn=%d maximum_turns=%d maximum_actions_per_turn=%d maximum_duration_ms=%d"
                  (context |> SubagentModelContext.subagent |> SubagentId.toText)
                  (thread |> ThreadContext.id |> ThreadId.toText)
                  (context
                   |> SubagentModelContext.environment
                   |> NonBlankText.text
                   |> ExactText.value
                   |> quoted)
                  (thread
                   |> ThreadContext.workingDirectory
                   |> NonBlankText.text
                   |> ExactText.value
                   |> quoted)
                  (SubagentModelContext.turn context)
                  (SubagentModelContext.maximumTurns context)
                  (SubagentModelContext.maximumActionsPerTurn context)
                  (SubagentModelContext.maximumDurationMilliseconds context)
              "[tools]\n" + tools ]

    let private blobRef reference =
        { hash = reference |> ExactContentRef.digest |> ContentDigest.toText
          mediaType = ExactContentRef.mediaType reference
          byteLength = ExactContentRef.byteLength reference }

    let private contentParts content =
        content
        |> StateContent.content
        |> List.map (function
            | AgentContent.Text text -> ContentPart.Text(ExactText.value text)
            | AgentContent.Media reference -> ContentPart.Image(blobRef reference)
            | AgentContent.Reference reference ->
                ContentPart.Referenced
                    { blob = blobRef reference
                      preview =
                        reference
                        |> ExactContentRef.preview
                        |> Option.map ExactText.value
                        |> Option.defaultValue "" })

    let private message role source content =
        { source = source
          role = role
          content = content |> List.map MessagePart.Content
          artifact = None }

    let private candidateMessage =
        function
        | ContextCandidate.Goal goal ->
            let label =
                sprintf
                    "[candidate goal id=%s revision=%s status=%s]\n"
                    (goal |> Goal.id |> GoalId.toText)
                    (goal |> Goal.revision |> revision)
                    (goal |> Goal.status |> goalStatusText |> quoted)

            message (User(Principal "galatea-context")) None (Text label :: (goal |> Goal.content |> contentParts))
        | ContextCandidate.Memory memory ->
            let body = Memory.body memory

            let label =
                sprintf
                    "[candidate memory id=%s revision=%s kind=%A pin=%A]\n"
                    (memory |> Memory.id |> MemoryItemId.toText)
                    (memory |> Memory.revision |> revision)
                    (MemoryBody.kind body)
                    (Memory.pin memory)

            message
                (User(Principal "galatea-context"))
                None
                (Text label :: (body |> MemoryBody.content |> contentParts))
        | ContextCandidate.History history ->
            let kind = HistoryCandidate.kind history

            let role =
                match kind with
                | HistoryCandidateKind.Reply -> Agent
                | _ -> User(Principal "galatea-context")

            let label =
                sprintf
                    "[candidate history id=%s revision=%s recorded_at=%s kind=%s source=%s]\n"
                    (history |> HistoryCandidate.id |> HistoryId.toText)
                    (history |> HistoryCandidate.revision |> revision)
                    (history |> HistoryCandidate.recordedAt |> instant)
                    (historyKindText kind)
                    (history |> HistoryCandidate.source |> historySourceText)

            let detail =
                match HistoryCandidate.detail history with
                | HistoryDetail.Empty -> [ Text "[empty]" ]
                | HistoryDetail.Available content -> contentParts content
                | HistoryDetail.Unavailable reason ->
                    [ Text(
                          "[unavailable reason="
                          + (reason |> NonBlankText.text |> ExactText.value |> quoted)
                          + "]"
                      ) ]

            message
                role
                (Some(ProviderPosition(history |> HistoryCandidate.position |> HistoryPosition.toInt64)))
                (Text label :: detail)

    let private eventMessage event =
        let label =
            sprintf
                "[triggering_event id=%s kind=%s source=%s]\n"
                (event |> AgentEvent.id |> EventId.toText)
                (event |> AgentEvent.kind |> eventKindText)
                (event |> AgentEvent.source |> sourceText)

        message
            (User(Principal "galatea-event"))
            None
            (Text label
             :: (event
                 |> AgentEvent.content
                 |> List.map (function
                     | AgentContent.Text text -> Text(ExactText.value text)
                     | AgentContent.Media reference -> Image(blobRef reference)
                     | AgentContent.Reference reference ->
                         Referenced
                             { blob = blobRef reference
                               preview =
                                 reference
                                 |> ExactContentRef.preview
                                 |> Option.map ExactText.value
                                 |> Option.defaultValue "" })))

    let private offeredTools publications context =
        let capabilities =
            context
            |> ModelContext.capabilities
            |> ContextCapabilities.values
            |> ActionCapabilities.values
            |> Set.ofList

        publications
        |> List.filter (fun publication ->
            publication
            |> ToolPublication.contract
            |> ActionCapability.Tool
            |> fun tool -> Set.contains tool capabilities)

    let private frameFor identity publications context =
        let offered = offeredTools publications context

        let catalog = ToolCatalog.create [ ProposalProjection.definition ]

        { system = [ Text(systemText context) ]
          recent =
            (context |> ModelContext.selectedCandidates |> List.map candidateMessage)
            @ [ eventMessage (ModelContext.event context) ]
          catalog = catalog
          turn = identity |> ModelTurnId.fromIdentity |> Some },
        offered

    let private scratchFrame identity context =
        let offered = SubagentModelContext.tools context
        let catalog = ToolCatalog.create [ ProposalProjection.definition ]

        { system = [ Text(scratchSystemText context) ]
          recent =
            (context
             |> SubagentModelContext.history
             |> List.map (ContextCandidate.History >> candidateMessage))
            @ [ eventMessage (SubagentModelContext.event context) ]
          catalog = catalog
          turn = identity |> ModelTurnId.fromIdentity |> Some },
        offered

    let private frame publications request =
        let context = ModelRequest.context request

        let identity = context |> ModelContext.event |> AgentEvent.id |> EventId.toText

        frameFor identity publications context

    let private mapProposal contentLimits proposalLimits offered response =
        if response.termination = ModelTermination.OutputLimit then
            Error "provider output ended at its output limit"
        else
            match response.parts with
            | [ ModelToolCall request ] when request.tool = ToolName ProposalProjection.toolName ->
                let (ToolArgs arguments) = request.args
                ProposalProjection.decode contentLimits proposalLimits offered arguments
            | _ -> Error "provider response must contain exactly one galatea_transition call"

    let private deserialize (bytes: byte[]) =
        try
            if isNull bytes then
                Error(diagnostic "provider response is missing")
            else
                let envelope = JsonSerializer.Deserialize<Envelope>(bytes, serializerOptions)

                if isNull (box envelope) then
                    Error(diagnostic "provider response is null")
                else
                    Ok envelope
        with
        | :? JsonException
        | :? NotSupportedException
        | :? ArgumentException -> Error(diagnostic "provider response is malformed")

    let private validateEnvelope binding wireBinding callId envelope =
        if
            not (String.Equals(envelope.version, envelopeVersion, StringComparison.Ordinal))
            || not (String.Equals(envelope.callId, ModelCallId.toText callId, StringComparison.Ordinal))
            || envelope.targetBinding <> binding
            || envelope.wireBinding <> wireBinding
            || isNull (box envelope.response)
            || envelope.proposal.IsSome = envelope.rejection.IsSome
        then
            Error(diagnostic "provider response binding is inconsistent")
        else
            Ok envelope

    let private observeEnvelope binding wireBinding callId bytes =
        deserialize bytes
        |> Result.bind (validateEnvelope binding wireBinding callId)
        |> Result.map (fun envelope ->
            { responseValue = envelope.response
              rejectionValue = envelope.rejection })

    let private decodeEnvelope binding wireBinding callId bytes =
        deserialize bytes
        |> Result.bind (validateEnvelope binding wireBinding callId)
        |> Result.bind (fun envelope ->
            match envelope.proposal, envelope.rejection with
            | Some proposal, None -> Ok proposal
            | None, Some reason -> Error(diagnostic reason)
            | _ -> Error(diagnostic "provider response has no single proposal result"))

    let tryCreate account contentLimits proposalLimits maximumEnvelopeBytes publications (client: ModelClient) =
        if maximumEnvelopeBytes <= 0L || maximumEnvelopeBytes > int64 Array.MaxLength then
            Error ProviderBridgeFailure.InvalidEnvelopeLimit
        elif
            publications
            |> List.exists (fun publication ->
                publication
                |> ToolPublication.contract
                |> ToolContractKey.name
                |> NonBlankText.text
                |> ExactText.value
                |> fun name -> String.Equals(name, ProposalProjection.toolName, StringComparison.Ordinal))
        then
            Error ProviderBridgeFailure.ReservedToolName
        else
            let (ModelIdentity model) = client.binding.identity

            match
                ModelBinding.tryCreate
                    client.binding.provider
                    account
                    model
                    client.binding.endpoint
                    client.binding.credentialPrincipal
            with
            | Error failure -> Error(ProviderBridgeFailure.InvalidBinding failure)
            | Ok binding ->
                let decideScratch identity context cancellation =
                    task {
                        let modelFrame, offered = scratchFrame identity context
                        let! response = client.respond modelFrame cancellation
                        let modelUsage = usage response

                        match mapProposal contentLimits proposalLimits offered response with
                        | Ok proposal -> return ProviderDecision.Proposed(proposal, modelUsage)
                        | Error reason -> return ProviderDecision.Rejected(diagnostic reason, modelUsage)
                    }

                let invoke request cancellation =
                    task {
                        let modelFrame, offered = frame publications request
                        let! response = client.respond modelFrame cancellation

                        let proposal, rejection =
                            match mapProposal contentLimits proposalLimits offered response with
                            | Ok value -> Some value, None
                            | Error reason -> None, Some reason

                        let envelope =
                            { version = envelopeVersion
                              callId = request |> ModelRequest.id |> ModelCallId.toText
                              targetBinding = binding
                              wireBinding = client.binding
                              response = response
                              proposal = proposal
                              rejection = rejection }

                        let bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, serializerOptions)
                        let modelUsage = usage response

                        if bytes.LongLength > maximumEnvelopeBytes then
                            return ModelOutcome.Failed(diagnostic "provider response exceeded its reserve", modelUsage)
                        else
                            return ModelOutcome.Returned(bytes, modelUsage)
                    }

                Ok
                    { adapterValue = ModelAdapter.create binding invoke
                      decodeValue = decodeEnvelope binding client.binding
                      observeValue = observeEnvelope binding client.binding
                      decideScratchValue = decideScratch }

    let adapter bridge = bridge.adapterValue
    let decode callId bytes bridge = bridge.decodeValue callId bytes
    let observe callId bytes bridge = bridge.observeValue callId bytes

    let decideScratch identity context cancellation bridge =
        bridge.decideScratchValue identity context cancellation
