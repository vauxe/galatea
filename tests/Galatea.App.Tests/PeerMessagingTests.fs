module Galatea.App.PeerMessagingTests

open System
open System.Globalization
open System.IO
open System.IO.Pipelines
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App
open Galatea.Core
open Galatea.Runtime
open Microsoft.Data.Sqlite

let private requireOk label =
    function
    | Ok value -> value
    | Error failure -> failtestf "%s failed: %A" label failure

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    StateContent.tryCreate contentLimits [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> requireOk "state content"

let private contentText value =
    value
    |> StateContent.content
    |> List.choose (function
        | AgentContent.Text text -> Some(ExactText.value text)
        | AgentContent.Media _
        | AgentContent.Reference _ -> None)
    |> String.concat "\n"

let private digest value =
    ContentDigest.compute 4096L (Utf8.encode value) |> requireOk "digest"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 64 16 30_000_000L 500_000L
    |> requireOk "admission limits"

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 16
    |> requireOk "state limits"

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
        16L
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

let private callCapacity =
    ModelCallCapacity.tryCreate 20_000_000L modelResources
    |> requireOk "model-call capacity"

let private contextCapacity =
    ContextCapacity.tryCreate 2_000_000L 500_000L 250_000L 250_000L 64
    |> requireOk "context capacity"

let private attemptLimits =
    ActionAttemptLimits.tryCreate 8192L 4096L 0L 3L
    |> requireOk "action-attempt limits"

let private reservation =
    ActionReservation.tryCreate 65_536L 16_384L 16_384L
    |> requireOk "action reservation"

let private publicationLimits =
    ToolPublicationLimits.tryCreate 4096L 16_384L |> requireOk "publication limits"

let private createAgentDirectory (label: string) (seed: string) (config: string) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-peer-message-test-" + label + "-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore
    File.WriteAllText(Path.Combine(directory, "config.json"), config)
    File.WriteAllText(Path.Combine(directory, "seed.md"), seed)

    let creation: AgentCreation =
        { seed = exact 4096L seed
          seedSource = nonBlank (Path.Combine(directory, "seed.md"))
          defaultWorkingDirectory = nonBlank directory
          createdAt = Instant 1L
          contentLimits = contentLimits }

    let agent =
        Agent.create (Path.Combine(directory, "store")) creation
        |> requireOk ("create " + label)

    directory, agent

let private loadConfig directory =
    AgentDirectory.select directory
    |> requireOk "select agent directory"
    |> AgentDirectory.loadConfig
    |> requireOk "load agent config"

let private configDigest config =
    config
    |> AgentConfig.text
    |> ExactText.value
    |> Utf8.encode
    |> fun bytes -> ContentDigest.compute bytes.LongLength bytes
    |> requireOk "config digest"

let private acquire label agent =
    let owner = DispatcherOwner.tryCreate label |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private allow agent decision marker at =
    AuthorityGate.setRestriction agent PeerMessaging.authority decision (digest marker) at
    |> requireOk "peer-message restriction"
    |> ignore

let private toolContract registry =
    ToolRegistry.publications registry
    |> List.exactlyOne
    |> ToolPublication.contract

let private binding registry =
    let contract = toolContract registry

    ToolRegistry.resolve contract registry
    |> Option.defaultWith (fun () -> failtest "peer-message binding is missing")

let private emptyPage kind =
    CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

let private context agent registry event =
    let pending =
        State.readPending stateLimits agent (AgentEvent.id event)
        |> requireOk "pending state"

    let required =
        RequiredContextItem.create
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "test_limit" |> requireOk "limit name"))
            Revision.initial
            (content "peer-message test work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    ContextRequest.tryCreate
        1
        (content "send one configured peer message")
        (content "return one explicit message action")
        (PendingState.thread pending)
        (PendingState.views pending)
        (PendingState.event pending)
        (ToolRegistry.capabilities registry
         |> ContextCapabilities.create Revision.initial)
        [ required ]
        policy
        [ emptyPage CandidateKind.Goal
          emptyPage CandidateKind.History
          emptyPage CandidateKind.Memory ]
    |> requireOk "context request"
    |> Context.build contextCapacity
    |> requireOk "model context"

let private commitMessage agent registry event peer message at =
    let call =
        ModelCall.record stateLimits callCapacity agent at (context agent registry event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let input = JsonSerializer.Serialize {| peer = peer; message = message |} |> content

    Proposal.tryCreate
        { maxStateChanges = 0; maxActions = 1 }
        []
        [ ToolRequest.create (toolContract registry) input |> ActionIntent.ToolCall ]
    |> requireOk "message proposal"
    |> TransitionCommit.commit stateLimits at call
    |> requireOk "message transition"
    |> ValidatedTransition.actions
    |> List.exactlyOne
    |> ValidatedAction.id

let private admitInput agent identity text at =
    let source =
        EventSource.tryCreate "test-ingress" "peer-message" None
        |> requireOk "event source"

    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate identity |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = StateContent.content (content text)
          admittedAt = at }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "input admission"
    |> AdmissionResult.event

let private nextPending agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false

    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()

    command.CommandText <-
        "SELECT event_id FROM events WHERE thread_id = @thread_id AND status = 'pending' ORDER BY admission_position LIMIT 1;"

    command.Parameters.AddWithValue("@thread_id", Agent.defaultThread agent |> ThreadId.toText)
    |> ignore

    match command.ExecuteScalar() with
    | :? string as value ->
        EventId.tryParse value
        |> requireOk "pending event identity"
        |> State.readPending stateLimits agent
        |> requireOk "pending event"
        |> PendingState.event
    | _ -> failtest "expected a pending sender event"

let private pendingCount agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false

    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM events WHERE status = 'pending';"
    Convert.ToInt64(command.ExecuteScalar())

let private acceptedStartupCount agent =
    let builder = SqliteConnectionStringBuilder()
    builder.DataSource <- Store.databasePath (Agent.store agent)
    builder.Mode <- SqliteOpenMode.ReadOnly
    builder.Pooling <- false

    use connection = new SqliteConnection(builder.ToString())
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "SELECT COUNT(*) FROM events WHERE kind = 'startup' AND status = 'accepted';"
    Convert.ToInt64(command.ExecuteScalar())

let private waitUntil timeout condition =
    let deadline = DateTime.UtcNow + timeout

    let rec wait () =
        if condition () then
            true
        elif DateTime.UtcNow >= deadline then
            false
        else
            Thread.Sleep 10
            wait ()

    wait ()

let private execute clock dispatcher registry action =
    ToolDispatch.execute contentLimits clock dispatcher (binding registry) action CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()

let private recover clock dispatcher registry action =
    ToolDispatch.recover contentLimits clock dispatcher (binding registry) action CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "message recovery"
    |> ToolDispatchResult.state

let private authorizeOnly clock dispatcher registry action =
    let policy = binding registry |> ToolBinding.contract |> ToolContract.policy

    AuthorityGate.authorizeAction contentLimits dispatcher action (ToolPolicy.attemptSpec (clock ()) policy)
    |> requireOk "message authorization"
    |> ignore

let ``two stores exchange one deduplicated message and preserve sender uncertainty`` () =
    let receiverDirectory, receiver =
        createAgentDirectory "receiver" "RECEIVER PROFILE" "{}"

    let senderConfig =
        "{\"peers\":{\"reviewer\":{\"agent\":"
        + JsonSerializer.Serialize receiverDirectory
        + "}}}"

    let senderDirectory, sender =
        createAgentDirectory "sender" "SENDER SECRET PROFILE" senderConfig

    let receiverConfig = loadConfig receiverDirectory
    let senderConfigValue = loadConfig senderDirectory

    let peerSpec =
        PeerConfig.parse 4 senderConfigValue
        |> requireOk "peer configuration"
        |> List.exactlyOne

    let peerName = PeerSpec.name peerSpec

    let hostBinding =
        PeerHostBinding.create peerSpec admissionLimits (configDigest receiverConfig)

    let endpoints =
        PeerEndpoints.resolve sender [ hostBinding ] |> requireOk "peer endpoints"

    let registration =
        PeerMessaging.create endpoints (fun () -> Instant 0L) contentLimits attemptLimits actionResources reservation
        |> requireOk "peer-message registration"

    let registry =
        ToolRegistry.tryCreate publicationLimits 4 [ registration ]
        |> requireOk "peer-message registry"

    let mutable tick = 100L

    let clock () =
        tick <- tick + 1L
        Instant tick

    let dispatcher = acquire "peer-message-before-restart" sender
    let mutable firstFenced = false

    try
        allow sender RestrictionDecision.Allowed "peer-policy-1" (clock ())

        let initial =
            admitInput sender "peer-message-e2e" "send evidence to the reviewer" (clock ())

        let firstAction =
            commitMessage sender registry initial "reviewer" "first durable message" (clock ())

        authorizeOnly clock dispatcher registry firstAction

        let firstDelivery =
            PeerMessaging.deliver endpoints firstAction peerName (content "first durable message") (clock ())
            |> requireOk "receiver delivery before sender record"

        Expect.equal
            (PeerDelivery.disposition firstDelivery)
            AdmissionDisposition.Created
            "the receiver durably admits the message before sender acknowledgement"

        Expect.equal (pendingCount receiver) 1L "one receiver event exists"

        fence dispatcher
        firstFenced <- true

        let restartedSender =
            Agent.openExisting (Path.Combine(senderDirectory, "store"))
            |> requireOk "restart sender"

        let restartedReceiver =
            Agent.openExisting (Path.Combine(receiverDirectory, "store"))
            |> requireOk "restart receiver"

        let restartedEndpoints =
            PeerEndpoints.resolve restartedSender [ hostBinding ]
            |> requireOk "restart peer endpoints"

        let restartedRegistration =
            PeerMessaging.create restartedEndpoints clock contentLimits attemptLimits actionResources reservation
            |> requireOk "restart peer-message registration"

        let restartedRegistry =
            ToolRegistry.tryCreate publicationLimits 4 [ restartedRegistration ]
            |> requireOk "restart peer-message registry"

        let restartedDispatcher = acquire "peer-message-after-restart" restartedSender

        try
            let recoveredFirst = recover clock restartedDispatcher restartedRegistry firstAction

            Expect.equal
                (ActionState.invocation recoveredFirst)
                (Some InvocationOutcome.Uncertain)
                "a crash after receiver admission remains uncertain at the sender"

            Expect.equal
                (ActionState.settlement recoveredFirst)
                (Some EffectSettlement.ProvenStopped)
                "deduplicated recovery proves the stable delivery attempt stopped"

            Expect.equal (pendingCount restartedReceiver) 1L "recovery reopens the same receiver event"

            let outageAction =
                commitMessage
                    restartedSender
                    restartedRegistry
                    (nextPending restartedSender)
                    "reviewer"
                    "message after outage"
                    (clock ())

            let storeDirectory = Path.Combine(receiverDirectory, "store")
            let offlineDirectory = Path.Combine(receiverDirectory, "store.offline")

            Directory.Move(storeDirectory, offlineDirectory)

            let outageResult =
                try
                    execute clock restartedDispatcher restartedRegistry outageAction
                    |> requireOk "outage dispatch"
                    |> ToolDispatchResult.state
                finally
                    Directory.Move(offlineDirectory, storeDirectory)

            Expect.equal
                (ActionState.invocation outageResult)
                (Some InvocationOutcome.Uncertain)
                "receiver outage does not invent a refusal proof"

            let recoveredOutage =
                recover clock restartedDispatcher restartedRegistry outageAction

            Expect.equal
                (ActionState.invocation recoveredOutage)
                (Some InvocationOutcome.Uncertain)
                "successful recovery does not rewrite the uncertain invocation"

            Expect.equal
                (ActionState.settlement recoveredOutage)
                (Some EffectSettlement.ProvenStopped)
                "the same stable delivery succeeds after receiver recovery"

            Expect.equal (pendingCount restartedReceiver) 2L "the recovered action adds one message"

            let conflictAction =
                commitMessage
                    restartedSender
                    restartedRegistry
                    (nextPending restartedSender)
                    "reviewer"
                    "intended content"
                    (clock ())

            let conflicting =
                PeerMessaging.deliver
                    restartedEndpoints
                    conflictAction
                    peerName
                    (content "different content")
                    (clock ())
                |> requireOk "conflicting receiver admission"

            let conflictResult =
                execute clock restartedDispatcher restartedRegistry conflictAction
                |> requireOk "conflict dispatch"
                |> ToolDispatchResult.state

            Expect.equal
                (ActionState.invocation conflictResult)
                (Some InvocationOutcome.Uncertain)
                "changed content under one delivery identity remains uncertain"

            let retainedConflict =
                State.readPending stateLimits restartedReceiver (PeerDelivery.event conflicting)
                |> requireOk "conflicting receiver event"
                |> PendingState.event
                |> AgentEvent.content
                |> StateContent.tryCreate contentLimits
                |> requireOk "conflicting event content"

            Expect.equal (contentText retainedConflict) "different content" "the receiver never overwrites an admission"

            let revokedAction =
                commitMessage
                    restartedSender
                    restartedRegistry
                    (nextPending restartedSender)
                    "reviewer"
                    "must not cross revoked authority"
                    (clock ())

            let beforeRevocation = pendingCount restartedReceiver
            allow restartedSender RestrictionDecision.Revoked "peer-policy-2" (clock ())

            match execute clock restartedDispatcher restartedRegistry revokedAction with
            | Error failure ->
                match failure.reason with
                | ToolDispatchFailure.Authority authorityFailure ->
                    Expect.equal authorityFailure.reason AuthorityFailure.Revoked "authority is revoked"
                | other -> failtestf "revoked peer authority returned another failure: %A" other
            | other -> failtestf "revoked peer authority was not enforced: %A" other

            Expect.equal
                (pendingCount restartedReceiver)
                beforeRevocation
                "authority removal prevents receiver admission"

            let receiverSnapshot =
                Agent.readSnapshot contentLimits restartedReceiver
                |> requireOk "receiver snapshot"

            Expect.equal
                (receiverSnapshot.profile |> Profile.content |> contentText)
                "RECEIVER PROFILE"
                "peer delivery shares no sender profile or state"
        finally
            fence restartedDispatcher
    finally
        if not firstFenced then
            fence dispatcher

let ``EOF drains a peer message admitted while the receiver waits`` () =
    let receiverDirectory, receiver =
        createAgentDirectory "wake-receiver" "RECEIVER PROFILE" "{\"model\":{\"kind\":\"stub\"}}"

    let senderConfig =
        "{\"peers\":{\"reviewer\":{\"agent\":"
        + JsonSerializer.Serialize receiverDirectory
        + "}}}"

    let senderDirectory, sender =
        createAgentDirectory "wake-sender" "SENDER PROFILE" senderConfig

    try
        let receiverConfig = loadConfig receiverDirectory
        let senderConfigValue = loadConfig senderDirectory

        let peerSpec =
            PeerConfig.parse 4 senderConfigValue
            |> requireOk "peer configuration"
            |> List.exactlyOne

        let peerName = PeerSpec.name peerSpec

        let endpoints =
            PeerHostBinding.create peerSpec admissionLimits (configDigest receiverConfig)
            |> List.singleton
            |> PeerEndpoints.resolve sender
            |> requireOk "peer endpoints"

        let registration =
            PeerMessaging.create
                endpoints
                (fun () -> Instant 0L)
                contentLimits
                attemptLimits
                actionResources
                reservation
            |> requireOk "peer-message registration"

        let registry =
            ToolRegistry.tryCreate publicationLimits 4 [ registration ]
            |> requireOk "peer-message registry"

        let senderEvent =
            admitInput sender "peer-wake-e2e" "send wake evidence" (Instant 10L)

        let action =
            commitMessage sender registry senderEvent "reviewer" "wake the idle receiver" (Instant 11L)

        let options =
            Cli.parse [| "open"; "--agent"; receiverDirectory |] |> requireOk "receiver CLI"

        let inputPipe = new Pipe()
        use inputReader = inputPipe.Reader.AsStream()
        use stdout = new StringWriter(CultureInfo.InvariantCulture)
        use stderr = new StringWriter(CultureInfo.InvariantCulture)

        let run =
            App.run (Wiring.services ()) receiverDirectory options inputReader stdout stderr CancellationToken.None

        let startupReached =
            waitUntil (TimeSpan.FromSeconds 3.0) (fun () -> acceptedStartupCount receiver = 1L)

        let hostWaiting = startupReached && not run.IsCompleted

        if hostWaiting then
            PeerMessaging.deliver endpoints action peerName (content "wake the idle receiver") (Instant 12L)
            |> requireOk "peer delivery"
            |> ignore

        inputPipe.Writer.Complete()

        run.WaitAsync(TimeSpan.FromSeconds 5.0)
        |> fun work -> work.GetAwaiter().GetResult()
        |> requireOk "receiver run"
        |> ignore

        Expect.isTrue startupReached "the receiver reaches its idle input wait"
        Expect.isTrue hostWaiting "the receiver remains active while stdin is open"
        Expect.equal (pendingCount receiver) 0L "EOF drains peer work committed before input closes"
    finally
        if Directory.Exists senderDirectory then
            Directory.Delete(senderDirectory, true)

        if Directory.Exists receiverDirectory then
            Directory.Delete(receiverDirectory, true)

let tests =
    testList
        "Galatea.App.PeerMessagingTests"
        [ testList
              "e2e"
              [ testCase
                    "two stores exchange one deduplicated message and preserve sender uncertainty"
                    ``two stores exchange one deduplicated message and preserve sender uncertainty``
                testCase
                    "EOF drains a peer message admitted while the receiver waits"
                    ``EOF drains a peer message admitted while the receiver waits`` ] ]
