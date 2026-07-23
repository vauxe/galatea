module Galatea.Runtime.LoopTests

open System
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.UnitTestSupport
open Galatea.TestSupport
open Microsoft.Data.Sqlite

type private CancellationTrackingReader() =
    inherit ChannelReader<AttributedInput>()

    let mutable waits = 0

    let cancellationObserved =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    member _.CancellationObserved = cancellationObserved.Task

    override _.TryRead(_: byref<AttributedInput>) = false

    override _.WaitToReadAsync(cancellationToken: CancellationToken) =
        waits <- waits + 1

        if waits = 1 then
            let completion =
                TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

            cancellationToken.Register(fun () ->
                cancellationObserved.TrySetResult() |> ignore
                completion.TrySetCanceled cancellationToken |> ignore)
            |> ignore

            ValueTask<bool>(completion.Task)
        else
            ValueTask<bool>(false)

let private response text calls artifact =
    ModelResponse.ofParts
        ((if text = "" then [] else [ ModelContent(Text text) ])
         @ (calls |> List.map ModelToolCall))
        artifact

let private openModelAttemptRecord id basedOn =
    { id = id
      basedOn = basedOn
      frameDigest = Digest "frame"
      binding = modelBinding
      toolActivation = toolActivation
      admissionCapacityUnits = 1000
      progress = ModelAttemptProgress.Open }

let private openEffectAttemptRecord callId (definition: ToolDefinition) args =
    let (ToolName name) = definition.tool

    { call =
        { id = callId
          contract = definition.contract
          args = args }
      implementationDigest = Digest("implementation:" + name)
      activation = toolActivation
      progress = EffectAttemptProgress.Open }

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

                            Task.FromResult(ProvenStopped(ToolOutcome.returned [ Text(name + " result") ])))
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
      admissionCapacity = { units = 10000 }
      preferredCapacity = fun () -> { units = 10000 }
      observeUsage = fun _ _ -> ()
      genesis = genesis
      standing = fun () -> standing
      providerAuthorityRevision = authorityRevision
      toolAuthorityRevision = authorityRevision
      modelTimeout = TimeSpan.FromSeconds 5.0
      reconcileTimeout = TimeSpan.FromSeconds 5.0
      maxCadenceSteps = 100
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
        { binding = modelBinding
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
            [ input "one" "go" ]
        |> _.Result

    Expect.equal (List.ofSeq calls) [ "first"; "second" ] "effect order equals reply order"
    Expect.equal modelCalls.Value 2 "the model runs again after both outcomes"
    Expect.equal (List.ofSeq delivered) [ "done" ] "only committed reply text is delivered"
    Expect.isFalse (Decide.due live.semanticState) "the call-free reply rests"

let ``preferred sizing cannot block a frame that fits the admission capacity`` () =
    let dir = tmpDir ()
    let observed = ref None
    let calls = ref 0

    let usage =
        { totalInputTokens = 20L
          outputTokens = 2L
          cacheReadTokens = 0L
          cacheWriteTokens = 0L }

    let model =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1

                response "done" [] None |> ModelResponse.withUsage usage |> Task.FromResult }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            preferredCapacity = fun () -> { units = 1 }
            observeUsage = fun frame actual -> observed.Value <- Some(Assemble.frameMeasure frame, actual) }

    let live = Loop.drive boundary [ input "one" "hello" ] |> _.Result

    Expect.equal calls.Value 1 "the soft preference falls back before provider dispatch"
    Expect.isFalse (Decide.due live.semanticState) "the required semantic step completes"
    Expect.equal (observed.Value |> Option.bind snd) (Some usage) "structured provider usage is observed with its frame"

    Expect.equal
        (modelAttemptRecords dir |> List.exactlyOne |> _.admissionCapacityUnits)
        boundary.admissionCapacity.units
        "durable admission records the hard capacity, not the soft projection preference"

let ``usage observation reports an unavailable count without blocking the reply`` () =
    let dir = tmpDir ()
    let observed: ModelUsage option option ref = ref None

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "done" [] None) }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            observeUsage = fun _ usage -> observed.Value <- Some usage }

    let live = Loop.drive boundary [ input "one" "hello" ] |> _.Result

    Expect.equal observed.Value (Some None) "the observer can clear stale last-call accounting"
    Expect.isFalse (Decide.due live.semanticState) "missing accounting metadata does not affect semantic progress"

let ``status reports pending model work before provider IO completes`` () =
    let dir = tmpDir ()
    let reports = ResizeArray<RuntimeStatus>()

    let started =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource<ModelResponse>(TaskCreationOptions.RunContinuationsAsynchronously)

    let model =
        { binding = modelBinding
          respond =
            fun _ _ ->
                started.TrySetResult() |> ignore
                release.Task }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            report = reports.Add }

    let running = Loop.drive boundary [ input "one" "go" ]
    started.Task.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult()

    Expect.isTrue
        (reports
         |> Seq.exists (fun status -> status.cadence = RuntimeCadence.ModelActive))
        "status advances before the pending model request completes"

    release.SetResult(response "done" [] None)
    running.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult() |> ignore

let ``an immediate tool commits no external effect attempt`` () =
    let dir = tmpDir ()
    let called = ResizeArray<string>()
    let modelCalls = ref 0

    let model =
        { binding = modelBinding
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

    Loop.drive (env dir model (immediateToolsWith called) noOutput) [ input "one" "go" ]
    |> _.Wait()

    Expect.sequenceEqual called [ "first" ] "the immediate handler runs once"

    Expect.isNone
        (Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)))
        "an in-process replay-safe handler must not fabricate an external effect attempt"

