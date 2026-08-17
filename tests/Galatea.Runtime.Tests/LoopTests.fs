module Galatea.Runtime.LoopTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private viewLimits: CurrentViewLimits = { maxGoals = 8; maxMemoryItems = 8 }

let private stateLimits =
    StateLimits.tryCreate contentLimits viewLimits 8 |> requireOk "state limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 8 8 10_000_000L 100_000L
    |> requireOk "admission limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private modelResourceLimits =
    ModelResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
        16L
    |> requireOk "model resource limits"

let private actionResourceLimits =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resource limits"

let private statusLimits =
    StatusLimits.tryCreate 8 admissionLimits actionResourceLimits
    |> requireOk "status limits"

let private callCapacity =
    ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
    |> requireOk "model-call capacity"

let private loopLimits =
    LoopLimits.tryCreate stateLimits callCapacity 100_000L 1024L
    |> requireOk "loop limits"

let private loopLimitsWithAttemptTimeout maximumAttemptMilliseconds =
    let resources =
        ModelResourceLimits.tryCreate
            (resourceLimit 100_000_000L 1_000_000L)
            (resourceLimit 3_600_000L 600_000L)
            (resourceLimit 100L 16L)
            (resourceLimit 100_000_000L 1_000_000L)
            maximumAttemptMilliseconds
            100_000L
            16L
        |> requireOk "bounded model resources"

    let capacity =
        ModelCallCapacity.tryCreate 10_000_000L resources
        |> requireOk "bounded model-call capacity"

    LoopLimits.tryCreate stateLimits capacity 100_000L 1024L
    |> requireOk "bounded loop limits"

let private exact value =
    ExactText.tryCreate contentLimits.maxInlineUtf8Bytes value
    |> requireOk "exact text"

let private diagnostic value =
    ExactText.tryCreate 1024L value |> requireOk "diagnostic text"

let private modelUsage value =
    ResourceUsage.tryCreate value
    |> Option.defaultWith (fun () -> failtest "invalid model usage")

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    [ AgentContent.Text(exact value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private name value =
    ProposalItemName.tryCreate value |> requireOk "proposal item name"

let private freshDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-loop-test-" + Guid.NewGuid().ToString("N"))

let private createAgent () =
    let directory = freshDirectory ()

    let creation: AgentCreation =
        { seed = exact "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1_725_000_000_000L
          contentLimits = contentLimits }

    directory, Agent.create directory creation |> requireOk "agent creation"

let private source =
    EventSource.tryCreate "console" "stdin" None |> requireOk "event source"

let private admit agent identity text admittedAt =
    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate identity |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact text) ]
          admittedAt = admittedAt }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private emptyPage kind =
    CandidatePage.tryCreate 0 kind [] None |> requireOk "empty candidate page"

let private context agent event =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let capabilities =
        ActionCapabilities.tryCreate 1 [ ActionCapability.Reply ]
        |> requireOk "reply capability"
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(name "storage-limit"))
            Revision.initial
            (content "storage is finite")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let request =
        ContextRequest.tryCreate
            1
            (content "decide one transition")
            (content "return explicit state changes and actions")
            (PendingState.thread pending)
            (PendingState.views pending)
            (PendingState.event pending)
            capabilities
            [ required ]
            policy
            [ emptyPage CandidateKind.Goal
              emptyPage CandidateKind.History
              emptyPage CandidateKind.Memory ]
        |> requireOk "context request"

    ContextCapacity.tryCreate 1_000_000L 200_000L 100_000L 100_000L 32
    |> requireOk "context capacity"
    |> fun capacity -> Context.build capacity request
    |> requireOk "context build"

let private replyProposal text =
    Proposal.tryCreate { maxStateChanges = 4; maxActions = 2 } [] [ ActionIntent.Reply(content text) ]
    |> requireOk "reply proposal"

let private binding =
    ModelBinding.tryCreate "fake" "test" "scripted" "in-process" "test-credential"
    |> requireOk "model binding"

let private modelPolicyDigest =
    ContentDigest.tryParse (String.replicate 64 "f")
    |> requireOk "model policy digest"

