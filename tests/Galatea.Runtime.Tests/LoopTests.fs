module Galatea.Runtime.LoopTests

open System
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.UnitTestSupport

let private response text calls artifact =
    ModelResponse.ofParts
        ((if text = "" then [] else [ ModelContent(Text text) ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private toolsWith (called: ResizeArray<string>) reconcile =
    let bindings =
        catalog.tools
        |> List.map (fun definition ->
            let (ToolName name) = definition.contract.name

            definition.contract,
            Effectful
                { contract = definition.contract
                  implementationDigest = Digest("implementation:" + name)
                  preflight =
                    fun _ ->
                        Ok(fun _ ->
                            called.Add name

                            Task.FromResult
                                { outcome = ToolOutcome.returned [ Text(name + " result") ]
                                  quiescence = ProvenStopped })
                  reconcile = reconcile })
        |> Map.ofList

    { catalog = catalog
      activation = toolActivation
      bindings = bindings }

let private immediateToolsWith (called: ResizeArray<string>) =
    let bindings =
        catalog.tools
        |> List.map (fun definition ->
            let (ToolName name) = definition.contract.name

            definition.contract,
            Immediate
                { contract = definition.contract
                  implementationDigest = Digest("implementation:" + name)
                  invoke =
                    fun _ ->
                        called.Add name
                        Task.FromResult(ToolOutcome.returned [ Text(name + " result") ]) })
        |> Map.ofList

    { catalog = catalog
      activation = toolActivation
      bindings = bindings }

let private env dir model tools output =
    let bindings =
        catalog.tools
        |> List.map (fun definition ->
            match ToolRuntime.resolve definition.contract tools with
            | Some binding -> definition.contract, ToolBinding.implementationDigest binding
            | None -> failwith "test catalog binding missing")

    Store.registerCatalogBindings dir tools.activation catalog bindings

    { storeDir = dir
      model = model
      tools = tools
      output = output
      clock = clock
      budget = fun () -> { chars = 10000 }
      genesis = genesis
      standing = fun () -> standing
      providerAuthorityRevision = authorityRevision
      toolAuthorityRevision = authorityRevision
      modelTimeout = TimeSpan.FromSeconds 5.0
      reconcileTimeout = TimeSpan.FromSeconds 5.0
      admitContent = fun fits content -> Task.FromResult(if fits content then Some content else None)
      admitResponse = fun fits response -> Task.FromResult(if fits response then Some response else None)
      admitOutcome = fun fits outcome -> Task.FromResult(if fits outcome then Some outcome else None)
      responseReservation = Text "reserved reply"
      outcomeReservation = ToolOutcome.refused "reserved" "result"
      outcomeProjection = ToolOutcomeProjection.none
      report = ignore }

let ``one reply executes its calls serially and then returns to the model`` () =
    let dir = tmpDir ()
    let calls = ResizeArray<string>()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{}" }
                              { tool = ToolName "second"
                                args = ToolArgs "{}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let delivered = ResizeArray<string>()

    let output =
        { noOutput with
            deliver =
                fun _ text ->
                    delivered.Add text
                    Task.FromResult() }

    let live =
        Loop.drive
            (env dir model (toolsWith calls (fun _ -> Task.FromResult(StillUnknown "no evidence"))) output)
            State.initial
            (seq 0L)
            [ input "one" "go" ]
        |> _.Result

    Expect.equal (List.ofSeq calls) [ "first"; "second" ] "effect order equals reply order"
    Expect.equal modelCalls.Value 2 "the model runs again after both outcomes"
    Expect.equal (List.ofSeq delivered) [ "done" ] "only committed reply text is delivered"
    Expect.isFalse (Decide.due live.semanticState) "the call-free reply rests"

let ``an immediate tool commits no external effect attempt`` () =
    let dir = tmpDir ()
    let called = ResizeArray<string>()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    Loop.drive (env dir model (immediateToolsWith called) noOutput) State.initial (seq 0L) [ input "one" "go" ]
    |> _.Wait()

    Expect.sequenceEqual called [ "first" ] "the immediate handler runs once"

    Expect.isNone
        (Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)))
        "an in-process replay-safe handler must not fabricate an external effect attempt"

let ``an effect preflight refusal commits without opening an operational attempt`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{\"invalid\":true}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let invoked = ResizeArray<string>()

    let baseline =
        toolsWith invoked (fun _ -> Task.FromResult(StillUnknown "preflight must not reconcile"))

    let refusingTools =
        { baseline with
            bindings =
                baseline.bindings
                |> Map.map (fun _ ->
                    function
                    | Effectful binding ->
                        Effectful
                            { binding with
                                preflight =
                                    fun _ ->
                                        Error
                                            { code = "invalid_args"
                                              detail = "invalid process request" } }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    Loop.drive (env dir model refusingTools noOutput) State.initial (seq 0L) [ input "one" "go" ]
    |> _.Wait()

    Expect.equal modelCalls.Value 2 "a deterministic refusal closes the call and resumes cadence"
    Expect.isEmpty invoked "a rejected request never reaches the prepared invocation"

    Expect.isNone
        (Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)))
        "pure argument refusal must happen before effect-attempt opening"

    match
        Store.readSemanticAfter dir (seq 0L)
        |> List.map _.event
        |> List.tryPick (function
            | ToolResolved(_, outcome) -> Some outcome
            | _ -> None)
    with
    | Some(Refused refusal) -> Expect.equal refusal.code "invalid_args" "the adapter's refusal remains exact"
    | other -> failtestf "expected a pre-open refusal, got %A" other

let ``a malformed tool argument invalidates the whole model response before semantic commit`` () =
    let dir = tmpDir ()
    let called = ResizeArray<string>()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{not-json" } ]
                            None
                    )
                else
                    Task.FromResult(response "must not run" [] None) }

    let live =
        Loop.drive (env dir model (immediateToolsWith called) noOutput) State.initial (seq 0L) [ input "one" "go" ]
        |> _.Result

    Expect.isEmpty called "invalid model output never reaches a tool adapter"
    Expect.isTrue live.modelPaused "the still-owed model step pauses operationally"

    Expect.equal
        (Store.readSemanticAfter dir (seq 0L) |> List.map _.event)
        [ Input(Principal "ada", [ Text "go" ]) ]
        "all-or-nothing validation commits none of the malformed reply"

let ``a committed semantic outcome does not prevent independent quiescence recovery`` () =
    let dir = tmpDir ()
    let targetMayStillRun = ref true
    let invocations = ref 0
    let modelCalls = ref 0

    let uncertain =
        Uncertain
            { stage = ResponseReceived
              code = "detached_work"
              detail = "the adapter returned while its target may still run"
              evidence = None }

    let called = ResizeArray<string>()

    let tools =
        let baseline =
            toolsWith called (fun _ ->
                if targetMayStillRun.Value then
                    Task.FromResult(StillUnknown "the target may still run")
                else
                    Task.FromResult InvocationStopped)

        { baseline with
            bindings =
                baseline.bindings
                |> Map.map (fun _ ->
                    function
                    | Effectful binding ->
                        Effectful
                            { binding with
                                preflight =
                                    fun _ ->
                                        Ok(fun _ ->
                                            invocations.Value <- invocations.Value + 1

                                            Task.FromResult
                                                { outcome = uncertain
                                                  quiescence = MayStillRun }) }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let boundary = env dir model tools noOutput

    let blocked =
        Loop.drive boundary State.initial (seq 0L) [ input "one" "go" ] |> _.Result

    Expect.equal invocations.Value 1 "the target is dispatched once"
    Expect.equal modelCalls.Value 1 "later cadence cannot overtake the live target"
    Expect.equal blocked.blockedOnEffect (Some(ToolCallId(seq 2L, 0))) "the barrier is visible"

    let closedInbox = Channel.CreateUnbounded<AuthenticatedInput>()
    closedInbox.Writer.Complete()

    let runBlocked =
        Loop.run boundary closedInbox.Reader blocked.semanticState blocked.watermark
        |> _.Result

    Expect.equal
        runBlocked.blockedOnEffect
        blocked.blockedOnEffect
        "the lifecycle owner receives the blocked terminal state instead of a false rest"

    let persisted = Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)) |> Option.get
    Expect.equal persisted.outcome (Some uncertain) "the known semantic outcome is durable"

    targetMayStillRun.Value <- false

    let resumed =
        Loop.drive boundary blocked.semanticState blocked.watermark [] |> _.Result

    Expect.equal invocations.Value 1 "reconciliation never replays the target"
    Expect.equal modelCalls.Value 2 "cadence resumes only after stop is proven"
    Expect.isNone resumed.blockedOnEffect "the proven-stopped barrier is clear"

    let persisted = Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)) |> Option.get
    Expect.equal persisted.outcome (Some uncertain) "late evidence does not rewrite the committed semantic outcome"

let ``an effect refusal without stop proof becomes an uncertain barrier`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                Task.FromResult(
                    response
                        ""
                        [ { tool = ToolName "first"
                            args = ToolArgs "{}" } ]
                        None
                ) }

    let baseline =
        toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "the invocation may still run"))

    let tools =
        { baseline with
            bindings =
                baseline.bindings
                |> Map.map (fun _ ->
                    function
                    | Effectful binding ->
                        Effectful
                            { binding with
                                preflight =
                                    fun _ ->
                                        Ok(fun _ ->
                                            Task.FromResult
                                                { outcome = ToolOutcome.refused "adapter_refused" "not accepted"
                                                  quiescence = MayStillRun }) }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    let live =
        Loop.drive (env dir model tools noOutput) State.initial (seq 0L) [ input "one" "go" ]
        |> _.Result

    Expect.equal modelCalls.Value 1 "cadence cannot overtake an invocation that may still run"
    Expect.equal live.blockedOnEffect (Some(ToolCallId(seq 2L, 0))) "the contradictory observation keeps a barrier"

    let attempt = Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)) |> Option.get
    Expect.equal attempt.quiescence MayStillRun "lack of stop proof stays explicit"

    match attempt.outcome with
    | Some(Uncertain uncertainty) ->
        Expect.equal uncertainty.code "invalid_effect_observation" "refusal is not persisted as proof of non-execution"
    | other -> failtestf "expected an honest uncertain outcome, got %A" other