let ``an immediate handler failure is Refused even though local validation already ran`` () =
    let dir = tmpDir ()
    let entered = ResizeArray<string>()
    let modelCalls = ref 0

    let model =
        { binding = modelBinding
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

    let baseline = immediateToolsWith entered

    let failing =
        { baseline with
            bindings =
                baseline.bindings
                |> Map.map (fun _ ->
                    function
                    | Immediate binding ->
                        Immediate
                            { binding with
                                invoke =
                                    fun _ ->
                                        entered.Add "validated"
                                        Task.FromException<ToolOutcome>(InvalidOperationException "read failed") }
                    | Effectful _ -> failwith "expected an immediate test binding") }

    Loop.drive (env dir model failing noOutput) [ input "one" "go" ] |> _.Wait()

    Expect.contains entered "validated" "the immediate handler entered before its failure became evidence"

    Expect.isNone
        (Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)))
        "local immediate work never fabricates an effect dispatch"

    match
        semanticRecordsAfter dir (seq 0L)
        |> List.map _.event
        |> List.tryPick (function
            | ToolResolved(_, outcome) -> Some outcome
            | _ -> None)
    with
    | Some(Refused refusal) ->
        Expect.equal refusal.code "immediate_tool_failed" "Refused records the local non-dispatch reason"
    | other -> failtestf "expected an immediate refusal, got %A" other

