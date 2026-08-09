module Galatea.App.ShellTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open System.Text.Json.Nodes
open System.Threading
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private tempRoot () =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-shell-test-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory root |> ignore
    root

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 65_536L
      maxPreviewUtf8Bytes = 1024L }

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 32 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private resourceLimit maximum protectedUnits =
    ResourceLimit.tryCreate maximum protectedUnits |> requireOk "resource limit"

let private modelResources =
    ModelResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
        8L
    |> requireOk "model resources"

let private actionResources =
    ActionResourceLimits.tryCreate
        (resourceLimit 100_000_000L 1_000_000L)
        (resourceLimit 3_600_000L 600_000L)
        (resourceLimit 100L 16L)
        (resourceLimit 100_000_000L 1_000_000L)
        60_000L
        100_000L
    |> requireOk "action resources"

let private attemptLimits =
    ActionAttemptLimits.tryCreate 8192L 4096L 3L 3L
    |> requireOk "action attempt limits"

let private reservation =
    ActionReservation.tryCreate 65_536L 16_384L 16_384L
    |> requireOk "action reservation"

let private localLimits =
    LocalFileLimits.tryCreate 4096L 1024L 256 65_536L 512 16 512L 8 32 65_536L
    |> requireOk "local limits"

let private workerLimits retainedOutput observation =
    ShellWorkerLimits.tryCreate 4096L 4096L retainedOutput observation 5000 60_000L 32L 32
    |> requireOk "shell worker limits"

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private createAgent directory workingDirectory =
    let creation: AgentCreation =
        { seed = exact 4096L "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank workingDirectory
          createdAt = Instant 1L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private inputSource =
    EventSource.tryCreate "test-ingress" "shell" None |> requireOk "event source"

let private admitInput agent =
    let occurrence: EventOccurrence =
        { upstreamIdentity =
            UpstreamIdentity.tryCreate ("shell-input-" + Guid.NewGuid().ToString("N"))
            |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = inputSource
          kind = EventKind.Input
          content = [ AgentContent.Text(exact 4096L "control the command") ]
          admittedAt = Instant 10L }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private contract registry =
    ToolRegistry.publications registry
    |> List.exactlyOne
    |> ToolPublication.contract

let private context agent registry event =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let capabilities =
        ToolRegistry.capabilities registry
        |> ContextCapabilities.create Revision.initial

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "shell-limit" |> requireOk "limit name"))
            Revision.initial
            (content "shell work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered shell context")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

    let request =
        ContextRequest.tryCreate
            1
            (content "control one shell session")
            (content "return one unconditional tool action")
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
    |> requireOk "model context"