let private outputPolicyDigest =
    ContentDigest.tryParse (String.replicate 64 "e")
    |> requireOk "output policy digest"

let private outputPolicy =
    let binding =
        ActionBinding.tryCreate "console" outputPolicyDigest "test-output" "test-output-credential"
        |> requireOk "output binding"

    let limits =
        ActionAttemptLimits.tryCreate 1024L 0L 0L 0L
        |> requireOk "output attempt limits"

    let reservation =
        ActionReservation.tryCreate 4096L 4096L 0L |> requireOk "output reservation"

    OutputPolicy.tryCreate binding limits actionResourceLimits reservation
    |> requireOk "output policy"

let private outputAdapter deliver =
    OutputAdapter.create outputPolicy deliver

let private outputPolicyWithAttemptTimeout maximumAttemptMilliseconds =
    let resources =
        ActionResourceLimits.tryCreate
            (resourceLimit 100_000_000L 1_000_000L)
            (resourceLimit 3_600_000L 600_000L)
            (resourceLimit 100L 16L)
            (resourceLimit 100_000_000L 1_000_000L)
            maximumAttemptMilliseconds
            100_000L
        |> requireOk "bounded output resources"

    OutputPolicy.tryCreate
        (OutputPolicy.binding outputPolicy)
        (OutputPolicy.limits outputPolicy)
        resources
        (OutputPolicy.reservation outputPolicy)
    |> requireOk "bounded output policy"

let private acquireDispatcher agent label =
    AuthorityGate.setRestriction
        agent
        (ModelBinding.account binding)
        RestrictionDecision.Allowed
        modelPolicyDigest
        (Instant 90L)
    |> requireOk "model restriction"
    |> ignore

    AuthorityGate.setRestriction
        agent
        (outputPolicy |> OutputPolicy.binding |> ActionBinding.authority)
        RestrictionDecision.Allowed
        outputPolicyDigest
        (Instant 90L)
    |> requireOk "output restriction"
    |> ignore

    let owner = DispatcherOwner.tryCreate label |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fenceDispatcher dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private withDispatcher agent label work =
    let dispatcher = acquireDispatcher agent label

    try
        work dispatcher
    finally
        fenceDispatcher dispatcher

let private clock () =
    let mutable value = 100L

    fun () ->
        value <- value + 1L
        Instant value

let private openReadOnly agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false
    let connection = new SqliteConnection(builder.ToString())
    connection.Open()
    connection

let private scalarInt64 agent sql =
    use connection = openReadOnly agent
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar() |> Convert.ToInt64

let private scalarText agent sql =
    use connection = openReadOnly agent
    use command = connection.CreateCommand()
    command.CommandText <- sql
    command.ExecuteScalar() |> Convert.ToString