let ``an effect preflight refusal commits without opening an operational attempt`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = modelBinding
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

    Loop.drive (env dir model refusingTools noOutput) [ input "one" "go" ]
    |> _.Wait()

    Expect.equal modelCalls.Value 2 "a deterministic refusal closes the call and resumes cadence"
    Expect.isEmpty invoked "a rejected request never reaches the prepared invocation"

    Expect.isNone
        (Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)))
        "pure argument refusal must happen before effect-attempt opening"

    match
        semanticRecordsAfter dir (seq 0L)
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
        { binding = modelBinding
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
        Loop.drive (env dir model (immediateToolsWith called) noOutput) [ input "one" "go" ]
        |> _.Result

    Expect.isEmpty called "invalid model output never reaches a tool adapter"
    Expect.equal live.block OperationalBlock.ModelPaused "the still-owed model step pauses operationally"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event)
        [ Input(Principal "ada", [ Text "go" ]) ]
        "all-or-nothing validation commits none of the malformed reply"

let ``duplicate tool argument members are rejected before semantic commit and cadence can recover`` () =
    for args in [ "{\"a\":1,\"a\":2}"; "{\"nested\":{\"a\":1,\"a\":2}}" ] do
        let dir = tmpDir ()
        let called = ResizeArray<string>()
        let modelCalls = ref 0

        let model =
            { binding = modelBinding
              respond =
                fun _ _ ->
                    modelCalls.Value <- modelCalls.Value + 1

                    if modelCalls.Value = 1 then
                        Task.FromResult(
                            response
                                ""
                                [ { tool = ToolName "first"
                                    args = ToolArgs args } ]
                                None
                        )
                    else
                        Task.FromResult(response "recovered" [] None) }

        let live =
            Loop.drive
                (env dir model (immediateToolsWith called) noOutput)
                [ input "one" "first"; input "two" "second" ]
            |> _.Result

        Expect.isEmpty called (sprintf "ambiguous arguments never reach a tool adapter: %s" args)
        Expect.equal modelCalls.Value 2 "the next distinct input resumes the still-owed model cadence"
        Expect.equal live.block OperationalBlock.Ready "a valid replacement reply completes the resumed cadence"

        Expect.equal
            (semanticRecordsAfter dir (seq 0L) |> List.map _.event)
            [ Input(Principal "ada", [ Text "first" ])
              Input(Principal "ada", [ Text "second" ])
              Reply [ ReplyPart.Content(Text "recovered") ] ]
            "ambiguous model output never contaminates authoritative semantic history"

let ``a committed semantic outcome does not prevent independent quiescence recovery`` () =
    let dir = tmpDir ()
    let targetMayStillRun = ref true
    let invocations = ref 0
    let modelCalls = ref 0

    let uncertainty =
        { stage = ResponseReceived
          code = "detached_work"
          detail = "the adapter returned while its target may still run"
          evidence = None }

    let uncertain = Uncertain uncertainty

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

                                            Task.FromResult(
                                                MayStillRun(DispatchedEffectOutcome.Uncertain uncertainty)
                                            )) }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    let model =
        { binding = modelBinding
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

    let blocked = Loop.drive boundary [ input "one" "go" ] |> _.Result

    Expect.equal invocations.Value 1 "the target is dispatched once"
    Expect.equal modelCalls.Value 1 "later cadence cannot overtake the live target"

    Expect.equal
        blocked.block
        (OperationalBlock.EffectBlocked(ToolCallId(seq 2L, 0)))
        "the mutually exclusive operational barrier is visible"

    let closedInbox = Channel.CreateUnbounded<AttributedInput>()
    closedInbox.Writer.Complete()

    let runBlocked = Loop.run boundary closedInbox.Reader |> _.Result

    Expect.equal
        runBlocked.block
        blocked.block
        "the lifecycle owner receives the blocked terminal state instead of a false rest"

    let persisted = Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)) |> Option.get

    Expect.equal
        persisted.progress
        (EffectAttemptProgress.Barrier(seq 3L, uncertain))
        "the known semantic outcome and live barrier are durable"

    targetMayStillRun.Value <- false

    let resumed = Loop.drive boundary [] |> _.Result

    Expect.equal invocations.Value 1 "reconciliation never replays the target"
    Expect.equal modelCalls.Value 2 "cadence resumes only after stop is proven"
    Expect.equal resumed.block OperationalBlock.Ready "the proven-stopped barrier is clear"

    let persisted = Store.tryReadEffectAttempt dir (ToolCallId(seq 2L, 0)) |> Option.get

    Expect.equal
        persisted.progress
        (EffectAttemptProgress.Closed(seq 3L, uncertain))
        "late stop evidence closes the barrier without rewriting the semantic outcome"

let ``run cancels the losing ingress wait when a wake timer wins`` () =
    let dir = tmpDir ()

    let now () =
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

    Store.armWake dir (Instant(now () + 50L))

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "awake" [] None) }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            clock = { now = fun () -> Instant(now ()) } }

    let reader = CancellationTrackingReader()

    Loop.run boundary reader
    |> _.WaitAsync(TimeSpan.FromSeconds 2.0)
    |> _.GetAwaiter().GetResult()
    |> ignore

    Expect.isTrue reader.CancellationObserved.IsCompleted "the ingress waiter does not survive the wake that beat it"

let ``run waits for a far future wake without overflowing the platform timer`` () =
    let dir = tmpDir ()
    Store.armWake dir (Instant Int64.MaxValue)

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "unused" [] None) }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            clock = { now = fun () -> Instant 0L } }

    let inbox = Channel.CreateUnbounded<AttributedInput>()
    let running = Loop.run boundary inbox.Reader
    let first = Task.WhenAny(running :> Task, Task.Delay 100).Result

    Expect.isFalse
        (Object.ReferenceEquals(first, running))
        "a representable absolute wake must remain pending instead of faulting the timer"

    inbox.Writer.Complete()
    running.WaitAsync(TimeSpan.FromSeconds 2.0).GetAwaiter().GetResult() |> ignore

    Expect.equal
        (Store.readWakes dir)
        [ Instant Int64.MaxValue ]
        "an intermediate timer wake-up cannot consume the durable schedule"

let ``run can consume a validated startup recovery without folding the store again`` () =
    let dir = tmpDir ()

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "unused" [] None) }

    let boundary = env dir model (immediateToolsWith (ResizeArray())) noOutput
    let recovered = Persistence.recover dir

    use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE snapshots SET phase_json='invalid-after-startup-validation' WHERE id=1;"
    command.ExecuteNonQuery() |> ignore

    let closedInbox = Channel.CreateUnbounded<AttributedInput>()
    closedInbox.Writer.Complete()

    let live = Loop.runRecovered boundary recovered closedInbox.Reader |> _.Result
    Expect.equal live.semanticState recovered.state "the supplied validated recovery is the sole startup fold"

let ``validated recovery cannot be constructed by callers`` () =
    let recovered = Persistence.recover (tmpDir ())

    Expect.isEmpty
        (recovered.GetType().GetConstructors())
        "only Persistence.recover may construct a validated recovery capability"

    Expect.throws
        (fun () ->
            recovered
            |> Json.serialize
            |> Json.deserialize<Persistence.ValidatedRecovery>
            |> ignore)
        "the public JSON converter must not reconstruct the recovery capability"

let ``runRecovered follows a store moved to a new path`` () =
    let dir = tmpDir ()
    let recovered = Persistence.recover dir
    let moved = dir + "-moved"
    System.IO.Directory.Move(dir, moved)

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "unused" [] None) }

    let closedInbox = Channel.CreateUnbounded<AttributedInput>()
    closedInbox.Writer.Complete()

    let live =
        Loop.runRecovered (env moved model (immediateToolsWith (ResizeArray())) noOutput) recovered closedInbox.Reader
        |> _.Result

    Expect.equal live.semanticState recovered.state "store identity moves with its authoritative database"

let ``runRecovered rejects a symlink retargeted to another store`` () =
    let source = tmpDir ()
    let target = tmpDir ()

    let link =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "galatea-store-link-" + Guid.NewGuid().ToString("N"))

    System.IO.Directory.CreateSymbolicLink(link, source) |> ignore

    try
        let recovered = Persistence.recover link
        System.IO.Directory.Delete link
        System.IO.Directory.CreateSymbolicLink(link, target) |> ignore

        let model =
            { binding = modelBinding
              respond = fun _ _ -> Task.FromResult(response "unused" [] None) }

        let closedInbox = Channel.CreateUnbounded<AttributedInput>()
        closedInbox.Writer.Complete()

        Expect.throws
            (fun () ->
                Loop.runRecovered
                    (env link model (immediateToolsWith (ResizeArray())) noOutput)
                    recovered
                    closedInbox.Reader
                |> _.GetAwaiter().GetResult()
                |> ignore)
            "a stable path cannot stand in for the identity of the database it now targets"
    finally
        if System.IO.Directory.Exists link then
            System.IO.Directory.Delete link

let ``runRecovered rejects another store before delivering its pending reply`` () =
    let source = tmpDir ()

    let sourceModel =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "source reply" [] None) }

    let unavailableOutput =
        { noOutput with
            deliver = fun _ _ -> Task.FromException<unit>(InvalidOperationException "leave delivery pending") }

    Expect.throws
        (fun () ->
            Loop.drive
                (env source sourceModel (immediateToolsWith (ResizeArray())) unavailableOutput)
                [ input "source" "hello" ]
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "the source store retains one committed pending delivery"

    let recovered = Persistence.recover source
    let target = tmpDir ()
    let deliveries = ref 0

    let targetOutput =
        { noOutput with
            deliver =
                fun _ _ ->
                    deliveries.Value <- deliveries.Value + 1
                    Task.FromResult() }

    let targetModel =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "unused" [] None) }

    let closedInbox = Channel.CreateUnbounded<AttributedInput>()
    closedInbox.Writer.Complete()

    let rejected =
        try
            Loop.runRecovered
                (env target targetModel (immediateToolsWith (ResizeArray())) targetOutput)
                recovered
                closedInbox.Reader
            |> _.GetAwaiter().GetResult()
            |> ignore

            false
        with _ ->
            true

    Expect.equal deliveries.Value 0 "store identity is checked before the output boundary"
    Expect.isTrue rejected "a recovery capability belongs to exactly one store"

let ``runRecovered rejects another store before reconciling its open effect`` () =
    let source = tmpDir ()
    let sourceInput = input "source" "go"
    let state1 = accepted State.initial (semanticInput sourceInput)
    Store.commitInput source 1000L sourceInput sourceInput.content state1 |> ignore

    let modelAttempt = openModelAttemptRecord "source-model" state1.head

    Store.openModelAttempt source modelAttempt
    let definition = contract "first"
    let args = ToolArgs "{}"
    let parts = [ ReplyPart.ToolCall(definition.contract, args) ]
    let state2 = accepted state1 (Reply parts)
    Store.acceptModelReply source modelAttempt.id 1001L parts state2 None |> ignore
    let callId = ToolCallId(state2.head, 0)

    Store.openEffectAttempt source (openEffectAttemptRecord callId definition args)
    |> ignore

    let recovered = Persistence.recover source
    let target = tmpDir ()
    let reconciliations = ref 0

    let targetTools =
        toolsWith (ResizeArray()) (fun _ ->
            reconciliations.Value <- reconciliations.Value + 1
            Task.FromResult(StillUnknown "must not run"))

    let targetModel =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "unused" [] None) }

    let closedInbox = Channel.CreateUnbounded<AttributedInput>()
    closedInbox.Writer.Complete()

    let rejected =
        try
            Loop.runRecovered (env target targetModel targetTools noOutput) recovered closedInbox.Reader
            |> _.GetAwaiter().GetResult()
            |> ignore

            false
        with _ ->
            true

    Expect.equal reconciliations.Value 0 "store identity is checked before adapter reconciliation"
    Expect.isTrue rejected "an effect recovery cannot cross store boundaries"

let ``input admission and model cadence share one fixed capacity and capture standing once`` () =
    let dir = tmpDir ()
    let standingReads = ref 0

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "done" [] None) }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            standing =
                fun () ->
                    standingReads.Value <- standingReads.Value + 1
                    standing
            admitResponse =
                fun fits response ->
                    let first = fits response
                    let second = fits response
                    Expect.equal second first "repeated reply admission probes share one prepared frame"
                    Task.FromResult(if first then Some response else None) }

    Loop.drive boundary [ input "one" "go" ] |> _.Wait()

    Expect.equal
        standingReads.Value
        2
        "admission takes one standing snapshot and the whole model cadence shares the next"

let ``cadence limit stops before dispatching the next due action`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0
    let toolCalls = ResizeArray<string>()
    let notices = ResizeArray<RuntimeNotice>()

    let model =
        { binding = modelBinding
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

    let output =
        { noOutput with
            notify =
                fun notice ->
                    notices.Add notice
                    Task.FromResult() }

    let boundary =
        { env dir model (immediateToolsWith toolCalls) output with
            maxCadenceSteps = 3 }

    let live = Loop.drive boundary [ input "one" "go" ] |> _.Result

    Expect.equal live.block (OperationalBlock.CadenceLimited 3) "the still-due frontier is explicit"
    Expect.equal modelCalls.Value 2 "only the first and third cadence actions dispatch model IO"
    Expect.sequenceEqual toolCalls [ "first" ] "the fourth due action is not invoked"

    Expect.equal
        (List.ofSeq notices)
        [ CadenceLimitReached 3 ]
        "resource exhaustion is reported once without a semantic placeholder"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event |> List.length)
        4
        "the ledger stops at input plus exactly three completed cadence actions"

