module Galatea.Runtime.LoopTests

open System
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.UnitTestSupport

let private response text calls artifact =
    ModelResponse.ofParts
        ((if text = "" then [] else [ ModelText text ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private toolsWith (called: ResizeArray<string>) reconcile =
    let definitions =
        catalog.tools
        |> List.map (fun definition ->
            let (ToolName name) = definition.contract.name
            name, definition)

    let byName = definitions |> Map.ofList

    { catalog = fun () -> catalog
      resolve =
        fun contractRef ->
            let (ToolName name) = contractRef.name

            Map.tryFind name byName
            |> Option.filter (fun definition -> definition.contract = contractRef)
            |> Option.map (fun _ ->
                { contract = contractRef
                  implementationDigest = Digest("implementation:" + name)
                  invoke =
                    fun _ ->
                        called.Add name
                        Task.FromResult(Returned [ Text(name + " result") ]) })
      reconcile = reconcile }

let private env dir model tools output =
    let bindings =
        catalog.tools
        |> List.map (fun definition ->
            match tools.resolve definition.contract with
            | Some binding -> definition.contract, binding.implementationDigest
            | None -> failwith "test catalog binding missing")

    Store.registerCatalogBindings dir catalog bindings

    { storeDir = dir
      model = model
      tools = tools
      output = output
      clock = clock
      budget = fun () -> { chars = 10000 }
      genesis = fun () -> genesis
      authorityRevision = authorityRevision
      modelTimeout = TimeSpan.FromSeconds 5.0
      toolTimeout = TimeSpan.FromSeconds 5.0
      admitContent = fun fits content -> Task.FromResult(if fits content then Some content else None)
      admitResponse = fun fits response -> Task.FromResult(if fits response then Some response else None)
      admitOutcome = fun fits outcome -> Task.FromResult(if fits outcome then Some outcome else None)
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
            (env dir model (toolsWith calls (fun _ -> Task.FromResult None)) output)
            State.initial
            (seq 0L)
            [ input "one" "go" ]
        |> _.Result

    Expect.equal (List.ofSeq calls) [ "first"; "second" ] "effect order equals reply order"
    Expect.equal modelCalls.Value 2 "the model runs again after both outcomes"
    Expect.equal (List.ofSeq delivered) [ "done" ] "only committed reply text is delivered"
    Expect.isFalse (Decide.due live.semanticState) "the call-free reply rests"

let ``model failure is operational and leaves the semantic step due`` () =
    let dir = tmpDir ()

    let model =
        { binding = fun () -> modelBinding
          respond = fun _ _ -> Task.FromException<ModelResponse>(InvalidOperationException "offline") }

    let live =
        Loop.drive
            (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult None)) noOutput)
            State.initial
            (seq 0L)
            [ input "one" "hello" ]
        |> _.Result

    Expect.equal live.watermark (seq 1L) "only the input is semantic"
    Expect.isTrue (Decide.due live.semanticState) "the reply is still owed"
    Expect.isTrue live.modelPaused "an operational pause prevents a hot retry loop"
    Expect.equal (Store.readModelAttempts dir |> List.exactlyOne).status ModelFailed "failure is operational evidence"

let ``provider artifact is stored outside Reply and replayed only as view metadata`` () =
    let dir = tmpDir ()

    let model =
        { binding = fun () -> modelBinding
          respond = fun _ _ -> Task.FromResult(response "hello" [] (Some "provider-private")) }

    Loop.drive
        (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult None)) noOutput)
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