let ``model failure is operational and leaves the semantic step due`` () =
    let dir = tmpDir ()

    let model =
        { binding = fun () -> modelBinding
          respond = fun _ _ -> Task.FromException<ModelResponse>(InvalidOperationException "offline") }

    let live =
        Loop.drive
            (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput)
            State.initial
            (seq 0L)
            [ input "one" "hello" ]
        |> _.Result

    Expect.equal live.watermark (seq 1L) "only the input is semantic"
    Expect.isTrue (Decide.due live.semanticState) "the reply is still owed"
    Expect.isTrue live.modelPaused "an operational pause prevents a hot retry loop"
    Expect.equal (Store.readModelAttempts dir |> List.exactlyOne).status ModelFailed "failure is operational evidence"

    let calls = ref 0

    let availableModel =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                Task.FromResult(response "must not retry" [] None) }

    let restarted =
        Loop.drive
            (env
                dir
                availableModel
                (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence")))
                noOutput)
            live.semanticState
            live.watermark
            []
        |> _.Result

    Expect.equal calls.Value 0 "restart must preserve the durable pause after an ambiguous failure"
    Expect.isTrue restarted.modelPaused "the failed step remains paused without new input"

let ``restart pauses an interrupted model step instead of redispatching it`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "hello"
    let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let interrupted =
        { id = "interrupted-model"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir interrupted
    let calls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                Task.FromResult(response "resumed" [] None) }

    let boundary =
        env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput

    let paused = Loop.drive boundary state1 (seq 1L) [] |> _.Result

    Expect.equal calls.Value 0 "recovery must not duplicate a possibly dispatched provider request"
    Expect.isTrue paused.modelPaused "the still-due semantic step waits for new authenticated input"
    Expect.equal paused.watermark (seq 1L) "recovery adds no semantic event"

    Expect.equal
        (Store.readModelAttempts dir |> List.exactlyOne |> _.status)
        ModelInterrupted
        "the abandoned physical attempt remains operational evidence"

    let pausedAgain =
        Loop.drive boundary paused.semanticState paused.watermark [] |> _.Result

    Expect.equal calls.Value 0 "a second restart must not redispatch the interrupted step"
    Expect.isTrue pausedAgain.modelPaused "pause is derived from durable attempt evidence"

    let duplicate =
        Loop.drive boundary pausedAgain.semanticState pausedAgain.watermark [ inputEvent ]
        |> _.Result

    Expect.equal calls.Value 0 "an idempotent input retry does not authorize a fresh model dispatch"
    Expect.isTrue duplicate.modelPaused "a duplicate input does not clear the durable pause"

    let resumed =
        Loop.drive boundary duplicate.semanticState duplicate.watermark [ input "two" "continue" ]
        |> _.Result

    Expect.equal calls.Value 1 "new authenticated input permits one fresh model dispatch"
    Expect.isFalse resumed.modelPaused "the explicitly resumed step reaches rest"

let ``provider artifact is stored outside Reply and replayed only as view metadata`` () =
    let dir = tmpDir ()

    let model =
        { binding = fun () -> modelBinding
          respond = fun _ _ -> Task.FromResult(response "hello" [] (Some "provider-private")) }

    Loop.drive
        (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput)
        State.initial
        (seq 0L)
        [ input "one" "hello" ]
    |> _.Wait()

    let events = Store.readSemanticAfter dir (seq 0L) |> List.map _.event
    Expect.isFalse ((Json.serialize events).Contains "provider-private") "artifact is absent from semantic history"

    Expect.equal
        (Store.tryReadProviderArtifact dir (seq 2L) |> Option.map _.artifact)
        (Some "provider-private")
        "artifact is operational"

let ``inconclusive effect reconciliation keeps the attempt open and blocks cadence`` () =
    let dir = tmpDir ()
    let called = ResizeArray<string>()
    let reconciled = ResizeArray<ToolCallId>()
    let invocationStopped = ref false
    let definition = contract "first"

    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let modelAttempt =
        { id = "model-1"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)

    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let reply = Reply parts

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L parts state2 None |> ignore

    let attempt =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{}"
          implementationDigest = Digest "implementation:first"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          bindingSetDigest = toolActivation.bindingSetDigest
          outcome = None
          quiescence = MayStillRun }

    Store.registerCatalogBindings dir toolActivation catalog (catalogBindings (fun name -> "implementation:" + name))
    Store.openEffectAttempt dir attempt |> ignore

    let tools =
        toolsWith called (fun openAttempt ->
            reconciled.Add openAttempt.callId

            if invocationStopped.Value then
                Task.FromResult InvocationStopped
            else
                Task.FromResult(StillUnknown "no terminal evidence"))

    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1
                Task.FromResult(response "continued" [] None) }

    Loop.drive (env dir model tools noOutput) state2 (seq 2L) [] |> _.Wait()
    Expect.isEmpty called "the target is never blindly replayed"
    Expect.equal (List.ofSeq reconciled) [ callId ] "the recorded attempt is reconciled once"
    Expect.equal modelCalls.Value 0 "model cadence cannot overtake an effect that may still run"

    let persisted = Store.tryReadEffectAttempt dir callId |> Option.get
    Expect.isNone persisted.outcome "unknown quiescence is not a semantic terminal outcome"
    Expect.equal persisted.quiescence MayStillRun "the open attempt is the durable ordering barrier"

    Expect.equal
        (Store.readSemanticAfter dir (seq 0L) |> List.map _.event)
        [ semanticInput inputEvent; reply ]
        "recovery adds no semantic fact until the target is known to have stopped"

    let changedAuthority = AuthorityRevision "changed-after-dispatch"

    let changedActivation =
        { toolActivation with
            authorityRevision = changedAuthority
            bindingSetDigest = Digest "changed-after-dispatch-bindings" }

    Store.registerAuthority dir changedAuthority "changed-after-dispatch"

    let changedTools =
        { tools with
            activation = changedActivation }

    let changedBoundary =
        { env dir model changedTools noOutput with
            toolAuthorityRevision = changedAuthority }

    let changed = Loop.drive changedBoundary state2 (seq 2L) [] |> _.Result

    Expect.equal
        (List.ofSeq reconciled)
        [ callId ]
        "a current same-name binding cannot reconcile an attempt from another activation"

    Expect.equal changed.blockedOnEffect (Some callId) "the old activation remains an explicit barrier"

    invocationStopped.Value <- true

    let resumed =
        Loop.drive (env dir model tools noOutput) state2 (seq 2L) [] |> _.Result

    Expect.isNone resumed.blockedOnEffect "stop proof clears the independent ordering barrier"
    Expect.equal modelCalls.Value 1 "the unknown result becomes semantic uncertainty and cadence continues"
    Expect.isEmpty called "reconciliation never redispatches the target"

    let persisted = Store.tryReadEffectAttempt dir callId |> Option.get
    Expect.equal persisted.quiescence ProvenStopped "the recovered stop proof is durable"

    match persisted.outcome with
    | Some(Uncertain uncertainty) ->
        Expect.equal
            uncertainty.code
            "effect_outcome_unavailable"
            "an unavailable result is recorded honestly rather than leaving the call unresolved"
    | outcome -> failwithf "expected a recovered uncertain outcome, got %A" outcome

let ``an accepted call is fenced when tool authority changes before external IO`` () =
    let dir = tmpDir ()
    let definition = contract "first"
    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let modelAttempt =
        { id = "accepted-before-authority-change"
          basedOn = seq 1L
          frameDigest = Digest "frame"
          model = modelBinding.identity
          provider = modelBinding.provider
          endpoint = modelBinding.endpoint
          credentialPrincipal = modelBinding.credentialPrincipal
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          toolAuthorityRevision = authorityRevision
          bindingSetDigest = toolActivation.bindingSetDigest
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)
    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let state2, _ = Decide.decide state1 (Reply parts)
    Store.acceptModelReply dir modelAttempt.id 1001L parts state2 None |> ignore

    let changedAuthority = AuthorityRevision "changed-tool-authority"

    let changedActivation =
        { toolActivation with
            authorityRevision = changedAuthority
            bindingSetDigest = Digest "changed-binding-set" }

    Store.registerAuthority dir changedAuthority "changed"

    Store.registerCatalogBindings dir changedActivation catalog (catalogBindings (fun name -> "implementation:" + name))

    let invoked = ResizeArray<string>()

    let changedTools =
        { toolsWith invoked (fun _ -> Task.FromResult(StillUnknown "no evidence")) with
            activation = changedActivation }

    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1
                Task.FromResult(response "authority changed" [] None) }

    let boundary =
        { env dir model changedTools noOutput with
            toolAuthorityRevision = changedAuthority }

    Loop.drive boundary state2 (seq 2L) [] |> _.Wait()

    Expect.isEmpty invoked "the old accepted call never reaches external IO"
    Expect.equal modelCalls.Value 1 "the explicit refusal returns cadence to the model"

    match Store.readSemanticAfter dir (seq 2L) |> List.map _.event |> List.tryHead with
    | Some(ToolResolved(id, Refused refusal)) ->
        Expect.equal id callId "the fenced call closes exactly once"
        Expect.equal refusal.code "authority_changed" "the revocation reason is explicit"
    | other -> failtestf "expected a pre-IO authority refusal, got %A" other

let ``the runtime cannot fabricate uncertainty while a tool invocation is still running`` () =
    let dir = tmpDir ()
    let calls = ref 0

    let pending =
        TaskCompletionSource<EffectObservation>(TaskCreationOptions.RunContinuationsAsynchronously)

    let baseTools =
        toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))

    let tools =
        { baseTools with
            bindings =
                baseTools.bindings
                |> Map.map (fun _ ->
                    function
                    | Effectful binding ->
                        Effectful
                            { binding with
                                preflight = fun _ -> Ok(fun _ -> pending.Task) }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1

                if calls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let running =
        Loop.drive (env dir model tools noOutput) State.initial (seq 0L) [ input "one" "go" ]

    Expect.isFalse
        (running.Wait(TimeSpan.FromMilliseconds 200.0))
        "the loop must not overtake a timed-out invocation that may still run"

    Expect.equal calls.Value 1 "no later model cadence starts behind the open effect"

    Expect.equal
        (Store.readSemanticAfter dir (seq 0L) |> List.map _.event |> List.length)
        2
        "the stable Uncertain outcome is committed only after the invocation task completes"

    pending.SetResult
        { outcome = ToolOutcome.returned [ Text "late completion" ]
          quiescence = ProvenStopped }

    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.0)) "the loop resumes after the invocation task completes"
    Expect.equal calls.Value 2 "the model observes the terminal uncertainty only after the barrier clears"

    match
        Store.readSemanticAfter dir (seq 0L)
        |> List.map _.event
        |> List.tryPick (function
            | ToolResolved(_, outcome) -> Some outcome
            | _ -> None)
    with
    | Some(Returned { content = [ Text text ] }) ->
        Expect.equal text "late completion" "the actual terminal result is preserved"
    | other -> failtestf "expected the invocation's actual terminal outcome, got %A" other

let ``a derived effect result is refused when its prospective standing frame cannot close the candidate group`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{}" } ]
                            None
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let baseTools =
        toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))

    let validationOnlyTools =
        { baseTools with
            bindings =
                baseTools.bindings
                |> Map.map (fun _ ->
                    function
                    | Effectful binding ->
                        Effectful
                            { binding with
                                preflight =
                                    fun _ ->
                                        Ok(fun _ ->
                                            Task.FromResult
                                                { outcome = ToolOutcome.returned [ Text "validated" ]
                                                  quiescence = ProvenStopped }) }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    let boundary =
        { env dir model validationOnlyTools noOutput with
            outcomeProjection =
                { previewStanding =
                    fun _ outcome ->
                        match outcome with
                        | Returned _ -> Task.FromResult(Some(StandingMaterial [ Text(String.replicate 10000 "x") ]))
                        | _ -> Task.FromResult None
                  apply = fun _ _ _ -> Task.FromResult() } }

    Loop.drive boundary State.initial (seq 0L) [ input "one" "go" ] |> _.Wait()
    Expect.equal modelCalls.Value 2 "the proven refusal closes the call and returns cadence to the model"

    match
        Store.readSemanticAfter dir (seq 0L)
        |> List.map _.event
        |> List.tryPick (function
            | ToolResolved(_, outcome) -> Some outcome
            | _ -> None)
    with
    | Some(Refused refusal) ->
        Expect.equal refusal.code "derived_effect_refused" "the uncommitted derived edit is definitely refused"
    | other -> failtestf "expected a terminal derived-state refusal, got %A" other

let ``a refused input admission leaves no identity or semantic fact and the loop accepts later input`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = fun () -> modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1
                Task.FromResult(response "done" [] None) }

    let notices = ResizeArray<RuntimeNotice>()

    let output =
        { noOutput with
            notify =
                fun notice ->
                    notices.Add notice
                    Task.FromResult() }

    let boundary =
        { env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) output with
            admitContent =
                fun fits content ->
                    if content = [ Text "reject" ] then
                        Task.FromResult None
                    else
                        Task.FromResult(if fits content then Some content else None) }

    Loop.drive boundary State.initial (seq 0L) [ input "same" "reject"; input "same" "accepted" ]
    |> _.Wait()

    Expect.equal modelCalls.Value 1 "only the accepted input creates model cadence"

    match Store.readSemanticAfter dir (seq 0L) |> List.map _.event with
    | [ Input(Principal "ada", [ Text "accepted" ]); Reply [ ReplyPart.Content(Text "done") ] ] ->
        let acceptedAttempt = Store.readModelAttempts dir |> List.exactlyOne
        Expect.equal acceptedAttempt.basedOn (seq 1L) "operational lineage observes only the accepted input"
    | other -> failtestf "refusal created an identity or semantic fact: %A" other

    match List.ofSeq notices with
    | [ InputRefused reason ] -> Expect.stringContains reason "cannot fit" "the refusal is explicit"
    | other -> failtestf "expected one input refusal, got %A" other

let ``delivery failure leaves the accepted reply pending without rewriting its model attempt`` () =
    let dir = tmpDir ()

    let model =
        { binding = fun () -> modelBinding
          respond = fun _ _ -> Task.FromResult(response "committed" [] None) }

    let output =
        { noOutput with
            deliver = fun _ _ -> Task.FromException<unit>(InvalidOperationException "downstream offline") }

    Expect.throws
        (fun () ->
            Loop.drive
                (env
                    dir
                    model
                    (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence")))
                    output)
                State.initial
                (seq 0L)
                [ input "one" "hello" ]
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "delivery failure is visible to the caller"

    let attempt = Store.readModelAttempts dir |> List.exactlyOne
    Expect.equal attempt.status ModelAccepted "the accepted model decision is never rewritten as failure"
    Expect.equal (Store.pendingDeliveries dir |> List.map _.text) [ "committed" ] "delivery remains durably owed"

let tests =
    testList
        "Galatea.Runtime.LoopTests"
        [ testList
              "unit"
              [ testCase
                    "one reply executes its calls serially and then returns to the model"
                    ``one reply executes its calls serially and then returns to the model``
                testCase
                    "an immediate tool commits no external effect attempt"
                    ``an immediate tool commits no external effect attempt``
                testCase
                    "an effect preflight refusal commits without opening an operational attempt"
                    ``an effect preflight refusal commits without opening an operational attempt``
                testCase
                    "a malformed tool argument invalidates the whole model response before semantic commit"
                    ``a malformed tool argument invalidates the whole model response before semantic commit``
                testCase
                    "a committed semantic outcome does not prevent independent quiescence recovery"
                    ``a committed semantic outcome does not prevent independent quiescence recovery``
                testCase
                    "an effect refusal without stop proof becomes an uncertain barrier"
                    ``an effect refusal without stop proof becomes an uncertain barrier``
                testCase
                    "model failure is operational and leaves the semantic step due"
                    ``model failure is operational and leaves the semantic step due``
                testCase
                    "restart pauses an interrupted model step instead of redispatching it"
                    ``restart pauses an interrupted model step instead of redispatching it``
                testCase
                    "provider artifact is stored outside Reply and replayed only as view metadata"
                    ``provider artifact is stored outside Reply and replayed only as view metadata``
                testCase
                    "inconclusive effect reconciliation keeps the attempt open and blocks cadence"
                    ``inconclusive effect reconciliation keeps the attempt open and blocks cadence``
                testCase
                    "an accepted call is fenced when tool authority changes before external IO"
                    ``an accepted call is fenced when tool authority changes before external IO``
                testCase
                    "the runtime cannot fabricate uncertainty while a tool invocation is still running"
                    ``the runtime cannot fabricate uncertainty while a tool invocation is still running``
                testCase
                    "a derived effect result is refused when its prospective standing frame cannot close the candidate group"
                    ``a derived effect result is refused when its prospective standing frame cannot close the candidate group``
                testCase
                    "a refused input admission leaves no identity or semantic fact and the loop accepts later input"
                    ``a refused input admission leaves no identity or semantic fact and the loop accepts later input``
                testCase
                    "delivery failure leaves the accepted reply pending without rewriting its model attempt"
                    ``delivery failure leaves the accepted reply pending without rewriting its model attempt`` ] ]