let ``drive fails explicitly instead of dropping inputs behind an effect barrier`` () =
    let dir = tmpDir ()

    let uncertainty =
        { stage = ResponseReceived
          code = "detached_work"
          detail = "the target may still run"
          evidence = None }

    let uncertain = Uncertain uncertainty

    let baseline =
        toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "the target may still run"))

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
                                            Task.FromResult(
                                                MayStillRun(DispatchedEffectOutcome.Uncertain uncertainty)
                                            )) }
                    | Immediate _ -> failwith "expected an effectful test binding") }

    let model =
        { binding = modelBinding
          respond =
            fun _ _ ->
                Task.FromResult(
                    response
                        ""
                        [ { tool = ToolName "first"
                            args = ToolArgs "{}" } ]
                        None
                ) }

    Expect.throws
        (fun () ->
            Loop.drive (env dir model tools noOutput) [ input "one" "go"; input "two" "must not disappear" ]
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "drive must surface unconsumed input when a durable ordering barrier stops progress"

let ``model failure is operational and leaves the semantic step due`` () =
    let dir = tmpDir ()

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromException<ModelResponse>(InvalidOperationException "offline") }

    let live =
        Loop.drive
            (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput)
            [ input "one" "hello" ]
        |> _.Result

    Expect.equal live.semanticState.head (seq 1L) "only the input is semantic"
    Expect.isTrue (Decide.due live.semanticState) "the reply is still owed"
    Expect.equal live.block OperationalBlock.ModelPaused "an operational pause prevents a hot retry loop"

    match (modelAttemptRecords dir |> List.exactlyOne).progress with
    | ModelAttemptProgress.Failed _ -> ()
    | progress -> failtestf "expected durable model failure evidence, got %A" progress

    let calls = ref 0

    let availableModel =
        { binding = modelBinding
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
            []
        |> _.Result

    Expect.equal calls.Value 0 "restart must preserve the durable pause after an ambiguous failure"
    Expect.equal restarted.block OperationalBlock.ModelPaused "the failed step remains paused without new input"

let ``provider continuation participates in reply admission before semantic commit`` () =
    let dir = tmpDir ()

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "small semantic reply" [] (Some(String.replicate 20000 "x"))) }

    let live =
        Loop.drive
            (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput)
            [ input "one" "hello" ]
        |> _.Result

    Expect.equal live.semanticState.head (seq 1L) "an unframeable continuation cannot commit its Reply"
    Expect.isTrue (Decide.due live.semanticState) "the rejected reply remains due"
    Expect.equal live.block OperationalBlock.ModelPaused "the failed physical attempt pauses cadence"
    Expect.isNone (Store.tryReadProviderArtifact dir (seq 2L)) "no orphan continuation artifact is stored"

    match (modelAttemptRecords dir |> List.exactlyOne).progress with
    | ModelAttemptProgress.Failed detail ->
        Expect.stringContains detail "minimal lossless view" "admission reports the lossless boundary"
    | progress -> failtestf "expected durable model failure evidence, got %A" progress