let ``transition storage failure remains a runtime failure`` () =
    let _, agent = createAgent ()
    let event = admit agent "transition-storage" "storage fails" (Instant 9L)

    let call =
        ModelCall.record stateLimits callCapacity agent (Instant 10L) (context agent event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let failure: TransitionCommitError =
        { callId = ModelCall.id call
          eventId = AgentEvent.id event
          reason = TransitionCommitFailure.StorageFailure "write failed" }

    Expect.equal
        (Loop.classifyTransitionFailure failure)
        (LoopResult.RuntimeFailure(LoopFailure.TransitionCommit failure))
        "an unrecorded infrastructure failure cannot advance scheduler work"

let ``model IO follows durable authorization and reply delivery follows commit`` () =
    let _, agent = createAgent ()
    let event = admit agent "message-1" "reply once" (Instant 10L)
    let modelContext = context agent event
    let mutable modelCalls = 0
    let delivered = ResizeArray<ActionId>()

    let model =
        ModelAdapter.create binding (fun request _ ->
            task {
                modelCalls <- modelCalls + 1
                Expect.equal (ModelRequest.context request) modelContext "the exact context reaches the adapter"

                let authorization = ModelRequest.authorization request

                Expect.equal
                    (authorization |> DispatchAuthorization.dispatcherOwner |> DispatcherOwner.text)
                    "model-io"
                    "the adapter receives the durable dispatcher owner"

                Expect.equal
                    (DispatchAuthorization.authority authorization)
                    (ModelBinding.account binding)
                    "the adapter receives the authorized model account"

                Expect.equal
                    (DispatchAuthorization.restrictionDigest authorization)
                    modelPolicyDigest
                    "the adapter receives the exact restriction policy"

                Expect.equal
                    (scalarInt64 agent "SELECT COUNT(*) FROM model_calls WHERE status = 'recorded';")
                    1L
                    "the call is durable before model IO"

                Expect.equal
                    (scalarText agent "SELECT status FROM model_attempts;")
                    "authorized"
                    "the attempt is authorized before model IO"

                Expect.equal
                    (scalarText agent "SELECT dispatcher_owner FROM model_attempts;")
                    "model-io"
                    "the attempt binds the dispatcher before model IO"

                Expect.equal
                    (scalarInt64 agent "SELECT COUNT(*) FROM transitions;")
                    0L
                    "model IO begins before no semantic commit"

                return ModelOutcome.Returned(Utf8.encode "valid reply", Some(modelUsage 7L))
            })

    let output =
        outputAdapter (fun request _ ->
            task {
                let attempt = OutputRequest.attempt request
                let delivery = OutputRequest.delivery request

                Expect.equal
                    (ActionAttempt.action attempt)
                    (ReplyDelivery.id delivery)
                    "the request carries the reply attempt"

                Expect.equal
                    (attempt |> ActionAttempt.spec |> _.binding)
                    (OutputPolicy.binding outputPolicy)
                    "the request carries the exact output binding"

                let authorization = ActionAttempt.authorization attempt

                Expect.equal
                    (DispatchAuthorization.authority authorization)
                    "test-output"
                    "the request carries the output authority"

                Expect.equal
                    (DispatchAuthorization.restrictionRevision authorization)
                    1L
                    "the request carries the current restriction revision"

                Expect.equal
                    (DispatchAuthorization.restrictionDigest authorization)
                    outputPolicyDigest
                    "the request carries the current restriction policy"

                Expect.equal
                    (scalarInt64 agent "SELECT COUNT(*) FROM transitions;")
                    1L
                    "the transition commits before output IO"

                Expect.equal
                    (scalarText agent "SELECT status FROM actions;")
                    "authorized"
                    "the reply attempt is authorized before output IO"

                Expect.equal
                    (scalarInt64 agent "SELECT COUNT(*) FROM action_attempts;")
                    1L
                    "reply output uses the common action-attempt protocol"

                Expect.equal
                    (scalarText agent "SELECT dispatcher_owner FROM action_attempts;")
                    "model-io"
                    "the reply attempt binds the current dispatcher before output IO"

                Expect.equal (ReplyDelivery.destination delivery) source "the reply binds the triggering source"

                Expect.equal (ReplyDelivery.content delivery) (content "hello") "delivery uses exact reply content"

                delivered.Add(ReplyDelivery.id delivery)
            })

    let decode _ bytes =
        Expect.equal (Utf8.decode bytes) "valid reply" "the raw response is decoded after persistence"
        Ok(replyProposal "hello")

    let result =
        withDispatcher agent "model-io" (fun dispatcher ->
            Loop.advance
                loopLimits
                (clock ())
                decode
                dispatcher
                model
                (Some output)
                modelContext
                CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    match result with
    | LoopResult.Committed(_, ReplyDispatch.Delivered id) ->
        Expect.equal (List.ofSeq delivered) [ id ] "one stable reply identity is delivered"
    | other -> failtestf "expected a committed delivered reply, got %A" other

    Expect.equal modelCalls 1 "one authorized model call is sent"
    Expect.equal (scalarText agent "SELECT status FROM model_calls;") "accepted" "the model call closes accepted"
    Expect.equal (scalarText agent "SELECT status FROM actions;") "delivered" "the reply closes delivered"

    Expect.equal
        (scalarInt64 agent "SELECT consumed_units FROM resource_balances WHERE resource_kind = 'spend';")
        7L
        "known provider spend is settled exactly"

let ``model failure records the attempt and leaves the event pending`` () =
    let _, agent = createAgent ()
    let event = admit agent "message-2" "provider fails" (Instant 20L)
    let modelContext = context agent event
    let mutable decoded = false

    let model =
        ModelAdapter.create binding (fun _ _ ->
            Task.FromResult(ModelOutcome.Failed(diagnostic "provider refused the call", None)))

    let decode _ _ =
        decoded <- true
        Ok(replyProposal "must not commit")

    let result =
        withDispatcher agent "model-failure" (fun dispatcher ->
            Loop.advance loopLimits (clock ()) decode dispatcher model None modelContext CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    Expect.equal result LoopResult.ModelFailed "the provider failure remains explicit"
    Expect.isFalse decoded "a failed invocation has no proposal to decode"
    Expect.equal (scalarText agent "SELECT status FROM model_attempts;") "failed" "the attempt failure is durable"
    Expect.equal (scalarText agent "SELECT status FROM model_calls;") "rejected" "the call is closed"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM events WHERE status = 'pending';")
        1L
        "the event remains pending"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM transitions;") 0L "no transition is invented"

    let failure =
        Status.read statusLimits stateLimits (Instant 1000L) agent
        |> requireOk "status after model failure"
        |> StatusSnapshot.rejectedModelCalls
        |> StatusPage.items
        |> List.exactlyOne

    Expect.equal (StatusItem.state failure) "failed" "status distinguishes a proven provider failure"

    Expect.equal
        (StatusItem.detail failure)
        (Some "provider refused the call")
        "status exposes the bounded provider diagnostic"

let ``model exception stays lost and fencing waits for its durable observation`` () =
    let _, agent = createAgent ()

    let event =
        admit agent "message-2-exception" "provider outcome is uncertain" (Instant 25L)

    let modelContext = context agent event
    let dispatcher = acquireDispatcher agent "model-exception"
    use recording = new ManualResetEventSlim(false)
    use releaseRecording = new ManualResetEventSlim(false)
    let mutable instant = 200L

    let gatedClock () =
        instant <- instant + 1L

        if instant = 203L then
            recording.Set()

            if not (releaseRecording.Wait(TimeSpan.FromSeconds 2.0)) then
                failtest "model outcome recording was not released"

        Instant instant

    let model =
        ModelAdapter.create binding (fun _ _ ->
            task {
                do! Task.Yield()
                return raise (IOException "provider send outcome is uncertain")
            })

    let advance =
        Loop.advance
            loopLimits
            gatedClock
            (fun _ _ -> Ok(replyProposal "must not commit"))
            dispatcher
            model
            None
            modelContext
            CancellationToken.None

    let reachedRecording = recording.Wait(TimeSpan.FromSeconds 2.0)
    let fencing = Dispatcher.fence dispatcher

    let fenceStarted =
        SpinWait.SpinUntil(
            (fun () -> Dispatcher.status dispatcher <> DispatcherLeaseStatus.Active),
            TimeSpan.FromSeconds 2.0
        )

    let early =
        Task.WhenAny(fencing :> Task, Task.Delay(TimeSpan.FromMilliseconds 100.0))
        |> Async.AwaitTask
        |> Async.RunSynchronously

    releaseRecording.Set()
    let result = advance |> Async.AwaitTask |> Async.RunSynchronously

    fencing
    |> Async.AwaitTask
    |> Async.RunSynchronously
    |> requireOk "model exception fence"

    Expect.isTrue reachedRecording "the exception reaches durable outcome recording"
    Expect.isTrue fenceStarted "fencing begins while the outcome record is paused"
    Expect.notEqual early (fencing :> Task) "fencing cannot overtake durable model outcome recording"
    Expect.equal result LoopResult.ModelLost "an exception after entering send remains uncertain"
    Expect.equal (scalarText agent "SELECT status FROM model_attempts;") "lost" "the uncertain outcome is durable"

let ``model attempt timeout does not depend on adapter cancellation cooperation`` () =
    let _, agent = createAgent ()
    let event = admit agent "message-model-timeout" "bound provider time" (Instant 28L)
    let modelContext = context agent event

    let release =
        TaskCompletionSource<ModelOutcome>(TaskCreationOptions.RunContinuationsAsynchronously)

    let model = ModelAdapter.create binding (fun _ _ -> release.Task)
    let dispatcher = acquireDispatcher agent "timed-model"

    let advance =
        Loop.advance
            (loopLimitsWithAttemptTimeout 25L)
            (clock ())
            (fun _ _ -> Ok(replyProposal "must not commit"))
            dispatcher
            model
            None
            modelContext
            CancellationToken.None

    let winner =
        Task.WhenAny(advance :> Task, Task.Delay(TimeSpan.FromSeconds 2.0))
        |> fun pending -> pending.GetAwaiter().GetResult()

    let completedInTime = Object.ReferenceEquals(winner, advance)

    release.TrySetResult(ModelOutcome.Returned(Utf8.encode "late response", None))
    |> ignore

    let result = advance.GetAwaiter().GetResult()
    fenceDispatcher dispatcher

    Expect.isTrue completedInTime "the runtime enforces the deadline even when the model adapter ignores cancellation"
    Expect.equal result LoopResult.ModelLost "the timed-out provider outcome remains uncertain"
    Expect.equal (scalarText agent "SELECT status FROM model_attempts;") "lost" "the timeout is durable"

    let failure =
        Status.read statusLimits stateLimits (Instant 1000L) agent
        |> requireOk "status after model timeout"
        |> StatusSnapshot.rejectedModelCalls
        |> StatusPage.items
        |> List.exactlyOne

    Expect.equal
        (StatusItem.detail failure)
        (Some "model call exceeded its time limit")
        "status exposes the enforced timeout"

let ``authorized call found after restart becomes lost and is never resent`` () =
    let directory, agent = createAgent ()
    let event = admit agent "message-3" "crash before response" (Instant 30L)
    let modelContext = context agent event

    let call =
        ModelCall.record stateLimits callCapacity agent (Instant 31L) modelContext
        |> requireOk "call record"
        |> ModelCallRecord.call

    let firstDispatcher = acquireDispatcher agent "model-crash"

    AuthorityGate.authorizeModel firstDispatcher call binding (Instant 32L)
    |> requireOk "attempt authorization"
    |> ignore

    fenceDispatcher firstDispatcher

    let reopened = Agent.openExisting directory |> requireOk "agent reopen"
    let mutable sent = false

    let model =
        ModelAdapter.create binding (fun _ _ ->
            sent <- true
            Task.FromResult(ModelOutcome.Returned(Utf8.encode "must not send", None)))

    let result =
        withDispatcher reopened "model-recovery" (fun dispatcher ->
            Loop.advance
                loopLimits
                (clock ())
                (fun _ _ -> Ok(replyProposal "no"))
                dispatcher
                model
                None
                modelContext
                CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    Expect.equal result LoopResult.ModelLost "an authorized unknown outcome is settled as lost"
    Expect.isFalse sent "recovery never redispatches an uncertain provider attempt"
    Expect.equal (scalarText reopened "SELECT status FROM model_attempts;") "lost" "the lost outcome is durable"

    Expect.equal
        (scalarInt64 reopened "SELECT COUNT(*) FROM events WHERE status = 'pending';")
        1L
        "the event remains pending"

let ``lost provider work settles worst-case spend before retry admission`` () =
    let _, agent = createAgent ()

    let event =
        admit agent "message-resource-loss" "lose one charged response" (Instant 35L)

    let modelContext = context agent event

    let constrainedResources =
        ModelResourceLimits.tryCreate
            (resourceLimit 100_000_000L 0L)
            (resourceLimit 2000L 0L)
            (resourceLimit 1L 0L)
            (resourceLimit 10L 0L)
            1000L
            10L
            2L
        |> requireOk "constrained model resources"

    let constrainedCapacity =
        ModelCallCapacity.tryCreate 10_000_000L constrainedResources
        |> requireOk "constrained model-call capacity"

    let constrainedLoop =
        LoopLimits.tryCreate stateLimits constrainedCapacity 100_000L 1024L
        |> requireOk "constrained loop limits"

    let mutable sends = 0

    let model =
        ModelAdapter.create binding (fun _ _ ->
            sends <- sends + 1
            Task.FromResult(ModelOutcome.Lost(diagnostic "provider result was lost", None)))

    let first, second =
        withDispatcher agent "model-resource-loss" (fun dispatcher ->
            let advance () =
                Loop.advance
                    constrainedLoop
                    (clock ())
                    (fun _ _ -> Ok(replyProposal "must not commit"))
                    dispatcher
                    model
                    None
                    modelContext
                    CancellationToken.None
                |> Async.AwaitTask
                |> Async.RunSynchronously

            advance (), advance ())

    Expect.equal first LoopResult.ModelLost "the unknown provider outcome remains explicit"

    match second with
    | LoopResult.RuntimeFailure(LoopFailure.ModelCall { reason = ModelCallFailure.ResourceExhausted ResourceKind.Spend }) ->
        ()
    | other -> failtestf "expected spend exhaustion before retry IO, got %A" other

    Expect.equal sends 1 "the exhausted retry never reaches provider IO"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM model_calls;") 1L "the refused retry leaves no call row"

    let spend =
        Resources.snapshot agent
        |> requireOk "resource snapshot"
        |> List.find (ResourceSnapshot.kind >> (=) ResourceKind.Spend)

    Expect.equal (ResourceSnapshot.consumed spend) 10L "lost spend settles at the reserved maximum"
    Expect.equal (ResourceSnapshot.ordinaryReserved spend) 0L "the lost call releases its reservation"
    Expect.equal (ResourceSnapshot.recoveryReserved spend) 0L "the refused retry reserves nothing"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM events WHERE status = 'pending';")
        1L
        "resource exhaustion preserves the pending work"

let ``invalid returned proposal changes no semantic state`` () =
    let _, agent = createAgent ()
    let event = admit agent "message-4" "invalid proposal" (Instant 40L)
    let modelContext = context agent event

    let model =
        ModelAdapter.create binding (fun _ _ ->
            Task.FromResult(ModelOutcome.Returned(Utf8.encode "not a proposal", None)))

    let result =
        withDispatcher agent "invalid-proposal" (fun dispatcher ->
            Loop.advance
                loopLimits
                (clock ())
                (fun _ _ -> Error(diagnostic "invalid proposal"))
                dispatcher
                model
                None
                modelContext
                CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    Expect.equal result LoopResult.InvalidProposal "decode failure is explicit"

    Expect.equal
        (scalarText agent "SELECT status FROM model_attempts;")
        "returned"
        "the exact response remains recorded"

    Expect.equal (scalarText agent "SELECT status FROM model_calls;") "rejected" "the invalid proposal closes the call"

    Expect.equal
        (scalarInt64 agent "SELECT COUNT(*) FROM events WHERE status = 'pending';")
        1L
        "the event remains pending"

    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM actions;") 0L "invalid output creates no action"

    let rejection =
        Status.read statusLimits stateLimits (Instant 1000L) agent
        |> requireOk "status after invalid proposal"
        |> StatusSnapshot.rejectedModelCalls
        |> StatusPage.items
        |> List.exactlyOne

    Expect.equal (StatusItem.state rejection) "rejected" "status distinguishes a rejected returned proposal"
    Expect.equal (StatusItem.detail rejection) (Some "invalid proposal") "status exposes the proposal rejection"

let ``delivery with an unknown outcome is never resent after restart`` () =
    let directory, agent = createAgent ()
    let event = admit agent "message-5" "recover delivery" (Instant 50L)
    let modelContext = context agent event

    let model =
        ModelAdapter.create binding (fun _ _ -> Task.FromResult(ModelOutcome.Returned(Utf8.encode "reply", None)))

    let attempts = ResizeArray<ActionId>()

    let failingOutput =
        outputAdapter (fun request _ ->
            let delivery = OutputRequest.delivery request
            attempts.Add(ReplyDelivery.id delivery)
            Task.FromException(IOException "simulated output loss"))

    let first =
        withDispatcher agent "delivery-failure" (fun dispatcher ->
            Loop.advance
                loopLimits
                (clock ())
                (fun _ _ -> Ok(replyProposal "recoverable"))
                dispatcher
                model
                (Some failingOutput)
                modelContext
                CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    let reply =
        match first with
        | LoopResult.Committed(_, ReplyDispatch.Uncertain id) -> id
        | other -> failtestf "expected one uncertain committed reply, got %A" other

    Expect.equal (List.ofSeq attempts) [ reply ] "the first call may already have produced the external effect"

    Expect.equal
        (scalarText agent "SELECT invocation_outcome FROM action_changes WHERE kind = 'invocation';")
        "uncertain"
        "an exception after output IO starts has an uncertain outcome"

    Expect.equal (scalarText agent "SELECT status FROM actions;") "open" "the uncertain reply remains visible"

    let uncertain =
        Status.read statusLimits stateLimits (Instant 1000L) agent
        |> requireOk "status after uncertain reply"
        |> StatusSnapshot.uncertainOutcomes
        |> StatusPage.items
        |> List.exactlyOne

    Expect.equal (StatusItem.identity uncertain) (ActionId.toText reply) "status identifies the uncertain reply"
    Expect.equal (StatusItem.state uncertain) "uncertain" "status classifies the reply outcome"
    Expect.equal (StatusItem.detail uncertain) (Some "simulated output loss") "status exposes its diagnostic"

    let reopened = Agent.openExisting directory |> requireOk "agent reopen"

    let output =
        outputAdapter (fun request _ ->
            let delivery = OutputRequest.delivery request
            attempts.Add(ReplyDelivery.id delivery)
            Task.CompletedTask)

    let recovered =
        withDispatcher reopened "reply-recovery" (fun dispatcher ->
            ReplyDispatcher.deliverAction loopLimits (clock ()) dispatcher output reply CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    Expect.equal recovered (ReplyDispatch.Uncertain reply) "recovery preserves the unknown outcome"
    Expect.equal (List.ofSeq attempts) [ reply ] "recovery never repeats output with an unknown outcome"

    Expect.equal (scalarText reopened "SELECT status FROM actions;") "open" "recovery keeps the reply open"

    Expect.equal
        (scalarInt64 reopened "SELECT COUNT(*) FROM transitions;")
        1L
        "reply recovery never repeats the model transition"

let ``reply authorization uses the current restriction before output IO`` () =
    let _, agent = createAgent ()

    let event =
        admit agent "message-output-revoked" "do not bypass output authority" (Instant 60L)

    let modelContext = context agent event

    let model =
        ModelAdapter.create binding (fun _ _ -> Task.FromResult(ModelOutcome.Returned(Utf8.encode "reply", None)))

    let mutable outputCalls = 0

    let output =
        outputAdapter (fun _ _ ->
            outputCalls <- outputCalls + 1
            Task.CompletedTask)

    let decode _ _ =
        AuthorityGate.setRestriction agent "test-output" RestrictionDecision.Revoked modelPolicyDigest (Instant 95L)
        |> requireOk "revoke output restriction"
        |> ignore

        Ok(replyProposal "held reply")

    let first =
        withDispatcher agent "revoked-output" (fun dispatcher ->
            Loop.advance
                loopLimits
                (clock ())
                decode
                dispatcher
                model
                (Some output)
                modelContext
                CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    let reply =
        match first with
        | LoopResult.Committed(_, ReplyDispatch.Unsent id) -> id
        | other -> failtestf "expected a committed reply held before output IO, got %A" other

    Expect.equal outputCalls 0 "revoked output authority prevents adapter IO"
    Expect.equal (scalarInt64 agent "SELECT COUNT(*) FROM action_attempts;") 0L "revocation prevents authorization"
    Expect.equal (scalarText agent "SELECT status FROM actions;") "recorded" "the unsent reply remains retryable"

    let recovered =
        withDispatcher agent "allowed-output" (fun dispatcher ->
            let recoveredOutput =
                outputAdapter (fun request _ ->
                    outputCalls <- outputCalls + 1
                    let authorization = request |> OutputRequest.attempt |> ActionAttempt.authorization

                    Expect.equal
                        (DispatchAuthorization.restrictionRevision authorization)
                        3L
                        "retry authorization uses the new allowed revision"

                    Expect.equal
                        (DispatchAuthorization.restrictionDigest authorization)
                        outputPolicyDigest
                        "retry authorization uses the new allowed policy"

                    Task.CompletedTask)

            ReplyDispatcher.deliverAction loopLimits (clock ()) dispatcher recoveredOutput reply CancellationToken.None
            |> Async.AwaitTask
            |> Async.RunSynchronously)

    Expect.equal recovered (ReplyDispatch.Delivered reply) "the reply sends after authority is explicitly allowed"
    Expect.equal outputCalls 1 "only the authorized retry reaches output IO"
    Expect.equal (scalarText agent "SELECT status FROM actions;") "delivered" "the authorized retry closes the reply"

let ``reply attempt timeout does not depend on adapter cancellation cooperation`` () =
    let _, agent = createAgent ()
    let event = admit agent "message-output-timeout" "bound output time" (Instant 70L)
    let modelContext = context agent event

    let release =
        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let model =
        ModelAdapter.create binding (fun _ _ -> Task.FromResult(ModelOutcome.Returned(Utf8.encode "reply", None)))

    let boundedPolicy = outputPolicyWithAttemptTimeout 25L

    let output = OutputAdapter.create boundedPolicy (fun _ _ -> release.Task :> Task)

    let dispatcher = acquireDispatcher agent "timed-output"

    let advance =
        Loop.advance
            loopLimits
            (clock ())
            (fun _ _ -> Ok(replyProposal "bounded reply"))
            dispatcher
            model
            (Some output)
            modelContext
            CancellationToken.None

    let winner =
        Task.WhenAny(advance :> Task, Task.Delay(TimeSpan.FromSeconds 2.0))
        |> fun pending -> pending.GetAwaiter().GetResult()

    let completedInTime = Object.ReferenceEquals(winner, advance)
    release.TrySetResult(()) |> ignore
    let result = advance.GetAwaiter().GetResult()
    fenceDispatcher dispatcher

    Expect.isTrue completedInTime "the runtime enforces the deadline even when the adapter ignores cancellation"

    match result with
    | LoopResult.Committed(_, ReplyDispatch.Uncertain _) -> ()
    | other -> failtestf "expected a timed-out uncertain reply, got %A" other

    Expect.equal
        (scalarText agent "SELECT invocation_outcome FROM action_changes WHERE kind = 'invocation';")
        "uncertain"
        "the timeout records an uncertain external outcome"

    let uncertain =
        Status.read statusLimits stateLimits (Instant 1000L) agent
        |> requireOk "status after output timeout"
        |> StatusSnapshot.uncertainOutcomes
        |> StatusPage.items
        |> List.exactlyOne

    Expect.equal
        (StatusItem.detail uncertain)
        (Some "reply delivery exceeded its time limit")
        "status exposes the enforced timeout"

let tests =
    testList
        "Galatea.Runtime.LoopTests"
        [ testList
              "unit"
              [ testCase
                    "transition storage failure remains a runtime failure"
                    ``transition storage failure remains a runtime failure`` ]
          testList
              "e2e"
              [ testCase
                    "model IO follows durable authorization and reply delivery follows commit"
                    ``model IO follows durable authorization and reply delivery follows commit``
                testCase
                    "model failure records the attempt and leaves the event pending"
                    ``model failure records the attempt and leaves the event pending``
                testCase
                    "model exception stays lost and fencing waits for its durable observation"
                    ``model exception stays lost and fencing waits for its durable observation``
                testCase
                    "model attempt timeout does not depend on adapter cancellation cooperation"
                    ``model attempt timeout does not depend on adapter cancellation cooperation``
                testCase
                    "authorized call found after restart becomes lost and is never resent"
                    ``authorized call found after restart becomes lost and is never resent``
                testCase
                    "lost provider work settles worst-case spend before retry admission"
                    ``lost provider work settles worst-case spend before retry admission``
                testCase
                    "invalid returned proposal changes no semantic state"
                    ``invalid returned proposal changes no semantic state``
                testCase
                    "delivery with an unknown outcome is never resent after restart"
                    ``delivery with an unknown outcome is never resent after restart``
                testCase
                    "reply authorization uses the current restriction before output IO"
                    ``reply authorization uses the current restriction before output IO``
                testCase
                    "reply attempt timeout does not depend on adapter cancellation cooperation"
                    ``reply attempt timeout does not depend on adapter cancellation cooperation`` ] ]