let private commitAction agent registry event input =
    let call =
        ModelCall.record
            stateLimits
            (ModelCallCapacity.tryCreate 10_000_000L modelResources
             |> requireOk "model-call capacity")
            agent
            (Instant 11L)
            (context agent registry event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let proposal =
        Proposal.tryCreate
            { maxStateChanges = 0; maxActions = 1 }
            []
            [ ToolRequest.create (contract registry) (content input) |> ActionIntent.ToolCall ]
        |> requireOk "proposal"

    TransitionCommit.commit stateLimits (Instant 12L) call proposal
    |> requireOk "transition commit"
    |> ValidatedTransition.actions
    |> List.exactlyOne
    |> ValidatedAction.id

let private acquire agent =
    Dispatcher.acquire
        agent
        (DispatcherOwner.tryCreate ("shell-test-" + Guid.NewGuid().ToString("N"))
         |> requireOk "dispatcher owner")
        CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private dispatch dispatcher registry action timestamp =
    let binding =
        ToolRegistry.resolve (contract registry) registry
        |> Option.defaultWith (fun () -> failtest "shell has no binding")

    ToolDispatch.execute contentLimits (fun () -> Instant timestamp) dispatcher binding action CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "shell dispatch"

let private pendingOperationEvent agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false
    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT event_id FROM events WHERE kind = 'operation_change' AND status = 'pending' ORDER BY admission_position LIMIT 1;"

    let eventId =
        match command.ExecuteScalar() with
        | :? string as value -> EventId.tryParse value |> requireOk "operation event identity"
        | _ -> failtest "shell did not create an operation event"

    State.readPending stateLimits agent eventId
    |> requireOk "operation event"
    |> PendingState.event

let private resultFor agent event =
    match AgentEvent.content event with
    | AgentContent.Text metadata :: tail ->
        use document = JsonDocument.Parse(ExactText.value metadata)
        let root = document.RootElement.Clone()

        let output =
            match tail with
            | [] -> [||]
            | [ AgentContent.Text text ] -> Utf8.encode (ExactText.value text)
            | [ AgentContent.Reference reference ] ->
                Content.read contentLimits.maxReferencedBytes (Agent.store agent) reference
                |> requireOk "shell referenced output"
            | value -> failtestf "unexpected shell result tail: %A" value

        root, output
    | value -> failtestf "unexpected shell result: %A" value

let private json (fields: (string * JsonNode) list) =
    let root = JsonObject()

    for name, value in fields do
        root[name] <- value

    root.ToJsonString()

let private registry workerLimits authority agent =
    let registration =
        Shell.create
            workerLimits
            stateLimits
            localLimits
            authority
            (fun () -> Instant 25L)
            agent
            attemptLimits
            actionResources
            reservation
        |> requireOk "shell registration"

    ToolRegistry.tryCreate
        (ToolPublicationLimits.tryCreate 2048L 16_384L |> requireOk "publication limits")
        1
        [ registration ]
    |> requireOk "shell registry"

let ``shell uses exact input and the same durable session after adapter restart`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the first durable shell adapter is Linux-only"

    let root = tempRoot ()
    let work = Path.Combine(root, "work")
    Directory.CreateDirectory work |> ignore
    let agentDirectory = Path.Combine(tempRoot (), "agent")
    let agent = createAgent agentDirectory work

    let localAuthority =
        LocalAuthority.tryCreate root [ agentDirectory ] |> requireOk "local authority"

    let shellAuthority =
        ShellAuthority.tryCreate "/bin/sh" [ "-c" ] localAuthority
        |> requireOk "shell authority"

    let initialRegistry = registry (workerLimits 4096L 2048) shellAuthority agent

    AuthorityGate.setRestriction
        agent
        Shell.authority
        RestrictionDecision.Allowed
        (ContentDigest.compute 256L (Utf8.encode "shell-policy")
         |> requireOk "policy digest")
        (Instant 20L)
    |> requireOk "shell authority restriction"
    |> ignore

    let dispatcher = acquire agent

    try
        let inputEvent = admitInput agent

        let terminalInput =
            json
                [ "operation", JsonValue.Create "run"
                  "command", JsonValue.Create "printf unreachable"
                  "terminal", JsonValue.Create true ]

        let terminalAction = commitAction agent initialRegistry inputEvent terminalInput

        let terminalState =
            dispatch dispatcher initialRegistry terminalAction 21L
            |> ToolDispatchResult.state

        Expect.equal
            (ActionState.invocation terminalState)
            (Some InvocationOutcome.Refused)
            "unavailable PTY mode is refused before launch"

        let terminalEvent = pendingOperationEvent agent

        let runInput =
            json
                [ "operation", JsonValue.Create "run"
                  "command", JsonValue.Create "IFS= read -r line; printf 'got:%s' \"$line\"; sleep 30"
                  "wait_ms", JsonValue.Create 100 ]

        let runAction = commitAction agent initialRegistry terminalEvent runInput

        let runState =
            dispatch dispatcher initialRegistry runAction 22L |> ToolDispatchResult.state

        Expect.equal
            (ActionState.invocation runState)
            (Some InvocationOutcome.Returned)
            "a running command returns its stable session"

        Expect.equal
            (ActionState.settlement runState)
            (Some EffectSettlement.MayStillRun)
            "the running command remains open"

        let runEvent = pendingOperationEvent agent
        let runMetadata, _ = resultFor agent runEvent
        let session = runMetadata.GetProperty("session").GetString()
        Expect.equal (runMetadata.GetProperty("command_state").GetString()) "running" "run reports running"

        let restartedRegistry = registry (workerLimits 4096L 2048) shellAuthority agent

        Expect.equal
            (contract restartedRegistry)
            (contract initialRegistry)
            "rebuilding the adapter preserves the exact tool contract"

        let interactInput =
            json
                [ "operation", JsonValue.Create "interact"
                  "session", JsonValue.Create session
                  "input", JsonValue.Create "hello\n"
                  "wait_ms", JsonValue.Create 1000 ]

        let interactAction = commitAction agent restartedRegistry runEvent interactInput

        let interactState =
            dispatch dispatcher restartedRegistry interactAction 23L
            |> ToolDispatchResult.state

        Expect.equal
            (ActionState.settlement interactState)
            (Some EffectSettlement.ProvenStopped)
            "acknowledged input is not itself left running"

        let interactEvent = pendingOperationEvent agent
        let interactMetadata, interactOutput = resultFor agent interactEvent

        Expect.equal
            (Utf8.decode interactOutput)
            "got:hello"
            "input bytes include exactly the supplied newline and no implicit bytes"

        Expect.equal
            (interactMetadata.GetProperty("session").GetString())
            session
            "the rebuilt adapter reconnects to the same stable session"

        let terminateInput =
            json
                [ "operation", JsonValue.Create "terminate"
                  "session", JsonValue.Create session
                  "wait_ms", JsonValue.Create 3000 ]

        let terminateAction =
            commitAction agent restartedRegistry interactEvent terminateInput

        let terminateState =
            dispatch dispatcher restartedRegistry terminateAction 24L
            |> ToolDispatchResult.state

        Expect.equal
            (ActionState.settlement terminateState)
            (Some EffectSettlement.ProvenStopped)
            "termination proves the owned process set stopped"

        let terminateEvent = pendingOperationEvent agent
        let terminateMetadata, _ = resultFor agent terminateEvent

        Expect.equal
            (terminateMetadata.GetProperty("command_state").GetString())
            "terminated"
            "termination is visible in the result"

        Expect.isTrue
            (terminateMetadata.GetProperty("ownership_complete").GetBoolean())
            "the adapter records complete process ownership"

        let settledRun =
            Operations.openState contentLimits agent runAction
            |> requireOk "settled run action"

        Expect.equal
            (ActionState.settlement settledRun)
            (Some EffectSettlement.ProvenStopped)
            "terminal session evidence releases the original broad run action"
    finally
        Dispatcher.fence dispatcher
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "dispatcher fence"

let private actionId value =
    ActionId.derive [ value ] |> requireOk "action identity"

let private start (backend: ShellWorker.Backend) (action: ActionId) (command: string) (waitMilliseconds: int) =
    backend.StartAsync(action, Directory.GetCurrentDirectory(), command, waitMilliseconds, CancellationToken.None)
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "worker start"

let private readPids root session =
    let path = Path.Combine(root, session, "state.json")
    let elapsed = Stopwatch.StartNew()
    let mutable result = None

    while result.IsNone && elapsed.Elapsed < TimeSpan.FromSeconds 3.0 do
        try
            use document = JsonDocument.Parse(File.ReadAllBytes path)
            let state = document.RootElement
            let worker = state.GetProperty("worker_pid").GetInt32()

            match state.TryGetProperty "child_pid" with
            | true, child when worker > 0 -> result <- Some(worker, child.GetInt32())
            | _ -> Thread.Sleep 20
        with
        | :? IOException
        | :? JsonException -> Thread.Sleep 20

    result
    |> Option.defaultWith (fun () -> failtest "worker identities were not published")

let ``worker records bounded loss owns detached work and reports supervisor loss`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the first durable shell adapter is Linux-only"

    let root = tempRoot ()
    let work = Path.Combine(root, "work")
    Directory.CreateDirectory work |> ignore
    let agent = createAgent (Path.Combine(tempRoot (), "agent")) work

    let backend limits name =
        ShellWorker.Backend(Path.Combine(root, name), "/bin/sh", [ "-c" ], limits, contentLimits, agent)

    let bounded = backend (workerLimits 16L 16) "bounded"

    let truncated =
        start bounded (actionId "bounded-output") "printf abcdefghijklmnopqrstuvwxyz" 3000

    Expect.equal
        (ShellSnapshot.output truncated |> Utf8.decode)
        "abcdefghijklmnop"
        "the durable prefix respects the byte bound"

    match ShellSnapshot.captureState truncated with
    | ShellCaptureState.Incomplete(16L, reason) ->
        Expect.stringContains reason "limit" "capture loss explains the first omitted byte"
    | state -> failtestf "bounded output did not record explicit loss: %A" state

    let detached = backend (workerLimits 1024L 1024) "detached"

    let escaped =
        start
            detached
            (actionId "detached-output-owner")
            "setsid /bin/sh -c 'exec </dev/null >/dev/null 2>&1; sleep 1' &"
            100

    Expect.equal
        (ShellSnapshot.commandState escaped)
        ShellCommandState.Running
        "a detached descendant remains owned after the interpreter and pipes exit"

    Expect.isFalse (ShellSnapshot.ownershipComplete escaped) "live detached work remains may-still-run"

    let completed =
        detached.InteractAsync(
            actionId "detached-output-poll",
            ShellSnapshot.session escaped,
            None,
            false,
            3000,
            CancellationToken.None
        )
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "detached worker completion"

    Expect.equal
        (ShellSnapshot.commandState completed)
        (ShellCommandState.Exited 0)
        "the root exit is reported after every owned descendant stops"

    Expect.isTrue (ShellSnapshot.ownershipComplete completed) "complete descendant ownership proves settlement"

    let lostRoot = Path.Combine(root, "lost")
    let lost = backend (workerLimits 1024L 1024) "lost"
    let running = start lost (actionId "lost-worker") "sleep 30" 0
    let workerPid, childPid = readPids lostRoot (ShellSnapshot.session running)

    try
        use worker = Process.GetProcessById workerPid
        worker.Kill()
        worker.WaitForExit()

        match lost.Inspect(ShellSnapshot.session running) with
        | Ok(ShellCommandState.Lost reason, _, false) ->
            Expect.stringContains reason "unavailable" "worker identity loss remains explicit"
        | state -> failtestf "lost supervisor was not reported honestly: %A" state
    finally
        try
            use child = Process.GetProcessById childPid
            child.Kill true
            child.WaitForExit()
        with :? ArgumentException ->
            ()

let ``recovery reconnects to the authorized session without replacement`` () =
    if not (OperatingSystem.IsLinux()) then
        skiptest "the first durable shell adapter is Linux-only"

    let root = tempRoot ()
    let work = Path.Combine(root, "work")
    Directory.CreateDirectory work |> ignore
    let agentDirectory = Path.Combine(tempRoot (), "agent")
    let agent = createAgent agentDirectory work

    let localAuthority =
        LocalAuthority.tryCreate root [ agentDirectory ] |> requireOk "local authority"

    let shellAuthority =
        ShellAuthority.tryCreate "/bin/sh" [ "-c" ] localAuthority
        |> requireOk "shell authority"

    let limits = workerLimits 4096L 2048
    let initialRegistry = registry limits shellAuthority agent

    AuthorityGate.setRestriction
        agent
        Shell.authority
        RestrictionDecision.Allowed
        (ContentDigest.compute 256L (Utf8.encode "shell-recovery-policy")
         |> requireOk "policy digest")
        (Instant 20L)
    |> requireOk "shell authority restriction"
    |> ignore

    let dispatcher = acquire agent

    let sessionRoot =
        Path.Combine(Store.directoryPath (Agent.store agent), "shell-sessions")

    let backend =
        ShellWorker.Backend(sessionRoot, "/bin/sh", [ "-c" ], limits, contentLimits, agent)

    let mutable runningSession = None

    try
        let runInput =
            json
                [ "operation", JsonValue.Create "run"
                  "command", JsonValue.Create "sleep 30"
                  "wait_ms", JsonValue.Create 0 ]

        let action = commitAction agent initialRegistry (admitInput agent) runInput

        let binding =
            ToolRegistry.resolve (contract initialRegistry) initialRegistry
            |> Option.defaultWith (fun () -> failtest "shell has no binding")

        let policy = binding |> ToolBinding.contract |> ToolContract.policy

        let attempt =
            AuthorityGate.authorizeAction contentLimits dispatcher action (ToolPolicy.attemptSpec (Instant 21L) policy)
            |> requireOk "shell authorization"
            |> ActionAttemptRecord.attempt

        let running =
            let sendLease =
                Dispatcher.beginSend dispatcher (ActionAttempt.authorization attempt)
                |> requireOk "shell send lease"

            use _sendLease = sendLease
            start backend action "sleep 30" 0

        let session = ShellSnapshot.session running
        runningSession <- Some session

        let restartedRegistry = registry limits shellAuthority agent
        let recoveryRequired = dispatch dispatcher restartedRegistry action 22L

        match recoveryRequired with
        | ToolDispatchResult.RecoveryRequired _ -> ()
        | result -> failtestf "existing attempt did not require recovery: %A" result

        let restartedBinding =
            ToolRegistry.resolve (contract restartedRegistry) restartedRegistry
            |> Option.defaultWith (fun () -> failtest "restarted shell has no binding")

        let recovered =
            ToolDispatch.recover
                contentLimits
                (fun () -> Instant 23L)
                dispatcher
                restartedBinding
                action
                CancellationToken.None
            |> fun work -> work.GetAwaiter().GetResult()
            |> requireOk "shell recovery"

        match recovered with
        | ToolDispatchResult.RecoveryPending state ->
            Expect.equal
                (ActionState.settlement state)
                (Some EffectSettlement.MayStillRun)
                "the same live process remains pending"
        | result -> failtestf "running recovery had the wrong result: %A" result

        Expect.equal
            (Directory.EnumerateDirectories(sessionRoot, "session_*") |> Seq.length)
            1
            "recovery never launches a replacement session"

        Expect.equal
            session
            (ShellWorker.deriveSession action)
            "recovery addresses the session derived from the original action"
    finally
        runningSession
        |> Option.iter (fun session ->
            backend.TerminateAsync(actionId ("recovery-cleanup-" + session), session, 3000, CancellationToken.None)
            |> fun work -> work.GetAwaiter().GetResult()
            |> ignore)

        Dispatcher.fence dispatcher
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "dispatcher fence"

let tests =
    testList
        "Galatea.App.ShellTests"
        [ testList
              "integration"
              [ testCase
                    "shell uses exact input and the same durable session after adapter restart"
                    ``shell uses exact input and the same durable session after adapter restart``
                testCase
                    "worker records bounded loss owns detached work and reports supervisor loss"
                    ``worker records bounded loss owns detached work and reports supervisor loss``
                testCase
                    "recovery reconnects to the authorized session without replacement"
                    ``recovery reconnects to the authorized session without replacement`` ] ]