let ``provider continuation participates in tool outcome admission`` () =
    let dir = tmpDir ()
    let artifact = String.replicate 5000 "a"
    let rawOutcome = ToolOutcome.returned [ Text(String.replicate 5000 "r") ]
    let admittedReference = ref false
    let rawFit = ref false
    let modelCalls = ref 0
    let frames = ResizeArray<ModelFrame>()
    let called = ResizeArray<string>()

    let reference =
        { blob =
            { hash = String.replicate 64 "b"
              mediaType = "text/plain"
              byteLength = 5000L }
          preview = "large tool outcome" }

    let compressedOutcome = ToolOutcome.returned [ Referenced reference ]

    let tools =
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
                            Task.FromResult rawOutcome })
            |> Map.ofList

        { catalog = catalog
          activation = toolActivation
          bindings = bindings }

    let model =
        { binding = modelBinding
          respond =
            fun frame _ ->
                modelCalls.Value <- modelCalls.Value + 1
                frames.Add frame

                if modelCalls.Value = 1 then
                    Task.FromResult(
                        response
                            ""
                            [ { tool = ToolName "first"
                                args = ToolArgs "{}" } ]
                            (Some artifact)
                    )
                else
                    Task.FromResult(response "done" [] None) }

    let boundary =
        { env dir model tools noOutput with
            admitOutcome =
                fun fits outcome ->
                    if fits outcome then
                        rawFit.Value <- true
                        Task.FromResult(Some outcome)
                    elif fits compressedOutcome then
                        admittedReference.Value <- true
                        Task.FromResult(Some compressedOutcome)
                    else
                        Task.FromResult None }

    let live = Loop.drive boundary [ input "one" "go" ] |> _.Result

    Expect.isFalse rawFit.Value "the raw outcome is too large only when continuation capacity is counted"
    Expect.isTrue admittedReference.Value "admission reduces the outcome before semantic commit"
    Expect.sequenceEqual called [ "first" ] "the effect executes exactly once"
    Expect.equal modelCalls.Value 2 "the admitted result leaves a frameable continuation"
    Expect.equal live.block OperationalBlock.Ready "the cadence completes"

    let continuation = frames |> Seq.item 1

    Expect.isTrue
        (continuation.recent
         |> List.exists (fun message -> message.artifact = Some artifact))
        "the next dispatch receives the exact provider continuation"

    Expect.isTrue
        (continuation.recent
         |> List.collect _.content
         |> List.exists (function
             | MessagePart.ToolResult(_, Returned returned) -> returned.content = [ Referenced reference ]
             | _ -> false))
        "the same dispatch receives the admitted referenced outcome"

let ``restart pauses an interrupted model step instead of redispatching it`` () =
    let dir = tmpDir ()
    let inputEvent = input "one" "hello"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let interrupted = openModelAttemptRecord "interrupted-model" (seq 1L)

    Store.openModelAttempt dir interrupted
    let calls = ref 0

    let model =
        { binding = modelBinding
          respond =
            fun _ _ ->
                calls.Value <- calls.Value + 1
                Task.FromResult(response "resumed" [] None) }

    let boundary =
        env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput

    let paused = Loop.drive boundary [] |> _.Result

    Expect.equal calls.Value 0 "recovery must not duplicate a possibly dispatched provider request"

    Expect.equal paused.block OperationalBlock.ModelPaused "the still-due semantic step waits for new attributed input"

    Expect.equal paused.semanticState.head (seq 1L) "recovery adds no semantic event"

    Expect.equal
        (modelAttemptRecords dir |> List.exactlyOne |> _.progress)
        (ModelAttemptProgress.Interrupted "process interrupted")
        "the abandoned physical attempt remains operational evidence"

    let pausedAgain = Loop.drive boundary [] |> _.Result

    Expect.equal calls.Value 0 "a second restart must not redispatch the interrupted step"
    Expect.equal pausedAgain.block OperationalBlock.ModelPaused "pause is derived from durable attempt evidence"

    let duplicate = Loop.drive boundary [ inputEvent ] |> _.Result

    Expect.equal calls.Value 0 "an idempotent input retry does not authorize a fresh model dispatch"
    Expect.equal duplicate.block OperationalBlock.ModelPaused "a duplicate input does not clear the durable pause"

    let resumed = Loop.drive boundary [ input "two" "continue" ] |> _.Result

    Expect.equal calls.Value 1 "new attributed input permits one fresh model dispatch"
    Expect.equal resumed.block OperationalBlock.Ready "the explicitly resumed step reaches rest"

