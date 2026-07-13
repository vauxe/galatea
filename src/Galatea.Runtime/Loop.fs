namespace Galatea.Runtime

open System
open System.Text.Json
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
      budget: unit -> FrameBudget
      genesis: Genesis
      standing: unit -> StandingMaterial
      providerAuthorityRevision: AuthorityRevision
      toolAuthorityRevision: AuthorityRevision
      modelTimeout: TimeSpan
      reconcileTimeout: TimeSpan
      admitContent: (ContentPart list -> bool) -> ContentPart list -> Task<ContentPart list option>
      admitResponse: (ModelResponse -> bool) -> ModelResponse -> Task<ModelResponse option>
      admitOutcome: (ToolOutcome -> bool) -> ToolOutcome -> Task<ToolOutcome option>
      responseReservation: ContentPart
      outcomeReservation: ToolOutcome
      outcomeProjection: ToolOutcomeProjection
      report: RuntimeStatus -> unit }

type LoopState =
    { semanticState: State
      watermark: SemanticSeq
      semanticHistoryNewestFirst: Event list
      modelPaused: bool
      blockedOnEffect: ToolCallId option }

module Loop =

    let private sequenceValue (SemanticSeq sequence) = sequence

    let private timestamp env =
        let (Instant milliseconds) = env.clock.now ()
        milliseconds

    let private status live =
        let inFlightCommands, openToolCalls, idle =
            match live.semanticState.phase with
            | Rest -> 0, 0, true
            | ModelDue -> 1, 0, false
            | ToolsDue(_, remaining) -> remaining.Length + 1, remaining.Length + 1, false

        { inFlightCommands = inFlightCommands
          openToolCalls = openToolCalls
          watermark = live.watermark
          idle = idle
          modelPaused = live.modelPaused
          blockedOnEffect = live.blockedOnEffect }

    let private report env live =
        env.report (status live)
        live

    let private advanceSemantic event semanticState watermark live =
        { live with
            semanticState = semanticState
            watermark = watermark
            semanticHistoryNewestFirst = event :: live.semanticHistoryNewestFirst }

    let private errorText (error: exn) =
        match error with
        | :? TimeoutException
        | :? OperationCanceledException -> "timeout"
        | _ -> error.Message

    let private uncertainty stage code detail =
        Uncertain
            { stage = stage
              code = code
              detail = detail
              evidence = None }

    let private deliverPending env =
        task {
            for delivery in Store.pendingDeliveries env.storeDir do
                do! env.output.deliver delivery.sequence delivery.text
                Store.markDelivered env.storeDir delivery.sequence
        }

    let private compatibleArtifacts env catalog (prompt: Prompt) =
        let binding = env.model.binding ()

        let visibleArtifacts =
            match prompt.recent |> List.choose _.source with
            | [] -> []
            | sources -> Store.readProviderArtifactsFrom env.storeDir (List.min sources)

        visibleArtifacts
        |> List.choose (fun artifact ->
            if
                artifact.model = binding.identity
                && artifact.provider = binding.provider
                && artifact.endpoint = binding.endpoint
                && artifact.credentialPrincipal = binding.credentialPrincipal
                && artifact.authorityRevision = env.providerAuthorityRevision
                && artifact.catalogRevision = catalog.revision
            then
                Some(artifact.replySeq, artifact.artifact)
            else
                None)
        |> Map.ofList

    let private assemble env live =
        let catalog = env.tools.catalog
        let events = List.rev live.semanticHistoryNewestFirst

        match Assemble.assemble (env.budget ()) env.genesis (env.standing ()) catalog events with
        | Overflow overflow -> Overflow overflow
        | Fit prompt -> Fit(Assemble.withArtifacts (env.budget ()) (compatibleArtifacts env catalog prompt) prompt)

    let private fitCandidatesWith env live standing =
        let catalog = env.tools.catalog
        let events = List.rev live.semanticHistoryNewestFirst

        let budget = env.budget ()

        fun extra ->
            match Assemble.assemble budget env.genesis standing catalog (events @ extra) with
            | Fit _ -> true
            | Overflow _ -> false

    let private fitCandidates env live =
        fitCandidatesWith env live (env.standing ())

    let private validateResponse prompt response =
        let offered =
            prompt.catalog.tools
            |> List.map (fun definition -> definition.tool, definition.contract)
            |> Map.ofList

        let rec resolve resolved parts =
            match parts with
            | [] -> Ok(List.rev resolved)
            | ModelContent(Text "") :: rest -> resolve resolved rest
            | ModelContent content :: rest -> resolve (ReplyPart.Content content :: resolved) rest
            | ModelToolCall request :: rest ->
                let validArguments =
                    let (ToolArgs raw) = request.args

                    try
                        use document = JsonDocument.Parse raw
                        document.RootElement.ValueKind = JsonValueKind.Object
                    with
                    | :? JsonException
                    | :? ArgumentNullException -> false

                if not validArguments then
                    Error(sprintf "model supplied non-object JSON arguments for tool: %A" request.tool)
                else
                    match Map.tryFind request.tool offered with
                    | Some contract -> resolve (ReplyPart.ToolCall(contract, request.args) :: resolved) rest
                    | None -> Error(sprintf "model called an unpresented tool: %A" request.tool)

        resolve [] response.parts

    let private openModelAttempt (env: LoopEnv) (prompt: Prompt) : ModelAttempt =
        let binding = env.model.binding ()
        let toolActivation = env.tools.activation

        if binding.authorityRevision <> env.providerAuthorityRevision then
            failwith "model binding does not match current provider authority"

        if toolActivation.authorityRevision <> env.toolAuthorityRevision then
            failwith "tool activation does not match current tool authority"

        if toolActivation.catalogRevision <> prompt.catalog.revision then
            failwith "tool activation does not match the presented catalog"

        let attempt: ModelAttempt =
            { id = Guid.NewGuid().ToString "N"
              basedOn = prompt.basedOn
              frameDigest = prompt.frameDigest
              model = binding.identity
              provider = binding.provider
              endpoint = binding.endpoint
              credentialPrincipal = binding.credentialPrincipal
              authorityRevision = binding.authorityRevision
              catalogRevision = prompt.catalog.revision
              toolAuthorityRevision = toolActivation.authorityRevision
              bindingSetDigest = toolActivation.bindingSetDigest
              budgetChars = (env.budget ()).chars
              status = ModelOpen
              error = None
              replySeq = None }

        Store.openModelAttempt env.storeDir attempt
        attempt

    let private callModel (env: LoopEnv) (live: LoopState) =
        task {
            match assemble env live with
            | Overflow overflow ->
                do! env.output.notify (FrameOverflowed overflow)
                return { live with modelPaused = true }
            | Fit prompt ->
                let attempt = openModelAttempt env prompt

                let! committed =
                    task {
                        try
                            use cancellation = new CancellationTokenSource()
                            cancellation.CancelAfter env.modelTimeout

                            let! raw = (env.model.respond prompt cancellation.Token).WaitAsync env.modelTimeout

                            match raw.termination with
                            | ModelTermination.Complete -> ()
                            | ModelTermination.OutputLimit ->
                                raise (InvalidOperationException "model response reached its output limit")

                            let replySequence = SemanticSeq(sequenceValue live.semanticState.head + 1L)

                            let fitsCandidate = fitCandidates env live

                            let fitsReply candidate =
                                match validateResponse prompt candidate with
                                | Error _ -> false
                                | Ok parts ->
                                    let placeholders =
                                        ReplyPart.calls replySequence parts
                                        |> List.map (fun (callId, _, _) -> ToolResolved(callId, env.outcomeReservation))

                                    fitsCandidate (Reply parts :: placeholders)

                            let! admitted = env.admitResponse fitsReply raw

                            let raw =
                                admitted
                                |> Option.defaultWith (fun () ->
                                    raise (
                                        InvalidOperationException "model response cannot fit its minimal lossless view"
                                    ))

                            let replyParts =
                                match validateResponse prompt raw with
                                | Ok parts -> parts
                                | Error error -> raise (InvalidOperationException error)

                            let event = Reply replyParts
                            let state', _ = Decide.decide live.semanticState event

                            if state' = live.semanticState then
                                raise (InvalidOperationException "model reply is no longer admissible")

                            let watermark =
                                Store.acceptModelReply
                                    env.storeDir
                                    attempt.id
                                    (timestamp env)
                                    replyParts
                                    state'
                                    raw.artifact

                            return Ok(advanceSemantic event state' watermark live)
                        with error ->
                            Store.failModelAttempt env.storeDir attempt.id (errorText error)
                            do! env.output.notify (ModelUnavailable(errorText error))
                            return Error { live with modelPaused = true }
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

    let private admitToolOutcome env live invocation stage outcome =
        task {
            try
                let! prospectiveStanding = env.outcomeProjection.previewStanding invocation outcome

                try
                    return!
                        admitOutcomeWith
                            env
                            live
                            invocation.callId
                            (prospectiveStanding |> Option.defaultWith env.standing)
                            outcome
                with error ->
                    match prospectiveStanding with
                    | Some _ ->
                        return!
                            admitOutcome
                                env
                                live
                                invocation.callId
                                (ToolOutcome.refused "derived_effect_refused" (errorText error))
                    | None ->
                        return!
                            admitOutcome
                                env
                                live
                                invocation.callId
                                (uncertainty stage "effect_result_invalid" (errorText error))
            with error ->
                return!
                    admitOutcome
                        env
                        live
                        invocation.callId
                        (uncertainty stage "effect_result_invalid" (errorText error))
        }

    let private preOpenRefusal env live callId code detail =
        task {
            let! outcome = admitOutcome env live callId (Refused { code = code; detail = detail })
            let event = ToolResolved(callId, outcome)
            let state', _ = Decide.decide live.semanticState event

            let watermark =
                Store.commitToolOutcomeWithoutEffect env.storeDir (timestamp env) event state'

            return advanceSemantic event state' watermark live
        }

    let private invocationOf callId contract args : ToolInvocation =
        { callId = callId
          contract = contract
          args = args }

    let private invocationOfAttempt (attempt: EffectAttempt) =
        invocationOf attempt.callId attempt.contract attempt.args

    let private honestEffectObservation stage observation =
        match observation.outcome, observation.quiescence with
        | Refused refusal, MayStillRun ->
            { outcome =
                uncertainty
                    stage
                    "invalid_effect_observation"
                    ("the adapter reported refusal without proving that its invocation stopped: "
                     + ToolOutcome.refusalText refusal)
              quiescence = MayStillRun }
        | _ -> observation

    let private commitInitialEffectObservation
        (env: LoopEnv)
        (live: LoopState)
        (attempt: EffectAttempt)
        (stage: EffectAttemptStage)
        (observation: EffectObservation)
        =
        task {
            if attempt.outcome.IsSome then
                invalidOp "an effect observation cannot replace a committed semantic outcome"

            let observation = honestEffectObservation stage observation
            let invocation = invocationOfAttempt attempt
            let! outcome = admitToolOutcome env live invocation stage observation.outcome
            let event = ToolResolved(attempt.callId, outcome)
            let state', _ = Decide.decide live.semanticState event
            let committedAt = timestamp env

            let watermark =
                Store.completeEffect env.storeDir committedAt attempt.callId outcome observation.quiescence state'

            do! env.outcomeProjection.apply committedAt invocation outcome

            return
                { advanceSemantic event state' watermark live with
                    blockedOnEffect =
                        match observation.quiescence with
                        | ProvenStopped -> None
                        | MayStillRun -> Some attempt.callId }
        }

    let private effectfulBinding env (attempt: EffectAttempt) =
        let recordedActivation =
            { catalogRevision = attempt.catalogRevision
              authorityRevision = attempt.authorityRevision
              bindingSetDigest = attempt.bindingSetDigest }

        if env.tools.activation <> recordedActivation then
            Error "the recorded tool activation is no longer active"
        else
            match ToolRuntime.resolve attempt.contract env.tools with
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

            match reconciliation with
            | StillUnknown detail ->
                do! env.output.notify (EffectBlocked(attempt.callId, detail))

                return
                    { live with
                        blockedOnEffect = Some attempt.callId }
            | OutcomeRecovered observation when attempt.outcome.IsNone ->
                return! commitInitialEffectObservation env live attempt Cleanup observation
            | OutcomeRecovered _ ->
                do!
                    env.output.notify (
                        EffectBlocked(
                            attempt.callId,
                            "a retained quiescence barrier requires stop evidence, not another semantic outcome"
                        )
                    )

                return
                    { live with
                        blockedOnEffect = Some attempt.callId }
            | InvocationStopped when attempt.outcome.IsSome ->
                Store.clearEffectBarrier env.storeDir attempt.callId
                return { live with blockedOnEffect = None }
            | InvocationStopped ->
                // Stop proof clears world-order ambiguity; lack of a recoverable result remains semantic uncertainty.
                // Keeping the attempt open here would incorrectly conflate those independent facts and deadlock cadence.
                return!
                    commitInitialEffectObservation
                        env
                        live
                        attempt
                        Cleanup
                        { outcome =
                            uncertainty
                                Cleanup
                                "effect_outcome_unavailable"
                                "reconciliation proved the invocation stopped but could not recover its result"
                          quiescence = ProvenStopped }
        }

    let private attemptMatches callId contract args (attempt: EffectAttempt) =
        attempt.callId = callId && attempt.contract = contract && attempt.args = args

    let private invokeImmediate
        (env: LoopEnv)
        (live: LoopState)
        (callId: ToolCallId)
        (contract: ToolContractRef)
        (args: ToolArgs)
        (binding: ImmediateToolBinding)
        =
        task {
            let! rawOutcome =
                task {
                    try
                        return! binding.invoke args
                    with error ->
                        return ToolOutcome.refused "immediate_tool_failed" (errorText error)
                }

            let invocation = invocationOf callId contract args
            let! outcome = admitToolOutcome env live invocation ResponseReceived rawOutcome
            let event = ToolResolved(callId, outcome)
            let state', _ = Decide.decide live.semanticState event
            let committedAt = timestamp env

            let watermark =
                Store.commitToolOutcomeWithoutEffect env.storeDir committedAt event state'

            do! env.outcomeProjection.apply committedAt invocation outcome

            return advanceSemantic event state' watermark live
        }

    let private invokeEffectful
        (env: LoopEnv)
        (live: LoopState)
        (callId: ToolCallId)
        (contract: ToolContractRef)
        (args: ToolArgs)
        (binding: EffectfulToolBinding)
        (activation: ToolActivation)
        =
        task {
            let prepared =
                try
                    binding.preflight args
                with error ->
                    Error
                        { code = "effect_preflight_failed"
                          detail = "effect preflight failed before dispatch: " + errorText error }

            match prepared with
            | Error refusal -> return! preOpenRefusal env live callId refusal.code refusal.detail
            | Ok invoke ->
                let attempt =
                    { callId = callId
                      contract = contract
                      args = args
                      implementationDigest = binding.implementationDigest
                      authorityRevision = activation.authorityRevision
                      catalogRevision = activation.catalogRevision
                      bindingSetDigest = activation.bindingSetDigest
                      outcome = None
                      quiescence = MayStillRun }

                match Store.openEffectAttempt env.storeDir attempt with
                | EffectAttemptExists existing -> return! reconcile env live existing
                | EffectBindingChanged(expected, actual) ->
                    return!
                        preOpenRefusal
                            env
                            live
                            callId
                            "binding_changed"
                            (sprintf "the recorded implementation %A is not the current binding %A" expected actual)
                | EffectAttemptOpened ->
                    let! observation =
                        task {
                            try
                                return! invoke attempt
                            with error ->
                                return
                                    ({ outcome = uncertainty Dispatched "effect_result_unavailable" (errorText error)
                                       quiescence = MayStillRun }
                                    : EffectObservation)
                        }

                    return! commitInitialEffectObservation env live attempt ResponseReceived observation
        }

    let private invoke env live callId contract args binding =
        task {
            let expectedActivation = Store.readCallActivation env.storeDir callId
            let currentActivation = env.tools.activation

            if currentActivation <> expectedActivation then
                let code, detail =
                    if currentActivation.authorityRevision <> expectedActivation.authorityRevision then
                        "authority_changed", "tool authority changed after the call was accepted"
                    else
                        "binding_changed", "tool bindings changed after the call was accepted"

                return! preOpenRefusal env live callId code detail
            else
                match binding with
                | Immediate immediate -> return! invokeImmediate env live callId contract args immediate
                | Effectful effectful ->
                    return! invokeEffectful env live callId contract args effectful expectedActivation
        }

    let private executeNext (env: LoopEnv) (live: LoopState) =
        task {
            match Decide.nextCommand live.semanticState with
            | None -> return live
            | Some(CallTool(callId, contract, args)) ->
                match Store.tryReadEffectAttempt env.storeDir callId with
                | Some attempt when
                    attemptMatches callId contract args attempt
                    && (attempt.outcome.IsNone || attempt.quiescence = MayStillRun)
                    ->
                    return! reconcile env live attempt
                | Some attempt when attempt.outcome.IsNone || attempt.quiescence = MayStillRun ->
                    return
                        raise (
                            InvalidOperationException(
                                sprintf
                                    "blocking effect attempt %A does not match its pending semantic call"
                                    attempt.callId
                            )
                        )
                | Some _ ->
                    return
                        raise (
                            InvalidOperationException(
                                sprintf "pending semantic call %A already has a terminal attempt" callId
                            )
                        )
                | None ->
                    match ToolRuntime.resolve contract env.tools with
                    | None ->
                        return!
                            preOpenRefusal
                                env
                                live
                                callId
                                "binding_unavailable"
                                "the accepted tool contract has no current implementation binding"
                    | Some binding when ToolBinding.contract binding <> contract ->
                        return!
                            preOpenRefusal
                                env
                                live
                                callId
                                "binding_mismatch"
                                "the implementation binding does not match the accepted tool contract"
                    | Some binding -> return! invoke env live callId contract args binding
        }

    let rec private drain env live =
        task {
            if live.blockedOnEffect.IsSome then
                return report env live
            elif live.modelPaused then
                return report env live
            else
                match live.semanticState.phase with
                | ToolsDue _ ->
                    let! next = executeNext env live
                    return! drain env next
                | ModelDue ->
                    let! next = callModel env live
                    return! drain env next
                | Rest -> return report env live
        }

    let private acceptInput env live (input: AuthenticatedInput) =
        task {
            match Store.checkInput env.storeDir input with
            | Some(ExistingDuplicate _) -> return live
            | Some ExistingConflict ->
                do! env.output.notify (InputRefused "principal/inputId was reused with different content")
                return live
            | None ->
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
                    let event = Input(input.principal, content)
                    let state', _ = Decide.decide live.semanticState event

                    if state' = live.semanticState then
                        failwith "input cannot be admitted during an open tool continuation"

                    match Store.commitInput env.storeDir (timestamp env) input content state' with
                    | InputCommitted watermark ->
                        return
                            { advanceSemantic event state' watermark live with
                                modelPaused = false }
                    | InputDuplicate _ -> return live
                    | InputConflict ->
                        do! env.output.notify (InputRefused "principal/inputId was reused with different content")
                        return live
        }

    let private recoverBlockingEffects env (live: LoopState) =
        task {
            match Store.readBlockingEffectAttempts env.storeDir with
            | [] -> return live
            | [ attempt ] when attempt.outcome.IsSome && attempt.quiescence = MayStillRun ->
                return! reconcile env live attempt
            | [ attempt ] ->
                match live.semanticState.phase with
                | ToolsDue(pending, _) when attemptMatches pending.id pending.contract pending.args attempt ->
                    return! reconcile env live attempt
                | _ -> return failwithf "open effect attempt %A has no matching pending semantic call" attempt.callId
            | attempts -> return failwithf "serial runtime found %d open effect attempts" (List.length attempts)
        }

    let private recover env state watermark =
        task {
            Store.interruptOpenModelAttempts env.storeDir |> ignore

            let semanticHistoryNewestFirst =
                Store.readSemanticAfter env.storeDir (SemanticSeq 0L)
                |> List.map _.event
                |> List.rev

            let modelPaused =
                Decide.due state
                && (Store.readModelAttempts env.storeDir
                    |> List.exists (fun attempt ->
                        attempt.basedOn = state.head
                        && attempt.replySeq.IsNone
                        && (attempt.status = ModelFailed || attempt.status = ModelInterrupted)))

            do! deliverPending env

            return!
                recoverBlockingEffects
                    env
                    { semanticState = state
                      watermark = watermark
                      semanticHistoryNewestFirst = semanticHistoryNewestFirst
                      modelPaused = modelPaused
                      blockedOnEffect = None }
        }

    let drive env state watermark events =
        task {
            let! initial = recover env state watermark
            let mutable live = initial

            for event in events do
                if live.blockedOnEffect.IsNone then
                    let! accepted = acceptInput env live event
                    live <- accepted
                    let! drained = drain env live
                    live <- drained

            if List.isEmpty events then
                let! drained = drain env live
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

    let private nextWakeDelay env =
        let now = timestamp env

        Store.readWakes env.storeDir
        |> List.tryHead
        |> Option.map (fun (Instant wake) -> Task.Delay(TimeSpan.FromMilliseconds(float (max 0L (wake - now)))))

    let run env (inbox: ChannelReader<AuthenticatedInput>) state watermark =
        task {
            let! initial = recover env state watermark
            let mutable live = initial
            let mutable running = true
            let mutable inboxOpen = true

            while running do
                let! drained = drain env live
                live <- drained

                if live.blockedOnEffect.IsSome then
                    running <- false
                else
                    match! dueWake env live with
                    | Some accepted -> live <- accepted
                    | None when not inboxOpen -> running <- false
                    | None ->
                        let waitRead = inbox.WaitToReadAsync().AsTask()
                        let waitWake = nextWakeDelay env

                        let! completed =
                            match waitWake with
                            | Some delay -> Task.WhenAny(waitRead :> Task, delay)
                            | None -> Task.WhenAny(waitRead :> Task)

                        if Object.ReferenceEquals(completed, waitRead) then
                            if waitRead.Result then
                                let mutable ingress = Unchecked.defaultof<AuthenticatedInput>

                                while inbox.TryRead(&ingress) do
                                    let! accepted = acceptInput env live ingress
                                    live <- accepted
                            else
                                inboxOpen <- false

            return live
        }