let ``an open effect reconciles without invoking the target again`` () =
    let dir = tmpDir ()
    let called = ResizeArray<string>()
    let reconciled = ResizeArray<ToolCallId>()
    let definition = contract "first"

    let inputEvent = input "one" "go"
    let state1, _ = Decide.decide State.initial inputEvent
    Store.commitInput dir 1000L inputEvent inputEvent state1 |> ignore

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
          budgetChars = 1000
          status = ModelOpen
          error = None
          replySeq = None }

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)

    let reply =
        Reply(turn 1L, [ ReplyPart.ToolCall(callId, definition.contract, ToolArgs "{}") ])

    let state2, _ = Decide.decide state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L reply state2 None |> ignore

    let attempt =
        { callId = callId
          contract = definition.contract
          args = ToolArgs "{}"
          implementationDigest = Digest "implementation:first"
          authorityRevision = authorityRevision
          catalogRevision = catalog.revision
          status = EffectOpen
          outcome = None }

    Store.registerCatalogBindings dir catalog (catalogBindings (fun name -> "implementation:" + name))
    Store.openEffectAttempt dir attempt |> ignore

    let tools =
        toolsWith called (fun openAttempt ->
            reconciled.Add openAttempt.callId
            Task.FromResult None)

    let model =
        { binding = fun () -> modelBinding
          respond = fun _ _ -> Task.FromResult(response "after uncertainty" [] None) }

    Loop.drive (env dir model tools noOutput) state2 (seq 2L) [] |> _.Wait()
    Expect.isEmpty called "the target is never blindly replayed"
    Expect.equal (List.ofSeq reconciled) [ callId ] "the recorded attempt is reconciled once"

    match (Store.tryReadEffectAttempt dir callId |> Option.get).outcome with
    | Some(Uncertain uncertainty) ->
        Expect.equal uncertainty.code "reconciliation_inconclusive" "uncertainty is explicit"
    | other -> failtestf "expected terminal uncertainty, got %A" other

let ``a tool timeout after attempt opening commits Uncertain and never Refused`` () =
    let dir = tmpDir ()
    let calls = ref 0
    let never = TaskCompletionSource<ToolOutcome>()
    let baseTools = toolsWith (ResizeArray()) (fun _ -> Task.FromResult None)

    let tools =
        { baseTools with
            resolve =
                fun contractRef ->
                    baseTools.resolve contractRef
                    |> Option.map (fun binding ->
                        { binding with
                            invoke = fun _ -> never.Task }) }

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

    let bounded =
        { env dir model tools noOutput with
            toolTimeout = TimeSpan.FromMilliseconds 50.0 }

    Loop.drive bounded State.initial (seq 0L) [ input "one" "go" ] |> _.Wait()

    match
        Store.readSemanticAfter dir (seq 0L)
        |> List.map _.event
        |> List.tryPick (function
            | ToolResolved(_, outcome) -> Some outcome
            | _ -> None)
    with
    | Some(Uncertain uncertainty) ->
        Expect.equal uncertainty.code "effect_result_unavailable" "the ambiguity is explicit"
    | other -> failtestf "expected Uncertain after an opened timeout, got %A" other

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

    let baseTools = toolsWith (ResizeArray()) (fun _ -> Task.FromResult None)

    let validationOnlyTools =
        { baseTools with
            resolve =
                fun contractRef ->
                    baseTools.resolve contractRef
                    |> Option.map (fun binding ->
                        { binding with
                            invoke = fun _ -> Task.FromResult(Returned [ Text "validated" ]) }) }

    let boundary =
        { env dir model validationOnlyTools noOutput with
            outcomeProjection =
                { previewGenesis =
                    fun _ outcome ->
                        match outcome with
                        | Returned _ ->
                            Task.FromResult(
                                Some
                                    { constitution = [ Text(String.replicate 10000 "x") ]
                                      pinned = [] }
                            )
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
        { env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult None)) output with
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
    | [ Input(InputId "same", Principal "ada", [ Text "accepted" ]); Reply(turn, [ ReplyPart.Content(Text "done") ]) ] ->
        Expect.equal turn.basedOn (seq 1L) "the reply observes only the accepted input"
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
                (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult None)) output)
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
                    "model failure is operational and leaves the semantic step due"
                    ``model failure is operational and leaves the semantic step due``
                testCase
                    "provider artifact is stored outside Reply and replayed only as view metadata"
                    ``provider artifact is stored outside Reply and replayed only as view metadata``
                testCase
                    "an open effect reconciles without invoking the target again"
                    ``an open effect reconciles without invoking the target again``
                testCase
                    "a tool timeout after attempt opening commits Uncertain and never Refused"
                    ``a tool timeout after attempt opening commits Uncertain and never Refused``
                testCase
                    "a derived effect result is refused when its prospective standing frame cannot close the candidate group"
                    ``a derived effect result is refused when its prospective standing frame cannot close the candidate group``
                testCase
                    "a refused input admission leaves no identity or semantic fact and the loop accepts later input"
                    ``a refused input admission leaves no identity or semantic fact and the loop accepts later input``
                testCase
                    "delivery failure leaves the accepted reply pending without rewriting its model attempt"
                    ``delivery failure leaves the accepted reply pending without rewriting its model attempt`` ] ]