let ``provider artifact is stored outside Reply and replayed only as view metadata`` () =
    let dir = tmpDir ()

    let model =
        { binding = modelBinding
          respond = fun _ _ -> Task.FromResult(response "hello" [] (Some "provider-private")) }

    Loop.drive
        (env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) noOutput)
        [ input "one" "hello" ]
    |> _.Wait()

    let events = semanticRecordsAfter dir (seq 0L) |> List.map _.event
    Expect.isFalse ((Json.serialize events).Contains "provider-private") "artifact is absent from semantic history"

    Expect.equal
        (Store.tryReadProviderArtifact dir (seq 2L) |> Option.map _.artifact)
        (Some "provider-private")
        "artifact is operational"

    let seenByDifferentBinding = ref []

    let differentModel =
        { binding =
            { modelBinding with
                identity = ModelIdentity "different-model" }
          respond =
            fun frame _ ->
                seenByDifferentBinding.Value <- frame.recent
                Task.FromResult(response "different" [] None) }

    Loop.drive
        (env
            dir
            differentModel
            (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence")))
            noOutput)
        [ input "two" "different binding" ]
    |> _.Wait()

    Expect.isFalse
        (seenByDifferentBinding.Value
         |> List.exists (fun message -> message.artifact = Some "provider-private"))
        "Runtime never attaches an artifact to a different model lineage"

    let seenByOriginalBinding = ref []

    let originalModel =
        { binding = modelBinding
          respond =
            fun frame _ ->
                seenByOriginalBinding.Value <- frame.recent
                Task.FromResult(response "same" [] None) }

    Loop.drive
        (env
            dir
            originalModel
            (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence")))
            noOutput)
        [ input "three" "original binding" ]
    |> _.Wait()

    Expect.isTrue
        (seenByOriginalBinding.Value
         |> List.exists (fun message -> message.artifact = Some "provider-private"))
        "Runtime reattaches the artifact only when the exact lineage is current"

let ``inconclusive effect reconciliation keeps the attempt open and blocks cadence`` () =
    let dir = tmpDir ()
    let called = ResizeArray<string>()
    let reconciled = ResizeArray<ToolCallId>()
    let invocationStopped = ref false
    let definition = contract "first"

    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let modelAttempt = openModelAttemptRecord "model-1" (seq 1L)

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)

    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let reply = Reply parts

    let state2 = accepted state1 reply
    Store.acceptModelReply dir modelAttempt.id 1001L parts state2 None |> ignore

    let attempt = openEffectAttemptRecord callId definition (ToolArgs "{}")

    Store.registerCatalogBindings dir toolActivation catalog (catalogBindings (fun name -> "implementation:" + name))
    Store.openEffectAttempt dir attempt |> ignore

    let tools =
        toolsWith called (fun openAttempt ->
            reconciled.Add openAttempt.call.id

            if invocationStopped.Value then
                Task.FromResult InvocationStopped
            else
                Task.FromResult(StillUnknown "no terminal evidence"))

    let modelCalls = ref 0

    let model =
        { binding = modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1
                Task.FromResult(response "continued" [] None) }

    Loop.drive (env dir model tools noOutput) [] |> _.Wait()
    Expect.isEmpty called "the target is never blindly replayed"
    Expect.equal (List.ofSeq reconciled) [ callId ] "the recorded attempt is reconciled once"
    Expect.equal modelCalls.Value 0 "model cadence cannot overtake an effect that may still run"

    let persisted = Store.tryReadEffectAttempt dir callId |> Option.get
    Expect.equal persisted.progress EffectAttemptProgress.Open "the open attempt is the durable ordering barrier"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event)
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

    let changed = Loop.drive changedBoundary [] |> _.Result

    Expect.equal
        (List.ofSeq reconciled)
        [ callId ]
        "a current same-name binding cannot reconcile an attempt from another activation"

    Expect.equal changed.block (OperationalBlock.EffectBlocked callId) "the old activation remains an explicit barrier"

    invocationStopped.Value <- true

    let resumed = Loop.drive (env dir model tools noOutput) [] |> _.Result

    Expect.equal resumed.block OperationalBlock.Ready "stop proof clears the independent ordering barrier"
    Expect.equal modelCalls.Value 1 "the unknown result becomes semantic uncertainty and cadence continues"
    Expect.isEmpty called "reconciliation never redispatches the target"

    let persisted = Store.tryReadEffectAttempt dir callId |> Option.get

    match persisted.progress with
    | EffectAttemptProgress.Closed(_, Uncertain uncertainty) ->
        Expect.equal
            uncertainty.code
            "effect_outcome_unavailable"
            "an unavailable result is recorded honestly rather than leaving the call unresolved"
    | progress -> failwithf "expected a closed recovered uncertain outcome, got %A" progress

let ``an accepted call is fenced when tool authority changes before external IO`` () =
    let dir = tmpDir ()
    let definition = contract "first"
    let inputEvent = input "one" "go"
    let state1 = accepted State.initial (semanticInput inputEvent)
    Store.commitInput dir 1000L inputEvent inputEvent.content state1 |> ignore

    let modelAttempt =
        openModelAttemptRecord "accepted-before-authority-change" (seq 1L)

    Store.openModelAttempt dir modelAttempt
    let callId = ToolCallId(seq 2L, 0)
    let parts = [ ReplyPart.ToolCall(definition.contract, ToolArgs "{}") ]
    let state2 = accepted state1 (Reply parts)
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
        { binding = modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1
                Task.FromResult(response "authority changed" [] None) }

    let boundary =
        { env dir model changedTools noOutput with
            toolAuthorityRevision = changedAuthority }

    Loop.drive boundary [] |> _.Wait()

    Expect.isEmpty invoked "the old accepted call never reaches external IO"
    Expect.equal modelCalls.Value 1 "the explicit refusal returns cadence to the model"

    match semanticRecordsAfter dir (seq 2L) |> List.map _.event |> List.tryHead with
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
        { binding = modelBinding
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

    let running = Loop.drive (env dir model tools noOutput) [ input "one" "go" ]

    Expect.isFalse
        (running.Wait(TimeSpan.FromMilliseconds 200.0))
        "the loop must not overtake a timed-out invocation that may still run"

    Expect.equal calls.Value 1 "no later model cadence starts behind the open effect"

    Expect.equal
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event |> List.length)
        2
        "the stable Uncertain outcome is committed only after the invocation task completes"

    pending.SetResult(ProvenStopped(ToolOutcome.returned [ Text "late completion" ]))

    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.0)) "the loop resumes after the invocation task completes"
    Expect.equal calls.Value 2 "the model observes the terminal uncertainty only after the barrier clears"

    match
        semanticRecordsAfter dir (seq 0L)
        |> List.map _.event
        |> List.tryPick (function
            | ToolResolved(_, outcome) -> Some outcome
            | _ -> None)
    with
    | Some(Returned { content = [ Text text ] }) ->
        Expect.equal text "late completion" "the actual terminal result is preserved"
    | other -> failtestf "expected the invocation's actual terminal outcome, got %A" other

