namespace Galatea.App

open System
open System.Globalization
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

module internal SubagentRunner =

    type private StoredDecision =
        { proposal: Proposal
          terminalKind: SubagentTerminalKind option
          terminalContent: StateContent option }

    let private codecOptions =
        let options = JsonSerializerOptions()
        options.UnmappedMemberHandling <- JsonUnmappedMemberHandling.Disallow
        options.Converters.Add(JsonFSharpConverter())
        options

    let private encodeDecision value =
        JsonSerializer.SerializeToUtf8Bytes(value, codecOptions)

    let private decodeDecision (bytes: byte[]) =
        try
            let value = JsonSerializer.Deserialize<StoredDecision>(bytes, codecOptions)

            if isNull (box value) then
                Error "subagent decision is null"
            else
                Ok value
        with
        | :? JsonException as failure -> Error failure.Message
        | :? NotSupportedException as failure -> Error failure.Message
        | :? ArgumentException as failure -> Error failure.Message

    let private exact maximum value =
        ExactText.tryCreate maximum value
        |> Result.mapError (fun failure -> sprintf "subagent text is invalid: %A" failure)

    let private stateContent limits parts =
        StateContent.tryCreate limits parts
        |> Result.mapError (fun failure -> sprintf "subagent content is invalid: %A" failure)

    let private oneText limits value =
        exact limits.maxInlineUtf8Bytes value
        |> Result.bind (AgentContent.Text >> List.singleton >> stateContent limits)

    let private boundedEvidence limits value =
        let contentLimits = SubagentLimits.content limits
        let maximum = max 1L contentLimits.maxInlineUtf8Bytes

        let text =
            ExactText.tryCreate maximum value
            |> Result.defaultWith (fun _ ->
                ExactText.tryCreate maximum "subagent stopped"
                |> Result.defaultWith (fun failure ->
                    invalidOp (sprintf "subagent evidence capacity is invalid: %A" failure)))

        StateContent.tryCreate contentLimits [ AgentContent.Text text ]
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "subagent evidence is invalid: %A" failure))

    let private selectedPublications registry subagent =
        let selected = Subagent.tools subagent |> Set.ofList

        ToolRegistry.publications registry
        |> List.filter (fun publication -> Set.contains (ToolPublication.contract publication) selected)

    let private buildCarrierContext
        (configuration: SubagentRunnerConfiguration)
        agent
        dispatcher
        subagent
        event
        history
        publications
        =
        let pending =
            State.readPending configuration.stateLimits agent (AgentEvent.id event)
            |> Result.mapError (fun failure -> sprintf "could not open child event: %A" failure)

        pending
        |> Result.bind (fun pending ->
            let capabilities =
                publications
                |> List.map (ToolPublication.contract >> ActionCapability.Tool)
                |> fun tools -> ActionCapability.Reply :: tools
                |> ActionCapabilities.tryCreate (List.length publications + 1)
                |> Result.mapError (fun failure -> sprintf "invalid child capabilities: %A" failure)

            let policyName =
                match ExactText.tryCreate 256L "bounded scratch history only" with
                | Error failure -> Error(sprintf "invalid child policy name: %A" failure)
                | Ok text ->
                    NonBlankText.tryCreate text
                    |> Result.mapError (fun failure -> sprintf "invalid child policy name: %A" failure)

            match capabilities, policyName with
            | Ok childCapabilities, Ok name ->
                let policy =
                    SelectionPolicy.tryCreate name [ CandidateKind.History; CandidateKind.Goal; CandidateKind.Memory ]
                    |> Result.mapError (fun failure -> sprintf "invalid child selection policy: %A" failure)

                let page =
                    history
                    |> List.map ContextCandidate.History
                    |> fun candidates ->
                        CandidatePage.tryCreate candidates.Length CandidateKind.History candidates None
                    |> Result.mapError (fun failure -> sprintf "invalid child history page: %A" failure)

                let limitsContent =
                    JsonSerializer.Serialize
                        {| maximum_turns = Subagent.maximumTurns subagent
                           maximum_actions_per_turn = Subagent.maximumActionsPerTurn subagent
                           maximum_duration_ms = Subagent.maximumDurationMilliseconds subagent |}
                    |> oneText (SubagentLimits.content configuration.limits)

                match policy, page, limitsContent with
                | Ok selectionPolicy, Ok historyPage, Ok requiredContent ->
                    let emptyPage kind =
                        CandidatePage.tryCreate 0 kind [] None
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "invalid empty scratch page: %A" failure))

                    let limitName =
                        subagent
                        |> Subagent.id
                        |> SubagentId.toText
                        |> fun value -> value.Substring("subagent_".Length)
                        |> ProposalItemName.tryCreate
                        |> Result.defaultWith (fun failure ->
                            invalidOp (sprintf "invalid scratch limit name: %A" failure))

                    let required =
                        RequiredContextItem.create
                            (RequiredContextRef.Limit limitName)
                            Revision.initial
                            requiredContent

                    let requiredItems =
                        Work.requiredOpenOperations
                            configuration.workLimits
                            configuration.stateLimits
                            agent
                            (AgentEvent.thread event)
                        |> Result.map (fun openOperations -> required :: openOperations)
                        |> Result.mapError (fun failure -> sprintf "could not read child open operations: %A" failure)

                    requiredItems
                    |> Result.bind (fun currentRequiredItems ->
                        CurrentInputs.synchronize
                            dispatcher
                            (AgentEvent.thread event)
                            childCapabilities
                            currentRequiredItems
                        |> Result.mapError (fun failure ->
                            sprintf "could not publish child context inputs: %A" failure))
                    |> Result.bind (fun currentInputs ->
                        let currentRequiredItems = CurrentInputSnapshot.requiredItems currentInputs

                        ContextRequest.tryCreate
                            currentRequiredItems.Length
                            configuration.decision
                            configuration.proposalFormat
                            (PendingState.thread pending)
                            (PendingState.views pending)
                            (PendingState.event pending)
                            (CurrentInputSnapshot.capabilities currentInputs)
                            currentRequiredItems
                            selectionPolicy
                            [ historyPage; emptyPage CandidateKind.Goal; emptyPage CandidateKind.Memory ]
                        |> Result.mapError (fun failure -> sprintf "invalid child context request: %A" failure)
                        |> Result.bind (fun request ->
                            Context.build configuration.contextCapacity request
                            |> Result.mapError (fun failure -> sprintf "could not build child context: %A" failure)))
                | Error failure, _, _
                | _, Error failure, _
                | _, _, Error failure -> Error failure
            | Error failure, _
            | _, Error failure -> Error failure)

    let private storedDecision subagent : SubagentModelDecision -> Result<StoredDecision, _> =
        function
        | SubagentModelDecision.Continue requests ->
            Proposal.tryCreate
                { maxStateChanges = 0
                  maxActions = Subagent.maximumActionsPerTurn subagent }
                []
                (requests |> List.map ActionIntent.ToolCall)
            |> Result.map (fun proposal ->
                { proposal = proposal
                  terminalKind = None
                  terminalContent = None })
        | SubagentModelDecision.Complete content ->
            Proposal.tryCreate { maxStateChanges = 0; maxActions = 0 } [] []
            |> Result.map (fun proposal ->
                { proposal = proposal
                  terminalKind = Some SubagentTerminalKind.Completed
                  terminalContent = Some content })
        | SubagentModelDecision.Fail content ->
            Proposal.tryCreate { maxStateChanges = 0; maxActions = 0 } [] []
            |> Result.map (fun proposal ->
                { proposal = proposal
                  terminalKind = Some SubagentTerminalKind.Failed
                  terminalContent = Some content })
        | SubagentModelDecision.Lost content ->
            Proposal.tryCreate { maxStateChanges = 0; maxActions = 0 } [] []
            |> Result.map (fun proposal ->
                { proposal = proposal
                  terminalKind = Some SubagentTerminalKind.Lost
                  terminalContent = Some content })

    let private noOutput = OutputAdapter.create (fun _ _ -> Task.CompletedTask)

    let private settleTerminal (configuration: SubagentRunnerConfiguration) dispatcher subagent =
        let agent = configuration.agent

        match Subagent.terminal subagent with
        | None -> Ok(SubagentAdvanceResult.Waiting)
        | Some(_, evidence, _) ->
            match
                Operations.openState (SubagentLimits.content configuration.limits) agent (Subagent.startAction subagent)
            with
            | Error failure ->
                Error
                    { subagentId = Subagent.id subagent
                      reason = SubagentAdvanceFailure.Operation failure }
            | Ok state when ActionState.settlement state = Some EffectSettlement.ProvenStopped ->
                Ok(SubagentAdvanceResult.TerminalDelivered subagent)
            | Ok state ->
                match ActionState.latestAttempt state with
                | None -> Ok(SubagentAdvanceResult.TerminalDeliveryPending subagent)
                | Some attempt when ActionState.settlement state = Some EffectSettlement.MayStillRun ->
                    match
                        Operations.recordProvenStopped
                            (SubagentLimits.content configuration.limits)
                            agent
                            attempt
                            evidence
                            (configuration.clock ())
                    with
                    | Ok _ -> Ok(SubagentAdvanceResult.TerminalDelivered subagent)
                    | Error failure ->
                        Error
                            { subagentId = Subagent.id subagent
                              reason = SubagentAdvanceFailure.Operation failure }
                | Some _ -> Ok(SubagentAdvanceResult.TerminalDeliveryPending subagent)

    let private finish (configuration: SubagentRunnerConfiguration) dispatcher subagent kind evidence =
        match
            SubagentRecords.finish
                configuration.limits
                dispatcher
                (Subagent.id subagent)
                kind
                evidence
                (configuration.clock ())
        with
        | Error failure ->
            Error
                { subagentId = Subagent.id subagent
                  reason = SubagentAdvanceFailure.Record failure }
        | Ok result ->
            result
            |> SubagentTerminalResult.subagent
            |> settleTerminal configuration dispatcher

    let private finishCancellation (configuration: SubagentRunnerConfiguration) dispatcher subagent =
        match
            Loop.abandonRecorded
                configuration.loopLimits
                configuration.clock
                configuration.agent
                (subagent |> Subagent.childThread |> ThreadContext.id)
                "subagent cancellation discarded an unfinished model decision without starting a replacement"
        with
        | Error failure ->
            Error
                { subagentId = Subagent.id subagent
                  reason = SubagentAdvanceFailure.Loop(LoopResult.RuntimeFailure failure) }
        | Ok _ ->
            finish
                configuration
                dispatcher
                subagent
                SubagentTerminalKind.Cancelled
                (boundedEvidence
                    configuration.limits
                    "cancellation was observed at a child turn boundary; prior actions keep their recorded state")

    let private observeCancellation (configuration: SubagentRunnerConfiguration) dispatcher subagentId =
        match SubagentRecords.openSubagent configuration.limits configuration.agent subagentId with
        | Error failure ->
            Error
                { subagentId = subagentId
                  reason = SubagentAdvanceFailure.Record failure }
        | Ok subagent when Subagent.status subagent = SubagentStatus.CancelRequested ->
            finishCancellation configuration dispatcher subagent |> Result.map Some
        | Ok _ -> Ok None

    let private elapsed now created =
        let (Instant nowValue) = now
        let (Instant createdValue) = created

        if nowValue <= createdValue then
            0L
        else
            nowValue - createdValue

    let advance
        (configuration: SubagentRunnerConfiguration)
        dispatcher
        subagentId
        cancellation
        : Task<Result<_, SubagentAdvanceError>> =
        task {
            let agent = configuration.agent

            match SubagentRecords.openSubagent configuration.limits agent subagentId with
            | Error failure ->
                return
                    Error
                        { subagentId = subagentId
                          reason = SubagentAdvanceFailure.Record failure }
            | Ok subagent ->
                match Subagent.terminal subagent with
                | Some _ -> return settleTerminal configuration dispatcher subagent
                | None when Subagent.status subagent = SubagentStatus.CancelRequested ->
                    return finishCancellation configuration dispatcher subagent
                | None when
                    elapsed (configuration.clock ()) (Subagent.createdAt subagent)
                    >= Subagent.maximumDurationMilliseconds subagent
                    ->
                    return
                        finish
                            configuration
                            dispatcher
                            subagent
                            SubagentTerminalKind.Failed
                            (boundedEvidence configuration.limits "the bounded scratch duration was exhausted")
                | None when Subagent.turnCount subagent >= Subagent.maximumTurns subagent ->
                    return
                        finish
                            configuration
                            dispatcher
                            subagent
                            SubagentTerminalKind.Failed
                            (boundedEvidence configuration.limits "the bounded scratch model-turn limit was exhausted")
                | None ->
                    match
                        SubagentRecords.tryPendingEvent configuration.stateLimits configuration.limits agent subagentId,
                        SubagentRecords.history configuration.stateLimits configuration.limits agent subagentId
                    with
                    | Error failure, _
                    | _, Error failure ->
                        return
                            Error
                                { subagentId = subagentId
                                  reason = SubagentAdvanceFailure.Record failure }
                    | Ok None, Ok _ -> return Ok SubagentAdvanceResult.Waiting
                    | Ok(Some event), Ok history ->
                        let publications = selectedPublications configuration.tools subagent

                        if publications.Length <> (Subagent.tools subagent |> List.length) then
                            return
                                Error
                                    { subagentId = subagentId
                                      reason =
                                        SubagentAdvanceFailure.Context
                                            "the exact selected child tool surface is unavailable" }
                        else
                            match
                                buildCarrierContext configuration agent dispatcher subagent event history publications
                            with
                            | Error failure ->
                                return
                                    Error
                                        { subagentId = subagentId
                                          reason = SubagentAdvanceFailure.Context failure }
                            | Ok carrierContext ->
                                let isolatedContext =
                                    { subagentValue = subagentId
                                      threadValue = Subagent.childThread subagent
                                      initialValue = Subagent.initial subagent
                                      environmentValue = Subagent.environment subagent
                                      decisionValue = configuration.decision
                                      proposalFormatValue = configuration.proposalFormat
                                      turnValue = Subagent.turnCount subagent + 1
                                      maximumTurnsValue = Subagent.maximumTurns subagent
                                      maximumActionsPerTurnValue = Subagent.maximumActionsPerTurn subagent
                                      maximumDurationMillisecondsValue = Subagent.maximumDurationMilliseconds subagent
                                      historyValue = history
                                      eventValue = event
                                      toolsValue = publications }

                                let mutable decoded = None

                                let model =
                                    ModelAdapter.create (Subagent.model subagent) (fun request modelCancellation ->
                                        task {
                                            let carrier = ModelRequest.context request

                                            if
                                                AgentEvent.id (ModelContext.event carrier) <> AgentEvent.id event
                                                || ThreadContext.id (ModelContext.thread carrier)
                                                   <> (subagent |> Subagent.childThread |> ThreadContext.id)
                                            then
                                                let failure =
                                                    boundedEvidence
                                                        configuration.limits
                                                        "the recorded scratch carrier names another child event"

                                                let stored =
                                                    SubagentModelDecision.Lost failure
                                                    |> storedDecision subagent
                                                    |> Result.defaultWith (fun issue ->
                                                        invalidOp (sprintf "invalid lost decision: %A" issue))

                                                return
                                                    ModelOutcome.Returned(
                                                        encodeDecision stored,
                                                        Some ResourceUsage.zero
                                                    )
                                            else
                                                let! outcome =
                                                    task {
                                                        try
                                                            return!
                                                                configuration.model isolatedContext modelCancellation
                                                        with failure ->
                                                            return
                                                                SubagentModelOutcome.create
                                                                    (SubagentModelDecision.Lost(
                                                                        boundedEvidence
                                                                            configuration.limits
                                                                            ("scratch model failed: " + failure.Message)
                                                                    ))
                                                                    None
                                                    }

                                                let decision = SubagentModelOutcome.decision outcome

                                                let stored =
                                                    match storedDecision subagent decision with
                                                    | Ok value -> value
                                                    | Error failure ->
                                                        SubagentModelDecision.Fail(
                                                            boundedEvidence
                                                                configuration.limits
                                                                (sprintf "scratch decision was invalid: %A" failure)
                                                        )
                                                        |> storedDecision subagent
                                                        |> Result.defaultWith (fun nested ->
                                                            invalidOp (
                                                                sprintf
                                                                    "could not encode scratch decision failure: %A"
                                                                    nested
                                                            ))

                                                return
                                                    ModelOutcome.Returned(
                                                        encodeDecision stored,
                                                        SubagentModelOutcome.usage outcome
                                                    )
                                        })

                                let decoder _ bytes =
                                    decodeDecision bytes
                                    |> Result.bind (fun stored ->
                                        decoded <- Some stored
                                        Ok stored.proposal)
                                    |> Result.mapError (fun failure ->
                                        ExactText.tryCreate 4096L failure
                                        |> Result.defaultWith (fun issue ->
                                            invalidOp (sprintf "invalid scratch decoder diagnostic: %A" issue)))

                                let! loopResult =
                                    Loop.advance
                                        configuration.loopLimits
                                        configuration.clock
                                        decoder
                                        dispatcher
                                        model
                                        noOutput
                                        carrierContext
                                        cancellation

                                match observeCancellation configuration dispatcher subagentId with
                                | Error failure -> return Error failure
                                | Ok(Some result) -> return Ok result
                                | Ok None ->
                                    match loopResult with
                                    | LoopResult.Committed(transition, ReplyDispatch.NoReply) ->
                                        match decoded with
                                        | Some { terminalKind = Some kind
                                                 terminalContent = Some evidence } ->
                                            return finish configuration dispatcher subagent kind evidence
                                        | Some { terminalKind = None
                                                 terminalContent = None } ->
                                            return Ok(SubagentAdvanceResult.Progressed transition)
                                        | _ ->
                                            return
                                                Error
                                                    { subagentId = subagentId
                                                      reason =
                                                        SubagentAdvanceFailure.Context
                                                            "the committed scratch decision has inconsistent terminal fields" }
                                    | LoopResult.ModelFailed
                                    | LoopResult.InvalidProposal ->
                                        return
                                            finish
                                                configuration
                                                dispatcher
                                                subagent
                                                SubagentTerminalKind.Failed
                                                (boundedEvidence
                                                    configuration.limits
                                                    "the scratch model did not produce a valid bounded decision")
                                    | LoopResult.ModelLost ->
                                        return
                                            finish
                                                configuration
                                                dispatcher
                                                subagent
                                                SubagentTerminalKind.Lost
                                                (boundedEvidence
                                                    configuration.limits
                                                    "the scratch model attempt was lost and no replacement was started")
                                    | LoopResult.TransitionRejected failure when
                                        match failure.reason with
                                        | TransitionCommitFailure.InvalidTransition(TransitionError.StaleRead _) -> true
                                        | _ -> false
                                        ->
                                        return
                                            Error
                                                { subagentId = subagentId
                                                  reason = SubagentAdvanceFailure.Loop loopResult }
                                    | LoopResult.TransitionRejected _ ->
                                        return
                                            finish
                                                configuration
                                                dispatcher
                                                subagent
                                                SubagentTerminalKind.Failed
                                                (boundedEvidence
                                                    configuration.limits
                                                    "the scratch decision violated its bounded transition contract")
                                    | other ->
                                        return
                                            Error
                                                { subagentId = subagentId
                                                  reason = SubagentAdvanceFailure.Loop other }
        }
