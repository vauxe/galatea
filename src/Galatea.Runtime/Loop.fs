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
      budget: unit -> FrameBudget
      genesis: unit -> Genesis
      authorityRevision: AuthorityRevision
      modelTimeout: TimeSpan
      toolTimeout: TimeSpan
      admitContent: (ContentPart list -> bool) -> ContentPart list -> Task<ContentPart list option>
      admitResponse: (ModelResponse -> bool) -> ModelResponse -> Task<ModelResponse option>
      admitOutcome: (ToolOutcome -> bool) -> ToolOutcome -> Task<ToolOutcome option>
      outcomeReservation: ToolOutcome
      outcomeProjection: ToolOutcomeProjection
      report: RuntimeStatus -> unit }

type LoopState =
    { semanticState: State
      watermark: SemanticSeq
      modelPaused: bool }

module Loop =

    let private sequenceValue (SemanticSeq sequence) = sequence

    let private timestamp env =
        let (Instant milliseconds) = env.clock.now ()
        milliseconds

    let private status live =
        { inFlightCommands =
            if List.isEmpty live.semanticState.pendingToolCalls then
                if live.semanticState.modelCallOwed then 1 else 0
            else
                List.length live.semanticState.pendingToolCalls
          openToolCalls = List.length live.semanticState.pendingToolCalls
          watermark = live.watermark
          idle = not live.semanticState.active
          modelPaused = live.modelPaused }

    let private report env live =
        env.report (status live)
        live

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

    let private replyText parts =
        parts
        |> List.choose (function
            | ReplyPart.Content(Text text) -> Some text
            | _ -> None)
        |> String.concat ""

    let private deliverPending env =
        task {
            for delivery in Store.pendingDeliveries env.storeDir do
                do! env.output.deliver delivery.sequence delivery.text
                Store.markDelivered env.storeDir delivery.sequence
        }

    let private compatibleArtifacts env catalog =
        let binding = env.model.binding ()

        Store.readProviderArtifacts env.storeDir
        |> List.choose (fun artifact ->
            if
                artifact.model = binding.identity
                && artifact.provider = binding.provider
                && artifact.endpoint = binding.endpoint
                && artifact.credentialPrincipal = binding.credentialPrincipal
                && artifact.authorityRevision = env.authorityRevision
                && artifact.catalogRevision = catalog.revision
            then
                Some(artifact.replySeq, artifact.artifact)
            else
                None)
        |> Map.ofList

    let private assemble env =
        let catalog = env.tools.catalog ()

        let events =
            Store.readSemanticAfter env.storeDir (SemanticSeq 0L) |> List.map _.event

        match Assemble.assemble (env.budget ()) (env.genesis ()) catalog events with
        | Overflow overflow -> Overflow overflow
        | Fit prompt -> Fit(Assemble.withArtifacts (env.budget ()) (compatibleArtifacts env catalog) prompt)

    let private fitCandidatesWith env genesis =
        let catalog = env.tools.catalog ()

        let events =
            Store.readSemanticAfter env.storeDir (SemanticSeq 0L) |> List.map _.event

        let budget = env.budget ()

        fun extra ->
            match Assemble.assemble budget genesis catalog (events @ extra) with
            | Fit _ -> true
            | Overflow _ -> false

    let private fitCandidates env = fitCandidatesWith env (env.genesis ())

    let private validateResponse prompt replySequence response =
        let offered =
            prompt.catalog.tools
            |> List.map (fun definition -> definition.tool, definition.contract)
            |> Map.ofList

        let rec resolve callIndex resolved parts =
            match parts with
            | [] -> Ok(List.rev resolved)
            | ModelText "" :: rest -> resolve callIndex resolved rest
            | ModelText text :: rest -> resolve callIndex (ReplyPart.Content(Text text) :: resolved) rest
            | ModelToolCall request :: rest ->
                match Map.tryFind request.tool offered with
                | Some contract ->
                    let part =
                        ReplyPart.ToolCall(ToolCallId(replySequence, callIndex), contract, request.args)

                    resolve (callIndex + 1) (part :: resolved) rest
                | None -> Error(sprintf "model called an unpresented tool: %A" request.tool)

        resolve 0 [] response.parts

    let private openModelAttempt (env: LoopEnv) (prompt: Prompt) : ModelAttempt =
        let binding = env.model.binding ()

        if binding.authorityRevision <> env.authorityRevision then
            failwith "model binding does not match current provider authority"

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
              budgetChars = (env.budget ()).chars
              status = ModelOpen
              error = None
              replySeq = None }

        Store.openModelAttempt env.storeDir attempt
        attempt

    let private callModel
        (env: LoopEnv)
        (awaitResponse: Task<ModelResponse> -> LoopState -> Task<ModelResponse * LoopState>)
        (live: LoopState)
        =
        task {
            match assemble env with
            | Overflow overflow ->
                do! env.output.notify (FrameOverflowed overflow)
                return { live with modelPaused = true }
            | Fit prompt ->
                let attempt = openModelAttempt env prompt
                let mutable current = live

                let! committed =
                    task {
                        try
                            use cancellation = new CancellationTokenSource()
                            cancellation.CancelAfter env.modelTimeout

                            let response =
                                (env.model.respond prompt cancellation.Token).WaitAsync env.modelTimeout

                            let! raw, observed = awaitResponse response current
                            current <- observed

                            let replySequence = SemanticSeq(sequenceValue current.semanticState.head + 1L)

                            let turn =
                                { basedOn = prompt.basedOn
                                  frameDigest = prompt.frameDigest
                                  model = attempt.model
                                  catalogRevision = prompt.catalog.revision }

                            let fitsCandidate = fitCandidates env

                            let fitsReply candidate =
                                match validateResponse prompt replySequence candidate with
                                | Error _ -> false
                                | Ok parts ->
                                    let placeholders =
                                        parts
                                        |> List.choose (function
                                            | ReplyPart.ToolCall(callId, _, _) ->
                                                Some(ToolResolved(callId, env.outcomeReservation))
                                            | ReplyPart.Content _ -> None)

                                    fitsCandidate (Reply(turn, parts) :: placeholders)

                            let! admitted = env.admitResponse fitsReply raw

                            let raw =
                                admitted
                                |> Option.defaultWith (fun () ->
                                    raise (
                                        InvalidOperationException "model response cannot fit its minimal lossless view"
                                    ))

                            let replyParts =
                                match validateResponse prompt replySequence raw with
                                | Ok parts -> parts
                                | Error error -> raise (InvalidOperationException error)

                            let event = Reply(turn, replyParts)

                            if Decide.absorbs current.semanticState event then
                                raise (InvalidOperationException "model reply is no longer admissible")

                            let state', _ = Decide.decide current.semanticState event

                            let watermark =
                                Store.acceptModelReply env.storeDir attempt.id (timestamp env) event state' raw.artifact

                            return
                                Ok
                                    { current with
                                        semanticState = state'
                                        watermark = watermark }
                        with error ->
                            Store.failModelAttempt env.storeDir attempt.id (errorText error)
                            do! env.output.notify (ModelUnavailable(errorText error))
                            return Error { current with modelPaused = true }
                    }

                match committed with
                | Error paused -> return paused
                | Ok live' ->
                    // Reply delivery is downstream of the accepted semantic transaction. If it fails, its durable cursor stays
                    // pending for restart; an accepted model attempt must never be rewritten as a model failure.
                    do! deliverPending env
                    return live'
        }

    let private outcomeFits reservation fitsCandidate live callId outcome =
        let remaining =
            match live.semanticState.pendingToolCalls with
            | current :: rest when current.id = callId -> rest
            | _ -> []

        let placeholders =
            remaining |> List.map (fun pending -> ToolResolved(pending.id, reservation))

        fitsCandidate (ToolResolved(callId, outcome) :: placeholders)

    let private admitOutcomeWith env live callId genesis outcome =
        task {
            let fitsCandidate = fitCandidatesWith env genesis

            match! env.admitOutcome (outcomeFits env.outcomeReservation fitsCandidate live callId) outcome with
            | Some admitted -> return admitted
            | None -> return raise (InvalidOperationException "tool result cannot fit its minimal lossless view")
        }

    let private admitOutcome env live callId outcome =
        admitOutcomeWith env live callId (env.genesis ()) outcome

    let private admitEffectOutcome env live attempt stage outcome =
        task {
            try
                let! prospectiveGenesis = env.outcomeProjection.previewGenesis attempt outcome

                try
                    return!
                        admitOutcomeWith
                            env
                            live
                            attempt.callId
                            (prospectiveGenesis |> Option.defaultWith env.genesis)
                            outcome
                with error ->
                    match prospectiveGenesis with
                    | Some _ ->
                        return!
                            admitOutcome
                                env
                                live
                                attempt.callId
                                (ToolOutcome.refused "derived_effect_refused" (errorText error))
                    | None ->
                        return!
                            admitOutcome
                                env
                                live
                                attempt.callId
                                (uncertainty stage "effect_result_invalid" (errorText error))
            with error ->
                return!
                    admitOutcome env live attempt.callId (uncertainty stage "effect_result_invalid" (errorText error))
        }

    let private preOpenRefusal env live callId code detail =
        task {
            let! outcome = admitOutcome env live callId (Refused { code = code; detail = detail })
            let event = ToolResolved(callId, outcome)
            let state', _ = Decide.decide live.semanticState event
            let watermark = Store.commitPreOpenRefusal env.storeDir (timestamp env) event state'

            return
                { live with
                    semanticState = state'
                    watermark = watermark }
        }

    let private reconcile env live attempt =
        task {
            let! outcome =
                task {
                    try
                        let! reconciled = (env.tools.reconcile attempt).WaitAsync env.toolTimeout

                        return
                            reconciled
                            |> Option.defaultValue (
                                uncertainty
                                    Cleanup
                                    "reconciliation_inconclusive"
                                    "the recorded effect may have occurred, but no terminal result could be proven"
                            )
                    with error ->
                        return uncertainty Cleanup "reconciliation_failed" (errorText error)
                }

            let! outcome = admitEffectOutcome env live attempt Cleanup outcome
            let event = ToolResolved(attempt.callId, outcome)
            let state', _ = Decide.decide live.semanticState event

            let committedAt = timestamp env

            let watermark =
                Store.completeEffect env.storeDir committedAt attempt.callId outcome state'

            do! env.outcomeProjection.apply committedAt attempt outcome

            return
                { live with
                    semanticState = state'
                    watermark = watermark }
        }

    let private attemptMatches callId contract args (attempt: EffectAttempt) =
        attempt.callId = callId && attempt.contract = contract && attempt.args = args

    let private invoke
        (env: LoopEnv)
        (live: LoopState)
        (callId: ToolCallId)
        (contract: ToolContractRef)
        (args: ToolArgs)
        (binding: ToolBinding)
        =
        task {
            let catalogRevision = Store.readCallCatalogRevision env.storeDir callId

            let attempt =
                { callId = callId
                  contract = contract
                  args = args
                  implementationDigest = binding.implementationDigest
                  authorityRevision = env.authorityRevision
                  catalogRevision = catalogRevision
                  status = EffectOpen
                  outcome = None }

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
                let! outcome =
                    task {
                        try
                            return! (binding.invoke args).WaitAsync env.toolTimeout
                        with error ->
                            return uncertainty Dispatched "effect_result_unavailable" (errorText error)
                    }

                let! outcome = admitEffectOutcome env live attempt ResponseReceived outcome
                let event = ToolResolved(callId, outcome)
                let state', _ = Decide.decide live.semanticState event
                let committedAt = timestamp env
                let watermark = Store.completeEffect env.storeDir committedAt callId outcome state'
                do! env.outcomeProjection.apply committedAt attempt outcome

                return
                    { live with
                        semanticState = state'
                        watermark = watermark }
        }

    let private executeNext (env: LoopEnv) (live: LoopState) =
        task {
            match Decide.nextCommand live.semanticState with
            | None -> return live
            | Some(CallTool(callId, contract, args)) ->
                match Store.tryReadEffectAttempt env.storeDir callId with
                | Some attempt when attempt.status = EffectOpen && attemptMatches callId contract args attempt ->
                    return! reconcile env live attempt
                | Some attempt when attempt.status = EffectOpen ->
                    return
                        raise (
                            InvalidOperationException(
                                sprintf "open effect attempt %A does not match its pending semantic call" attempt.callId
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
                    match env.tools.resolve contract with
                    | None ->
                        return!
                            preOpenRefusal
                                env
                                live
                                callId
                                "binding_unavailable"
                                "the accepted tool contract has no current implementation binding"
                    | Some binding when binding.contract <> contract ->
                        return!
                            preOpenRefusal
                                env
                                live
                                callId
                                "binding_mismatch"
                                "the implementation binding does not match the accepted tool contract"
                    | Some binding -> return! invoke env live callId contract args binding
        }

    let private awaitDirect (operation: Task<ModelResponse>) (live: LoopState) =
        task {
            let! response = operation
            return response, live
        }

    let rec private drainWith awaitResponse env live =
        task {
            if live.modelPaused then
                return report env live
            elif not (List.isEmpty live.semanticState.pendingToolCalls) then
                let! next = executeNext env live
                return! drainWith awaitResponse env next
            elif Decide.due live.semanticState then
                let! next = callModel env awaitResponse live
                return! drainWith awaitResponse env next
            else
                return report env live
        }

    let private drain env live = drainWith awaitDirect env live

    let private acceptInput env live event =
        task {
            let rawEvent = event

            match Store.checkInput env.storeDir rawEvent with
            | Some(ExistingDuplicate _) -> return live
            | Some ExistingConflict ->
                do! env.output.notify (InputRefused "principal/inputId was reused with different content")
                return live
            | None ->
                let! admitted =
                    task {
                        try
                            match rawEvent with
                            | Input(inputId, principal, content) ->
                                let fitsCandidate = fitCandidates env

                                let fits admitted =
                                    fitsCandidate [ Input(inputId, principal, admitted) ]

                                match! env.admitContent fits content with
                                | Some content -> return Ok(Input(inputId, principal, content))
                                | None -> return Error "input cannot fit its minimal lossless view"
                            | _ -> return invalidArg "rawEvent" "acceptInput requires an Input event"
                        with error ->
                            return Error("input admission failed: " + errorText error)
                    }

                match admitted with
                | Error reason ->
                    do! env.output.notify (InputRefused reason)
                    return live
                | Ok event ->
                    if Decide.absorbs live.semanticState event then
                        failwith "input cannot be absorbed"

                    let state', _ = Decide.decide live.semanticState event

                    match Store.commitInput env.storeDir (timestamp env) rawEvent event state' with
                    | InputCommitted watermark ->
                        return
                            { live with
                                semanticState = state'
                                watermark = watermark
                                modelPaused = false }
                    | InputDuplicate _ -> return live
                    | InputConflict ->
                        do! env.output.notify (InputRefused "principal/inputId was reused with different content")
                        return live
        }

    let private recoverOpenEffects env (live: LoopState) =
        task {
            let mutable current = live

            for attempt in Store.readOpenEffectAttempts env.storeDir do
                match current.semanticState.pendingToolCalls |> List.tryHead with
                | Some pending when attemptMatches pending.id pending.contract pending.args attempt ->
                    let! next = reconcile env current attempt
                    current <- next
                | _ -> failwithf "open effect attempt %A has no matching pending semantic call" attempt.callId

            return current
        }

    let drive env state watermark events =
        task {
            Store.interruptOpenModelAttempts env.storeDir |> ignore
            do! deliverPending env

            let! recovered =
                recoverOpenEffects
                    env
                    { semanticState = state
                      watermark = watermark
                      modelPaused = false }

            let mutable live = recovered

            for event in events do
                let! accepted = acceptInput env live event
                live <- accepted
                let! drained = drain env live
                live <- drained

            if List.isEmpty events then
                let! drained = drain env live
                live <- drained

            return report env live
        }

    let private ingressEvent ingress =
        Input(ingress.inputId, ingress.principal, ingress.content)

    let private dueWake env live =
        task {
            let now = timestamp env

            match Store.readWakes env.storeDir |> List.tryFind (fun (Instant wake) -> wake <= now) with
            | Some(Instant wake as instant) ->
                let event =
                    Input(InputId(sprintf "wake:%d" wake), Principal "clock", [ Text "(a scheduled wake is due)" ])

                let! accepted = acceptInput env live event
                Store.disarmWake env.storeDir instant
                return Some accepted
            | None -> return None
        }

    let private nextWakeDelay env =
        let now = timestamp env

        Store.readWakes env.storeDir
        |> List.tryHead
        |> Option.map (fun (Instant wake) -> Task.Delay(TimeSpan.FromMilliseconds(float (max 0L (wake - now)))))

    let run env (inbox: ChannelReader<AuthenticatedInput>) state watermark =
        task {
            Store.interruptOpenModelAttempts env.storeDir |> ignore
            do! deliverPending env

            let! recovered =
                recoverOpenEffects
                    env
                    { semanticState = state
                      watermark = watermark
                      modelPaused = false }

            let mutable live = recovered
            let mutable running = true
            let mutable inboxOpen = true

            let awaitResponse (operation: Task<ModelResponse>) (initial: LoopState) =
                task {
                    let mutable observed = initial

                    while not operation.IsCompleted do
                        match! dueWake env observed with
                        | Some accepted -> observed <- accepted
                        | None ->
                            let waitRead =
                                if inboxOpen then
                                    Some(inbox.WaitToReadAsync().AsTask())
                                else
                                    None

                            let waitWake = nextWakeDelay env
                            let candidates = ResizeArray<Task>()
                            candidates.Add(operation :> Task)
                            waitRead |> Option.iter (fun pending -> candidates.Add(pending :> Task))
                            waitWake |> Option.iter candidates.Add
                            let! completed = Task.WhenAny(candidates)

                            match waitRead with
                            | Some pending when Object.ReferenceEquals(completed, pending) ->
                                if pending.Result then
                                    let mutable ingress = Unchecked.defaultof<AuthenticatedInput>

                                    while inbox.TryRead(&ingress) do
                                        let! accepted = acceptInput env observed (ingressEvent ingress)
                                        observed <- accepted
                                else
                                    inboxOpen <- false
                            | _ -> ()

                    let! response = operation
                    return response, observed
                }

            while running do
                let! drained = drainWith awaitResponse env live
                live <- drained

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
                                let! accepted = acceptInput env live (ingressEvent ingress)
                                live <- accepted
                        else
                            inboxOpen <- false
        }
