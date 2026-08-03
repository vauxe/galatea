namespace Galatea.Runtime

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Galatea.Core

type LoopEnv =
    { storeDir: string
      model: ModelClient
      tools: ToolRuntime
      output: OutputSink
      clock: Clock
      admissionCapacity: FrameBudget
      preferredCapacity: unit -> FrameBudget
      observeUsage: ModelFrame -> ModelUsage option -> unit
      genesis: Genesis
      standing: unit -> StandingMaterial
      providerAuthorityRevision: AuthorityRevision
      toolAuthorityRevision: AuthorityRevision
      modelTimeout: TimeSpan
      reconcileTimeout: TimeSpan
      maxCadenceSteps: int
      admitContent: (ContentPart list -> bool) -> ContentPart list -> Task<ContentPart list option>
      admitResponse: (ModelResponse -> bool) -> ModelResponse -> Task<ModelResponse option>
      admitOutcome: (ToolOutcome -> bool) -> ToolOutcome -> Task<ToolOutcome option>
      responseReservation: ContentPart
      outcomeReservation: ToolOutcome
      outcomeProjection: ToolOutcomeProjection
      report: RuntimeStatus -> unit }

type LoopState =
    { semanticState: State
      history: Assemble.HistoryWindow
      block: OperationalBlock }