let ``a dispatched effect result becomes uncertain when its prospective standing frame cannot close the candidate group``
    ()
    =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = modelBinding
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
                                            Task.FromResult(
                                                MayStillRun(
                                                    DispatchedEffectOutcome.Returned
                                                        { content = [ Text "validated" ] }
                                                )
                                            )) }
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

    let live = Loop.drive boundary [ input "one" "go" ] |> _.Result
    let callId = ToolCallId(seq 2L, 0)
    Expect.equal modelCalls.Value 1 "the retained barrier prevents later cadence"
    Expect.equal live.block (OperationalBlock.EffectBlocked callId) "the missing stop proof remains operational"

    match (Store.tryReadEffectAttempt dir callId |> Option.get).progress with
    | EffectAttemptProgress.Barrier(_, Uncertain uncertainty) ->
        Expect.equal uncertainty.code "effect_result_invalid" "a dispatched effect cannot be reclassified as unexecuted"
    | other -> failtestf "expected durable uncertainty with a retained barrier, got %A" other

let ``a refused input admission leaves no identity or semantic fact and the loop accepts later input`` () =
    let dir = tmpDir ()
    let modelCalls = ref 0

    let model =
        { binding = modelBinding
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

    Loop.drive boundary [ input "same" "reject"; input "same" "accepted" ]
    |> _.Wait()

    Expect.equal modelCalls.Value 1 "only the accepted input creates model cadence"

    match semanticRecordsAfter dir (seq 0L) |> List.map _.event with
    | [ Input(Principal "ada", [ Text "accepted" ]); Reply [ ReplyPart.Content(Text "done") ] ] ->
        let acceptedAttempt = modelAttemptRecords dir |> List.exactlyOne
        Expect.equal acceptedAttempt.basedOn (seq 1L) "operational lineage observes only the accepted input"
    | other -> failtestf "refusal created an identity or semantic fact: %A" other

    match List.ofSeq notices with
    | [ InputRefused reason ] -> Expect.stringContains reason "cannot fit" "the refusal is explicit"
    | other -> failtestf "expected one input refusal, got %A" other

let ``an invalid principal is refused before content admission or semantic persistence`` () =
    let dir = tmpDir ()
    let admissions = ref 0
    let notices = ResizeArray<RuntimeNotice>()

    let invalid =
        { input "invalid" "payload" with
            principal = Principal(String.replicate (Principal.maxUtf8Bytes + 1) "p") }

    let output =
        { noOutput with
            notify =
                fun notice ->
                    notices.Add notice
                    Task.FromResult() }

    let model =
        { binding = modelBinding
          respond = fun _ _ -> failwith "an invalid principal must not create model cadence" }

    let boundary =
        { env dir model (toolsWith (ResizeArray()) (fun _ -> Task.FromResult(StillUnknown "no evidence"))) output with
            admitContent =
                fun _ _ ->
                    admissions.Value <- admissions.Value + 1
                    Task.FromResult None }

    Loop.drive boundary [ invalid ] |> _.Wait()

    Expect.equal admissions.Value 0 "identity validation precedes variable-content work"
    Expect.isEmpty (semanticRecordsAfter dir (seq 0L)) "invalid identity creates no semantic fact"

    match List.ofSeq notices with
    | [ InputRefused reason ] -> Expect.stringContains reason "principal" "the boundary rejection is explicit"
    | other -> failtestf "expected one principal refusal, got %A" other

let ``drive derives its state from authoritative semantic history`` () =
    let dir = tmpDir ()
    let committedInput = input "one" "committed"
    let committedState = accepted State.initial (semanticInput committedInput)

    Store.commitInput dir 1000L committedInput committedInput.content committedState
    |> ignore

    let modelCalls = ref 0

    let model =
        { binding = modelBinding
          respond =
            fun _ _ ->
                modelCalls.Value <- modelCalls.Value + 1
                Task.FromResult(response "resumed" [] None) }

    let boundary = env dir model (immediateToolsWith (ResizeArray())) noOutput
    let live = Loop.drive boundary [] |> _.Result

    Expect.equal modelCalls.Value 1 "recovered ModelDue state resumes model cadence"
    Expect.equal live.semanticState.head (seq 2L) "the reply follows the committed input"
    Expect.equal live.semanticState.phase Rest "the call-free reply closes cadence"

    Expect.sequenceEqual
        (semanticRecordsAfter dir (seq 0L) |> List.map _.event)
        [ semanticInput committedInput; Reply [ ReplyPart.Content(Text "resumed") ] ]
        "drive folds and extends the store's semantic history"

let ``recovery preflight fails before interrupting attempts or delivering output`` () =
    let dir = tmpDir ()
    let deliveries = ref 0

    let output =
        { noOutput with
            deliver =
                fun _ _ ->
                    deliveries.Value <- deliveries.Value + 1
                    Task.FromResult() }

    let model =
        { binding = modelBinding
          respond = fun _ _ -> failwith "invalid recovery records must fail before model IO" }

    let boundary = env dir model (immediateToolsWith (ResizeArray())) output
    let committedInput = input "one" "committed"
    let state1 = accepted State.initial (semanticInput committedInput)

    Store.commitInput dir 1000L committedInput committedInput.content state1
    |> ignore

    let attempt = openModelAttemptRecord "must-remain-open" state1.head

    Store.openModelAttempt dir attempt

    do
        use connection = new SqliteConnection("Data Source=" + Store.statePath dir)
        connection.Open()
        use command = connection.CreateCommand()

        command.CommandText <- "INSERT INTO deliveries(seq, status) VALUES (1, 'Pending');"

        command.ExecuteNonQuery() |> ignore

    Expect.throws
        (fun () -> Loop.drive boundary [] |> _.Wait())
        "an invalid pending delivery rejects the complete recovery plan"

    Expect.equal deliveries.Value 0 "unproved output never reaches the delivery adapter"

    Expect.equal
        (modelAttemptRecords dir |> List.exactlyOne |> _.progress)
        ModelAttemptProgress.Open
        "preflight failure does not rewrite an open model attempt"

let ``delivery failure leaves the accepted reply pending without rewriting its model attempt`` () =
    let dir = tmpDir ()

    let model =
        { binding = modelBinding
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
                [ input "one" "hello" ]
            |> _.GetAwaiter().GetResult()
            |> ignore)
        "delivery failure is visible to the caller"

    let attempt = modelAttemptRecords dir |> List.exactlyOne

    Expect.equal
        attempt.progress
        (ModelAttemptProgress.Accepted(seq 2L))
        "the accepted model decision is never rewritten as failure"

    Expect.equal (Store.pendingDeliveries dir |> List.map _.text) [ "committed" ] "delivery remains durably owed"

let ``loop framing requires the genesis owned by the store`` () =
    let dir = tmpDir ()

    let model =
        { binding = modelBinding
          respond = fun _ _ -> failwith "genesis mismatch must fail before model IO" }

    let boundary =
        { env dir model (immediateToolsWith (ResizeArray())) noOutput with
            genesis = { constitution = [ Text "different" ] } }

    let committedInput = input "one" "committed"
    let state1 = accepted State.initial (semanticInput committedInput)

    Store.commitInput dir 1000L committedInput committedInput.content state1
    |> ignore

    Store.openModelAttempt dir (openModelAttemptRecord "must-remain-open" state1.head)

    Expect.throws
        (fun () -> Loop.drive boundary [] |> _.GetAwaiter().GetResult() |> ignore)
        "a caller cannot substitute another genesis for an existing store"

    Expect.equal
        (modelAttemptRecords dir |> List.exactlyOne |> _.progress)
        ModelAttemptProgress.Open
        "genesis mismatch fails before recovery mutates operational evidence"

let tests =
    testList
        "Galatea.Runtime.LoopTests"
        [ testList
              "unit"
              [ testCase
                    "one reply executes its calls serially and then returns to the model"
                    ``one reply executes its calls serially and then returns to the model``
                testCase
                    "preferred sizing cannot block a frame that fits the admission capacity"
                    ``preferred sizing cannot block a frame that fits the admission capacity``
                testCase
                    "usage observation reports an unavailable count without blocking the reply"
                    ``usage observation reports an unavailable count without blocking the reply``
                testCase
                    "status reports pending model work before provider IO completes"
                    ``status reports pending model work before provider IO completes``
                testCase
                    "an immediate tool commits no external effect attempt"
                    ``an immediate tool commits no external effect attempt``
                testCase
                    "an immediate handler failure is Refused even though local validation already ran"
                    ``an immediate handler failure is Refused even though local validation already ran``
                testCase
                    "an effect preflight refusal commits without opening an operational attempt"
                    ``an effect preflight refusal commits without opening an operational attempt``
                testCase
                    "a malformed tool argument invalidates the whole model response before semantic commit"
                    ``a malformed tool argument invalidates the whole model response before semantic commit``
                testCase
                    "duplicate tool argument members are rejected before semantic commit and cadence can recover"
                    ``duplicate tool argument members are rejected before semantic commit and cadence can recover``
                testCase
                    "a committed semantic outcome does not prevent independent quiescence recovery"
                    ``a committed semantic outcome does not prevent independent quiescence recovery``
                testCase
                    "run cancels the losing ingress wait when a wake timer wins"
                    ``run cancels the losing ingress wait when a wake timer wins``
                testCase
                    "run waits for a far future wake without overflowing the platform timer"
                    ``run waits for a far future wake without overflowing the platform timer``
                testCase
                    "run can consume a validated startup recovery without folding the store again"
                    ``run can consume a validated startup recovery without folding the store again``
                testCase
                    "validated recovery cannot be constructed by callers"
                    ``validated recovery cannot be constructed by callers``
                testCase
                    "runRecovered follows a store moved to a new path"
                    ``runRecovered follows a store moved to a new path``
                directorySymlinkCase
                    "runRecovered rejects a symlink retargeted to another store"
                    ``runRecovered rejects a symlink retargeted to another store``
                testCase
                    "runRecovered rejects another store before delivering its pending reply"
                    ``runRecovered rejects another store before delivering its pending reply``
                testCase
                    "runRecovered rejects another store before reconciling its open effect"
                    ``runRecovered rejects another store before reconciling its open effect``
                testCase
                    "input admission and model cadence share one fixed capacity and capture standing once"
                    ``input admission and model cadence share one fixed capacity and capture standing once``
                testCase
                    "cadence limit stops before dispatching the next due action"
                    ``cadence limit stops before dispatching the next due action``
                testCase
                    "drive fails explicitly instead of dropping inputs behind an effect barrier"
                    ``drive fails explicitly instead of dropping inputs behind an effect barrier``
                testCase
                    "model failure is operational and leaves the semantic step due"
                    ``model failure is operational and leaves the semantic step due``
                testCase
                    "provider continuation participates in reply admission before semantic commit"
                    ``provider continuation participates in reply admission before semantic commit``
                testCase
                    "provider continuation participates in tool outcome admission"
                    ``provider continuation participates in tool outcome admission``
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
                    "a dispatched effect result becomes uncertain when its prospective standing frame cannot close the candidate group"
                    ``a dispatched effect result becomes uncertain when its prospective standing frame cannot close the candidate group``
                testCase
                    "a refused input admission leaves no identity or semantic fact and the loop accepts later input"
                    ``a refused input admission leaves no identity or semantic fact and the loop accepts later input``
                testCase
                    "an invalid principal is refused before content admission or semantic persistence"
                    ``an invalid principal is refused before content admission or semantic persistence``
                testCase
                    "drive derives its state from authoritative semantic history"
                    ``drive derives its state from authoritative semantic history``
                testCase
                    "recovery preflight fails before interrupting attempts or delivering output"
                    ``recovery preflight fails before interrupting attempts or delivering output``
                testCase
                    "delivery failure leaves the accepted reply pending without rewriting its model attempt"
                    ``delivery failure leaves the accepted reply pending without rewriting its model attempt``
                testCase
                    "loop framing requires the genesis owned by the store"
                    ``loop framing requires the genesis owned by the store`` ] ]