module Loop =

    let private sequenceValue (SemanticSeq sequence) = sequence

    let private timestamp env =
        let (Instant milliseconds) = env.clock.now ()
        milliseconds

    let private status live =
        let cadence =
            match live.block, live.semanticState.phase with
            | OperationalBlock.ModelPaused, _ -> RuntimeCadence.ModelPaused
            | OperationalBlock.EffectBlocked callId, _ -> RuntimeCadence.EffectBlocked callId
            | OperationalBlock.CadenceLimited limit, _ -> RuntimeCadence.CadenceLimited limit
            | OperationalBlock.Ready, Rest -> RuntimeCadence.AtRest
            | OperationalBlock.Ready, ModelDue -> RuntimeCadence.ModelActive
            | OperationalBlock.Ready, ToolsDue(_, remaining) -> RuntimeCadence.ToolsActive(remaining.Length + 1)

        { cadence = cadence
          watermark = live.semanticState.head }

    let private report env live =
        env.report (status live)
        live

    let private advanceSemantic event semanticState live =
        { live with
            semanticState = semanticState
            history = Assemble.HistoryWindow.append event live.history }

    let private requireDecision message state event =
        Decide.decide state event
        |> Option.defaultWith (fun () -> raise (InvalidOperationException message))

    let private errorText (error: exn) =
        match error with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ when String.IsNullOrWhiteSpace error.Message -> error.GetType().Name
        | _ -> error.Message

    let private uncertainty stage code detail =
        Uncertain
            { stage = stage
              code = code
              detail = detail
              evidence = None }

    let private deliver env (deliveries: PendingDelivery list) =
        task {
            for delivery in deliveries do
                do! env.output.deliver delivery.sequence delivery.text
                Store.markDelivered env.storeDir delivery.sequence
        }

    let private deliverPending env =
        Store.pendingDeliveries env.storeDir |> deliver env

    let private compatibleArtifacts env (binding: ModelBinding) catalog budget projection =
        match Assemble.oldestProjectedSource projection with
        | None -> Assemble.ArtifactWindow.empty
        | Some source ->
            let stored =
                Store.readProviderArtifactWindow
                    env.storeDir
                    source
                    (int64 (max 0 budget.units))
                    binding
                    env.providerAuthorityRevision
                    catalog.revision

            let available =
                stored.availableNewestFirst
                |> List.map (fun artifact -> artifact.replySeq, artifact.artifact)
                |> Map.ofList
                |> Assemble.ArtifactWindow.ofMap

            match stored.cutoff with
            | Some(source, artifactUtf8Bytes) ->
                available |> Assemble.ArtifactWindow.withCutoff source artifactUtf8Bytes
            | None -> available

    let private prepareFrame env live standing =
        let catalog = env.tools.catalog
        Assemble.prepareWindow env.genesis standing catalog live.history

    let private assemble budget artifacts projection =
        match Assemble.draftPreparedWithArtifacts budget artifacts projection with
        | Error overflow -> Overflow overflow
        | Ok draft -> Fit(Assemble.finalize draft)

    let private fitCandidatesWith env live standing =
        match prepareFrame env live standing with
        | Ok projection ->
            let artifacts =
                compatibleArtifacts env env.model.binding env.tools.catalog env.admissionCapacity projection

            Assemble.fitsAppendedWithArtifacts env.admissionCapacity artifacts projection
        | Error _ -> fun _ -> false

    let private fitCandidates env live =
        fitCandidatesWith env live (env.standing ())

    let private validateResponse frame response =
        let offered =
            frame.catalog.tools
            |> List.map (fun definition -> definition.tool, definition.contract)
            |> Map.ofList

        let rec resolve resolved parts =
            match parts with
            | [] -> Ok(List.rev resolved)
            | ModelContent(Text "") :: rest -> resolve resolved rest
            | ModelContent content :: rest -> resolve (ReplyPart.Content content :: resolved) rest
            | ModelToolCall request :: rest ->
                let (ToolArgs raw) = request.args

                match MachineJson.parseObject "tool arguments" raw with
                | Error reason -> Error(sprintf "model supplied invalid arguments for tool %A: %s" request.tool reason)
                | Ok _ ->
                    match Map.tryFind request.tool offered with
                    | Some contract -> resolve (ReplyPart.ToolCall(contract, request.args) :: resolved) rest
                    | None -> Error(sprintf "model called an unpresented tool: %A" request.tool)

        resolve [] response.parts

    let private openModelAttempt
        (env: LoopEnv)
        (binding: ModelBinding)
        (admissionCapacity: FrameBudget)
        (frame: ModelFrame)
        : ModelAttempt =
        let toolActivation = env.tools.activation

        if binding.authorityRevision <> env.providerAuthorityRevision then
            failwith "model binding does not match current provider authority"

        if toolActivation.authorityRevision <> env.toolAuthorityRevision then
            failwith "tool activation does not match current tool authority"

        if toolActivation.catalogRevision <> frame.catalog.revision then
            failwith "tool activation does not match the presented catalog"

        let attempt: ModelAttempt =
            { id = Guid.NewGuid().ToString "N"
              basedOn = frame.basedOn
              frameDigest = frame.frameDigest
              binding = binding
              toolActivation = toolActivation
              admissionCapacityUnits = admissionCapacity.units
              progress = ModelAttemptProgress.Open }

        Store.openModelAttempt env.storeDir attempt
        attempt

    let private callModel (env: LoopEnv) (live: LoopState) =
        task {
            let binding = env.model.binding
            let admissionCapacity = env.admissionCapacity

            let preferredCapacity =
                let proposed = env.preferredCapacity ()

                { units = min (max 0 proposed.units) (max 0 admissionCapacity.units) }

            let standing = env.standing ()

            let prepared =
                match prepareFrame env live standing with
                | Error overflow -> Error overflow
                | Ok projection ->
                    let tryBudget budget =
                        let artifacts = compatibleArtifacts env binding env.tools.catalog budget projection

                        match assemble budget artifacts projection with
                        | Overflow overflow -> Error overflow
                        | Fit frame -> Ok(projection, artifacts, frame)

                    match tryBudget preferredCapacity with
                    | Ok fit -> Ok fit
                    | Error _ when preferredCapacity <> admissionCapacity -> tryBudget admissionCapacity
                    | Error overflow -> Error overflow

            match prepared with
            | Error overflow ->
                do! env.output.notify (FrameOverflowed overflow)

                return
                    { live with
                        block = OperationalBlock.ModelPaused }
            | Ok(projection, artifacts, frame) ->
                let attempt = openModelAttempt env binding admissionCapacity frame

                let! committed =
                    task {
                        try
                            use cancellation = new CancellationTokenSource()
                            cancellation.CancelAfter env.modelTimeout

                            let! raw = (env.model.respond frame cancellation.Token).WaitAsync env.modelTimeout

                            try
                                env.observeUsage frame raw.usage
                            with _ ->
                                ()

                            match raw.termination with
                            | ModelTermination.Complete -> ()
                            | ModelTermination.OutputLimit ->
                                raise (InvalidOperationException "model response reached its output limit")

                            let rawReplyParts =
                                match validateResponse frame raw with
                                | Ok parts -> parts
                                | Error error -> raise (InvalidOperationException error)

                            requireDecision
                                "model response cannot close within the remaining semantic sequence space"
                                live.semanticState
                                (Reply rawReplyParts)
                            |> ignore

                            let replySequence = SemanticSeq(sequenceValue live.semanticState.head + 1L)

                            let fitsReply candidate =
                                match validateResponse frame candidate with
                                | Error _ -> false
                                | Ok parts when Decide.decide live.semanticState (Reply parts) |> Option.isSome ->
                                    let placeholders =
                                        ReplyPart.calls replySequence parts
                                        |> List.map (fun call -> ToolResolved(call.id, env.outcomeReservation))

                                    let candidateArtifacts =
                                        match candidate.artifact with
                                        | Some artifact ->
                                            artifacts |> Assemble.ArtifactWindow.add replySequence artifact
                                        | None -> artifacts

                                    Assemble.fitsAppendedWithArtifacts
                                        admissionCapacity
                                        candidateArtifacts
                                        projection
                                        (Reply parts :: placeholders)
                                | Ok _ -> false

                            let! admitted = env.admitResponse fitsReply raw

                            let raw =
                                admitted
                                |> Option.defaultWith (fun () ->
                                    raise (
                                        InvalidOperationException "model response cannot fit its minimal lossless view"
                                    ))

                            let replyParts =
                                match validateResponse frame raw with
                                | Ok parts -> parts
                                | Error error -> raise (InvalidOperationException error)

                            let event = Reply replyParts

                            let state' =
                                requireDecision "model reply is no longer admissible" live.semanticState event

                            Store.acceptModelReply
                                env.storeDir
                                attempt.id
                                (timestamp env)
                                replyParts
                                state'
                                raw.artifact
                            |> ignore

                            return Ok(advanceSemantic event state' live)
                        with error ->
                            Store.failModelAttempt env.storeDir attempt.id (errorText error)
                            do! env.output.notify (ModelUnavailable(errorText error))

                            return
                                Error
                                    { live with
                                        block = OperationalBlock.ModelPaused }
                    }

                match committed with
                | Error paused -> return paused
                | Ok live' ->
                    // Reply delivery is downstream of the accepted semantic transaction. If it fails, its durable cursor stays
                    // pending for restart; an accepted model attempt must never be rewritten as a model failure.
                    do! deliverPending env
                    return live'
        }

    let private outcomeFits responseReservation outcomeReservation fitsCandidate live callId outcome =
        let remaining =
            match live.semanticState.phase with
            | ToolsDue(current, rest) when current.id = callId -> rest
            | _ -> []

        let placeholders =
            remaining
            |> List.map (fun pending -> ToolResolved(pending.id, outcomeReservation))

        let terminalBatch = ToolResolved(callId, outcome) :: placeholders
        let closingReply = Reply [ ReplyPart.Content responseReservation ]

        // Both frontiers must fit. A later call-free reply is a new elidable group, so checking only that future
        // frontier could hide an oversized reply/result group that the immediately due model must still observe.
        fitsCandidate terminalBatch && fitsCandidate (terminalBatch @ [ closingReply ])

    let private admitOutcomeWith env live callId standing outcome =
        task {
            let fitsCandidate = fitCandidatesWith env live standing

            match!
                env.admitOutcome
                    (outcomeFits env.responseReservation env.outcomeReservation fitsCandidate live callId)
                    outcome
            with
            | Some admitted -> return admitted
            | None -> return raise (InvalidOperationException "tool result cannot fit its minimal lossless view")
        }

    let private admitOutcome env live callId outcome =
        admitOutcomeWith env live callId (env.standing ()) outcome

    let private tryAdmitProjectedOutcome env live pending outcome =
        task {
            try
                let! prospectiveStanding = env.outcomeProjection.previewStanding pending outcome

                try
                    let! admitted =
                        admitOutcomeWith
                            env
                            live
                            pending.id
                            (prospectiveStanding |> Option.defaultWith env.standing)
                            outcome

                    return Ok admitted
                with error ->
                    return Error(prospectiveStanding, error)
            with error ->
                return Error(None, error)
        }

    let private admitImmediateOutcome env live pending stage outcome =
        task {
            match! tryAdmitProjectedOutcome env live pending outcome with
            | Ok admitted -> return admitted
            | Error(Some _, error) ->
                return!
                    admitOutcome env live pending.id (ToolOutcome.refused "derived_effect_refused" (errorText error))
            | Error(None, error) ->
                return! admitOutcome env live pending.id (uncertainty stage "effect_result_invalid" (errorText error))
        }

    let private admitEffectOutcome env live pending stage outcome =
        task {
            match! tryAdmitProjectedOutcome env live pending outcome with
            | Ok admitted -> return admitted
            | Error(_, error) ->
                return! admitOutcome env live pending.id (uncertainty stage "effect_result_invalid" (errorText error))
        }

    let private admitEffectObservation env live pending stage observation =
        task {
            let! outcome = admitEffectOutcome env live pending stage (EffectObservation.outcome observation)

            match observation, outcome with
            | ProvenStopped _, admitted -> return ProvenStopped admitted
            | MayStillRun _, Returned returned -> return MayStillRun(DispatchedEffectOutcome.Returned returned)
            | MayStillRun _, Uncertain uncertainty -> return MayStillRun(DispatchedEffectOutcome.Uncertain uncertainty)
            | MayStillRun _, Refused refusal ->
                return
                    invalidOp (
                        "effect outcome admission changed a dispatched observation to refusal: "
                        + ToolOutcome.refusalText refusal
                    )
        }

    let private preOpenRefusal env live callId code detail =
        task {
            let! outcome = admitOutcome env live callId (Refused { code = code; detail = detail })
            let event = ToolResolved(callId, outcome)

            let state' =
                requireDecision "tool refusal is no longer admissible" live.semanticState event

            Store.commitToolOutcomeWithoutEffect env.storeDir (timestamp env) event state'
            |> ignore

            return advanceSemantic event state' live
        }

    let private commitInitialEffectObservation
        (env: LoopEnv)
        (live: LoopState)
        (attempt: EffectAttempt)
        (stage: EffectAttemptStage)
        (observation: EffectObservation)
        =
        task {
            match attempt.progress with
            | EffectAttemptProgress.Open -> ()
            | EffectAttemptProgress.Barrier _
            | EffectAttemptProgress.Closed _ ->
                invalidOp "an effect observation cannot replace a committed semantic outcome"

            let pending = attempt.call

            let! observation = admitEffectObservation env live pending stage observation
            let outcome = EffectObservation.outcome observation
            let event = ToolResolved(attempt.call.id, outcome)

            let state' =
                requireDecision "recovered tool outcome is no longer admissible" live.semanticState event

            let committedAt = timestamp env

            Store.completeEffect env.storeDir committedAt attempt.call.id observation state'
            |> ignore

            do! env.outcomeProjection.apply committedAt pending outcome

            return
                { advanceSemantic event state' live with
                    block =
                        if EffectObservation.retainsBarrier observation then
                            OperationalBlock.EffectBlocked attempt.call.id
                        else
                            OperationalBlock.Ready }
        }

    let private effectfulBinding env (attempt: EffectAttempt) =
        if env.tools.activation <> attempt.activation then
            Error "the recorded tool activation is no longer active"
        else
            match ToolRuntime.resolve attempt.call.contract env.tools with
            | Some(Effectful binding) when binding.implementationDigest = attempt.implementationDigest -> Ok binding
            | Some(Effectful _) -> Error "the recorded effect implementation is not active"
            | Some(Immediate _) -> Error "the recorded effect is now bound as an immediate tool"
            | None -> Error "the recorded effect implementation is unavailable"

    let private reconcile env (live: LoopState) (attempt: EffectAttempt) =
        task {
            let! reconciliation =
                match effectfulBinding env attempt with
                | Error detail -> Task.FromResult(StillUnknown detail)
                | Ok binding ->
                    task {
                        try
                            return! (binding.reconcile attempt).WaitAsync env.reconcileTimeout
                        with error ->
                            return StillUnknown(errorText error)
                    }

            match reconciliation, attempt.progress with
            | StillUnknown detail, (EffectAttemptProgress.Open | EffectAttemptProgress.Barrier _) ->
                do! env.output.notify (EffectBlocked(attempt.call.id, detail))

                return
                    { live with
                        block = OperationalBlock.EffectBlocked attempt.call.id }
            | OutcomeRecovered observation, EffectAttemptProgress.Open ->
                return! commitInitialEffectObservation env live attempt Cleanup observation
            | OutcomeRecovered _, EffectAttemptProgress.Barrier _ ->
                do!
                    env.output.notify (
                        EffectBlocked(
                            attempt.call.id,
                            "a retained quiescence barrier requires stop evidence, not another semantic outcome"
                        )
                    )

                return
                    { live with
                        block = OperationalBlock.EffectBlocked attempt.call.id }
            | InvocationStopped, EffectAttemptProgress.Barrier _ ->
                Store.clearEffectBarrier env.storeDir attempt.call.id

                return
                    { live with
                        block = OperationalBlock.Ready }
            | InvocationStopped, EffectAttemptProgress.Open ->
                // Stop proof clears world-order ambiguity; lack of a recoverable result remains semantic uncertainty.
                // Keeping the attempt open here would incorrectly conflate those independent facts and deadlock cadence.
                return!
                    commitInitialEffectObservation
                        env
                        live
                        attempt
                        Cleanup
                        (ProvenStopped(
                            uncertainty
                                Cleanup
                                "effect_outcome_unavailable"
                                "reconciliation proved the invocation stopped but could not recover its result"
                        ))
            | _, EffectAttemptProgress.Closed _ ->
                return invalidOp "a closed effect attempt cannot require reconciliation"
        }

    let private attemptMatches (call: ToolCall) (attempt: EffectAttempt) = attempt.call = call

    let private invokeImmediate (env: LoopEnv) (live: LoopState) (call: ToolCall) (binding: ImmediateToolBinding) =
        task {
            let! rawOutcome =
                task {
                    try
                        return! binding.invoke call.args
                    with error ->
                        return ToolOutcome.refused "immediate_tool_failed" (errorText error)
                }

            let! outcome = admitImmediateOutcome env live call ResponseReceived rawOutcome
            let event = ToolResolved(call.id, outcome)

            let state' =
                requireDecision "tool outcome is no longer admissible" live.semanticState event

            let committedAt = timestamp env

            Store.commitToolOutcomeWithoutEffect env.storeDir committedAt event state'
            |> ignore

            do! env.outcomeProjection.apply committedAt call outcome

            return advanceSemantic event state' live
        }

    let private invokeEffectful
        (env: LoopEnv)
        (live: LoopState)
        (call: ToolCall)
        (binding: EffectfulToolBinding)
        (activation: ToolActivation)
        =
        task {
            let prepared =
                try
                    binding.preflight call.args
                with error ->
                    Error
                        { code = "effect_preflight_failed"
                          detail = "effect preflight failed before dispatch: " + errorText error }

            match prepared with
            | Error refusal -> return! preOpenRefusal env live call.id refusal.code refusal.detail
            | Ok invoke ->
                let attempt =
                    { call = call
                      implementationDigest = binding.implementationDigest
                      activation = activation
                      progress = EffectAttemptProgress.Open }

                match Store.openEffectAttempt env.storeDir attempt with
                | EffectAttemptExists existing -> return! reconcile env live existing
                | EffectBindingChanged(expected, actual) ->
                    return!
                        preOpenRefusal
                            env
                            live
                            call.id
                            "binding_changed"
                            (sprintf "the recorded implementation %A is not the current binding %A" expected actual)
                | EffectAttemptOpened ->
                    let! observation =
                        task {
                            try
                                return! invoke attempt
                            with error ->
                                return
                                    MayStillRun(
                                        DispatchedEffectOutcome.Uncertain
                                            { stage = Dispatched
                                              code = "effect_result_unavailable"
                                              detail = errorText error
                                              evidence = None }
                                    )
                        }

                    return! commitInitialEffectObservation env live attempt ResponseReceived observation
        }

    let private invoke env live (call: ToolCall) binding =
        task {
            let expectedActivation = Store.readCallActivation env.storeDir call.id
            let currentActivation = env.tools.activation

            if currentActivation <> expectedActivation then
                let code, detail =
                    if currentActivation.authorityRevision <> expectedActivation.authorityRevision then
                        "authority_changed", "tool authority changed after the call was accepted"
                    else
                        "binding_changed", "tool bindings changed after the call was accepted"

                return! preOpenRefusal env live call.id code detail
            else
                match binding with
                | Immediate immediate -> return! invokeImmediate env live call immediate
                | Effectful effectful -> return! invokeEffectful env live call effectful expectedActivation
        }

    let private executeNext (env: LoopEnv) (live: LoopState) =
        task {
            let isBlocking (attempt: EffectAttempt) =
                match attempt.progress with
                | EffectAttemptProgress.Open
                | EffectAttemptProgress.Barrier _ -> true
                | EffectAttemptProgress.Closed _ -> false

            match Decide.nextToolCall live.semanticState with
            | None -> return live
            | Some call ->
                match Store.tryReadEffectAttempt env.storeDir call.id with
                | Some attempt when attemptMatches call attempt && isBlocking attempt ->
                    return! reconcile env live attempt
                | Some attempt when isBlocking attempt ->
                    return
                        raise (
                            InvalidOperationException(
                                sprintf
                                    "blocking effect attempt %A does not match its pending semantic call"
                                    attempt.call.id
                            )
                        )
                | Some _ ->
                    return
                        raise (
                            InvalidOperationException(
                                sprintf "pending semantic call %A already has a terminal attempt" call.id
                            )
                        )
                | None ->
                    match ToolRuntime.resolve call.contract env.tools with
                    | None ->
                        return!
                            preOpenRefusal
                                env
                                live
                                call.id
                                "binding_unavailable"
                                "the accepted tool contract has no current implementation binding"
                    | Some binding when ToolBinding.contract binding <> call.contract ->
                        return!
                            preOpenRefusal
                                env
                                live
                                call.id
                                "binding_mismatch"
                                "the implementation binding does not match the accepted tool contract"
                    | Some binding -> return! invoke env live call binding
        }

    let private drain env beforeModel live =
        let rec advance steps live =
            task {
                let head = sequenceValue live.semanticState.head

                if head < 0L || (head = Int64.MaxValue && live.semanticState.phase <> Rest) then
                    return raise (InvalidOperationException "semantic sequence space is exhausted or corrupt")
                elif live.block <> OperationalBlock.Ready then
                    return report env live
                else
                    match live.semanticState.phase with
                    | Rest -> return report env live
                    | _ when steps >= env.maxCadenceSteps ->
                        do! env.output.notify (CadenceLimitReached env.maxCadenceSteps)

                        return
                            report
                                env
                                { live with
                                    block = OperationalBlock.CadenceLimited env.maxCadenceSteps }
                    | ToolsDue _ ->
                        let! next = executeNext env (report env live)
                        return! advance (steps + 1) next
                    | ModelDue ->
                        let! prepared = beforeModel live
                        let! next = callModel env (report env prepared)
                        return! advance (steps + 1) next
            }

        if env.maxCadenceSteps <= 0 then
            invalidArg "env.maxCadenceSteps" "cadence limit must be positive"

        advance 0 live

    let private inputAdmissionAvailable env live =
        match live.block with
        | OperationalBlock.Ready
        | OperationalBlock.ModelPaused -> Store.inputAdmissionAvailable env.storeDir
        | _ -> false

    let private acceptInput env live (input: AttributedInput) =
        match AttributedInput.validate input with
        | Error reason ->
            task {
                do! env.output.notify (InputRefused reason)
                return live
            }
        | Ok() ->
            task {
                match Store.checkInput env.storeDir input with
                | Some(ExistingDuplicate _) -> return live
                | Some ExistingConflict ->
                    do! env.output.notify (InputRefused "principal/inputId was reused with different content")
                    return live
                | None when not (inputAdmissionAvailable env live) ->
                    do! env.output.notify (InputRefused "input admission requires a clean semantic frontier")
                    return live
                | None ->
                    match Decide.decide live.semanticState (Input(input.principal, [])) with
                    | None ->
                        do! env.output.notify (InputRefused "input cannot be admitted in the current semantic state")

                        return live
                    | Some state' ->
                        let! admitted =
                            task {
                                try
                                    let fitsCandidate = fitCandidates env live

                                    let fits admitted =
                                        fitsCandidate [ Input(input.principal, admitted) ]

                                    match! env.admitContent fits input.content with
                                    | Some content -> return Ok content
                                    | None -> return Error "input cannot fit its minimal lossless view"
                                with error ->
                                    return Error("input admission failed: " + errorText error)
                            }

                        match admitted with
                        | Error reason ->
                            do! env.output.notify (InputRefused reason)
                            return live
                        | Ok content ->
                            match AttributedInput.admittedEvent input content with
                            | Error reason ->
                                do! env.output.notify (InputRefused reason)
                                return live
                            | Ok event ->
                                match Store.commitInput env.storeDir (timestamp env) input content state' with
                                | InputCommitted _ ->
                                    return
                                        { advanceSemantic event state' live with
                                            block = OperationalBlock.Ready }
                                | InputDuplicate _ -> return live
                                | InputConflict ->
                                    do!
                                        env.output.notify (
                                            InputRefused "principal/inputId was reused with different content"
                                        )

                                    return live
            }

    let private requireStoreGenesis env =
        match Store.readGenesis env.storeDir with
        | Some record when env.genesis = GenesisRecord.core record -> ()
        | Some _ -> invalidOp "loop genesis does not match the authoritative store genesis"
        | None -> invalidOp "loop requires authoritative store genesis"

    let private resume env (recovered: Persistence.RecoveryPlan) =
        task {
            let history =
                Store.foldSemantic
                    env.storeDir
                    (fun window record -> Assemble.HistoryWindow.append record.event window)
                    (Assemble.HistoryWindow.empty env.admissionCapacity)

            do! deliver env recovered.pendingDeliveries

            let live =
                { semanticState = recovered.state
                  history = history
                  block = OperationalBlock.Ready }

            match recovered.block with
            | Persistence.RecoveredBlock.Ready -> return live
            | Persistence.RecoveredBlock.ModelPaused ->
                return
                    { live with
                        block = OperationalBlock.ModelPaused }
            | Persistence.RecoveredBlock.EffectBlocked attempt -> return! reconcile env live attempt
        }

    let private recover env =
        requireStoreGenesis env
        let recovered = Persistence.recover env.storeDir
        Persistence.requireStore env.storeDir recovered |> resume env

    let drive env events =
        task {
            let! initial = recover env
            let mutable live = initial
            let beforeModel live = Task.FromResult live

            for event in events do
                match live.block with
                | OperationalBlock.EffectBlocked _ ->
                    invalidOp "drive cannot consume input while a tool effect remains blocked"
                | OperationalBlock.CadenceLimited _ ->
                    invalidOp "drive cannot consume another input after its cadence limit is reached"
                | OperationalBlock.Ready
                | OperationalBlock.ModelPaused -> ()

                let! accepted = acceptInput env live event
                live <- accepted
                let! drained = drain env beforeModel live
                live <- drained

            if List.isEmpty events then
                let! drained = drain env beforeModel live
                live <- drained

            return report env live
        }

    let private dueWake env live =
        task {
            let now = timestamp env

            match Store.readWakes env.storeDir |> List.tryFind (fun (Instant wake) -> wake <= now) with
            | Some instant ->
                let input = WakeInput.create instant
                let! accepted = acceptInput env live input

                match Store.checkInput env.storeDir input with
                | Some(ExistingDuplicate _) ->
                    Store.disarmWake env.storeDir instant
                    return Some accepted
                | Some ExistingConflict
                | None ->
                    return
                        invalidOp "scheduled wake input was not admitted; the wake remains armed for explicit recovery"
            | None -> return None
        }

    // A durable wake is an absolute Int64 instant; an OS timer is only a bounded polling mechanism. Chunking also
    // rechecks wall-clock changes without narrowing the semantic wake range to TimeSpan or Task.Delay limits.
    let private maximumWakeWaitMilliseconds =
        int64 (TimeSpan.FromDays 1.0).TotalMilliseconds

    let private wakeDelay now wake =
        let milliseconds =
            if wake <= now then
                0L
            elif
                now <= Int64.MaxValue - maximumWakeWaitMilliseconds
                && wake > now + maximumWakeWaitMilliseconds
            then
                maximumWakeWaitMilliseconds
            else
                wake - now

        TimeSpan.FromMilliseconds(float milliseconds)

    let private nextWakeDelay env =
        let now = timestamp env

        Store.readWakes env.storeDir
        |> List.tryHead
        |> Option.map (fun (Instant wake) -> wakeDelay now wake)

    let private acceptAvailableInputs env (inbox: ChannelReader<AttributedInput>) live =
        task {
            let! wake = dueWake env live
            let mutable handledAny = Option.isSome wake
            let mutable current = Option.defaultValue live wake
            // Batch only the current snapshot so newly arriving input cannot postpone physical model dispatch.
            let mutable remaining = if inbox.CanCount then inbox.Count else 1

            while remaining > 0 do
                let mutable ingress = Unchecked.defaultof<AttributedInput>

                if inbox.TryRead(&ingress) then
                    handledAny <- true
                    let! accepted = acceptInput env current ingress
                    current <- accepted
                    remaining <- remaining - 1
                else
                    remaining <- 0

            return if handledAny then Some current else None
        }

    let private runFrom env (initial: LoopState) (inbox: ChannelReader<AttributedInput>) =
        task {
            let mutable live = initial
            let mutable running = true
            let mutable inboxOpen = true

            let beforeModel live =
                task {
                    match! acceptAvailableInputs env inbox live with
                    | Some accepted -> return accepted
                    | None -> return live
                }

            while running do
                let! drained = drain env beforeModel live
                live <- drained

                match live.block with
                | OperationalBlock.EffectBlocked _
                | OperationalBlock.CadenceLimited _ -> running <- false
                | OperationalBlock.Ready
                | OperationalBlock.ModelPaused ->
                    match! acceptAvailableInputs env inbox live with
                    | Some accepted -> live <- accepted
                    | None when not inboxOpen -> running <- false
                    | None ->
                        let! readReady =
                            match nextWakeDelay env with
                            | None ->
                                task {
                                    let! ready = inbox.WaitToReadAsync().AsTask()
                                    return Some ready
                                }
                            | Some delay ->
                                task {
                                    use cancellation = new CancellationTokenSource()
                                    let waitRead = inbox.WaitToReadAsync(cancellation.Token).AsTask()
                                    let waitWake = Task.Delay(delay, cancellation.Token)
                                    let! completed = Task.WhenAny(waitRead :> Task, waitWake)
                                    cancellation.Cancel()

                                    if Object.ReferenceEquals(completed, waitRead) then
                                        let! ready = waitRead

                                        try
                                            do! waitWake
                                        with :? OperationCanceledException ->
                                            ()

                                        return Some ready
                                    else
                                        try
                                            do! (waitRead :> Task)
                                        with :? OperationCanceledException ->
                                            ()

                                        return None
                                }

                        match readReady with
                        | Some true -> ()
                        | Some false -> inboxOpen <- false
                        | None -> ()

            return live
        }

    let runRecovered env recovered inbox =
        task {
            requireStoreGenesis env
            let plan = Persistence.requireStore env.storeDir recovered
            let! initial = resume env plan
            return! runFrom env initial inbox
        }

    let run env inbox =
        task {
            let! initial = recover env
            return! runFrom env initial inbox
        }
