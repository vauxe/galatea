module Galatea.App.StateToolTests

open System
open System.IO
open System.Text.Json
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

let private contentLimits: ContentLimits =
    { maxParts = 8
      maxInlineUtf8Bytes = 16_384L
      maxReferencedBytes = 1024L * 1024L
      maxPreviewUtf8Bytes = 1024L }

let private stateLimits =
    StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
    |> requireOk "state limits"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 16 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private reminderLimits =
    ReminderLimits.tryCreate admissionLimits 8 1024L |> requireOk "reminder limits"

let private schedulerLimits =
    SchedulerLimits.tryCreate 16 1024L |> requireOk "scheduler limits"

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

let private recallLimits =
    RecallLimits.tryCreate 32 4096L 8 |> requireOk "recall limits"

let private attemptLimits =
    ActionAttemptLimits.tryCreate 8192L 4096L 2L 1L
    |> requireOk "action-attempt limits"

let private reservation =
    ActionReservation.tryCreate 65_536L 16_384L 16_384L
    |> requireOk "action reservation"

let private exact maximum value =
    ExactText.tryCreate maximum value |> requireOk "exact text"

let private nonBlank value =
    exact 4096L value |> NonBlankText.tryCreate |> requireOk "non-blank text"

let private content value =
    [ AgentContent.Text(exact contentLimits.maxInlineUtf8Bytes value) ]
    |> StateContent.tryCreate contentLimits
    |> requireOk "state content"

let private digest value =
    ContentDigest.tryParse (String.replicate 64 value) |> requireOk "content digest"

let private createAgent () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-state-tool-test-" + Guid.NewGuid().ToString("N"))

    let creation: AgentCreation =
        { seed = exact 4096L "Be exact."
          seedSource = nonBlank "/agent/seed.md"
          defaultWorkingDirectory = nonBlank "/workspace"
          createdAt = Instant 1L
          contentLimits = contentLimits }

    Agent.create directory creation |> requireOk "agent creation"

let private source =
    EventSource.tryCreate "test-ingress" "state-tools" None
    |> requireOk "event source"

let private admitInput agent =
    let occurrence: EventOccurrence =
        { upstreamIdentity = UpstreamIdentity.tryCreate "state-tool-input" |> requireOk "upstream identity"
          thread = Agent.defaultThread agent
          source = source
          kind = EventKind.Input
          content = [ AgentContent.Text(exact 4096L "remember this") ]
          admittedAt = Instant 10L }

    Admission.admit admissionLimits agent occurrence
    |> requireOk "event admission"
    |> AdmissionResult.event

let private toolContract name registry =
    ToolRegistry.publications registry
    |> List.find (fun publication ->
        publication
        |> ToolPublication.contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value
        |> fun value -> String.Equals(value, name, StringComparison.Ordinal))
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
            (RequiredContextRef.Limit(ProposalItemName.tryCreate "state-tool-limit" |> requireOk "limit name"))
            Revision.initial
            (content "state tool work is bounded")

    let policy =
        SelectionPolicy.tryCreate
            (nonBlank "ordered current-state prefixes")
            [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
        |> requireOk "selection policy"

    let emptyPage kind =
        CandidatePage.tryCreate 0 kind [] None |> requireOk "empty page"

    let request =
        ContextRequest.tryCreate
            1
            (content "make one explicit transition")
            (content "return an unconditional state tool action")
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

let private commitToolAction agent registry event contract input recordedAt committedAt =
    let call =
        ModelCall.record
            stateLimits
            (ModelCallCapacity.tryCreate 10_000_000L modelResourceLimits
             |> requireOk "model-call capacity")
            agent
            recordedAt
            (context agent registry event)
        |> requireOk "model call"
        |> ModelCallRecord.call

    let proposal =
        Proposal.tryCreate
            { maxStateChanges = 0; maxActions = 1 }
            []
            [ ToolRequest.create contract (content input) |> ActionIntent.ToolCall ]
        |> requireOk "proposal"

    TransitionCommit.commit stateLimits committedAt call proposal
    |> requireOk "transition commit"
    |> ValidatedTransition.actions
    |> List.exactlyOne
    |> ValidatedAction.id

let private pendingHead agent =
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
    | :? string as value -> EventId.tryParse value |> requireOk "pending event identity"
    | _ -> failtest "the thread has no pending operation-change event"

let private openPending agent eventId =
    State.readPending stateLimits agent eventId
    |> requireOk "open pending event"
    |> PendingState.event

let private resultJson event =
    match AgentEvent.content event with
    | [ AgentContent.Text value ] -> JsonDocument.Parse(ExactText.value value)
    | value -> failtestf "unexpected state-tool result content: %A" value

let private acquire agent =
    let owner =
        DispatcherOwner.tryCreate "state-tool-test" |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private dispatch clock dispatcher registry contract action =
    let binding =
        ToolRegistry.resolve contract registry
        |> Option.defaultWith (fun () -> failtest "tool contract has no trusted binding")

    ToolDispatch.execute contentLimits clock dispatcher binding action CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "tool dispatch"

let ``state tools run through the generic action and scheduler path`` () =
    let agent = createAgent ()
    let dispatcher = acquire agent

    try
        AuthorityGate.setRestriction agent StateTools.authority RestrictionDecision.Allowed (digest "c") (Instant 20L)
        |> requireOk "state-tool authority"
        |> ignore

        let mutable time = 100L

        let clock () =
            time <- time + 1L
            Instant time

        let registrations =
            StateTools.create
                reminderLimits
                stateLimits
                statusLimits
                recallLimits
                []
                agent
                dispatcher
                clock
                attemptLimits
                actionResourceLimits
                reservation
            |> requireOk "state-tool registrations"

        let registry =
            ToolRegistry.tryCreate
                (ToolPublicationLimits.tryCreate 1024L 8192L |> requireOk "publication limits")
                4
                registrations
            |> requireOk "state-tool registry"

        let remindContract = toolContract "remind" registry

        let remindAction =
            commitToolAction
                agent
                registry
                (admitInput agent)
                remindContract
                "{\"content\":\"stand up\",\"schedule\":{\"kind\":\"elapsed\",\"every_ms\":10}}"
                (Instant 11L)
                (Instant 12L)

        let remindDispatch = dispatch clock dispatcher registry remindContract remindAction

        Expect.equal
            (remindDispatch |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "remind completes through generic dispatch"

        let creation =
            Reminders.tryCommandResult dispatcher remindAction
            |> requireOk "remind command journal"
            |> Option.defaultWith (fun () -> failtest "remind has no atomic command result")

        Expect.equal
            (ReminderCommandResult.outcome creation)
            ReminderCommandOutcome.Created
            "the reminder effect and command result are atomic"

        let reminderId = ReminderCommandResult.reminder creation

        let candidates =
            Reminders.refresh reminderLimits dispatcher (Instant 1000L)
            |> requireOk "reminder refresh"

        let turn =
            Scheduler.claim schedulerLimits dispatcher (Instant 1000L) candidates
            |> requireOk "scheduler claim"
            |> Option.defaultWith (fun () -> failtest "the due reminder was not selected")

        let reminderEvent =
            Reminders.deliver reminderLimits dispatcher turn (Instant 1000L)
            |> requireOk "reminder delivery"
            |> ReminderDeliveryResult.event
            |> Option.defaultWith (fun () -> failtest "the due reminder did not create an event")

        Scheduler.complete dispatcher turn (Instant 1001L)
        |> requireOk "scheduler completion"

        Expect.equal (AgentEvent.kind reminderEvent) EventKind.Reminder "delivery creates an ordinary reminder input"

        match AgentEvent.content reminderEvent with
        | [ AgentContent.Text metadata; AgentContent.Text payload ] ->
            use document = JsonDocument.Parse(ExactText.value metadata)
            let root = document.RootElement

            Expect.equal
                (root.GetProperty("reminder_id").GetString())
                (ReminderId.toText reminderId)
                "delivery attributes the originating reminder"

            Expect.isGreaterThan (root.GetProperty("count").GetInt64()) 0L "the delivered occurrence range is explicit"
            Expect.equal (ExactText.value payload) "stand up" "delivery retains the authored content"
        | value -> failtestf "unexpected reminder content: %A" value

        let cancelContract = toolContract "cancel_reminder" registry
        let operationEvent = pendingHead agent |> openPending agent

        let cancelInput =
            JsonSerializer.Serialize {| reminder_id = ReminderId.toText reminderId |}

        let cancelAction =
            commitToolAction agent registry operationEvent cancelContract cancelInput (Instant 1100L) (Instant 1101L)

        let cancelDispatch = dispatch clock dispatcher registry cancelContract cancelAction

        Expect.equal
            (cancelDispatch |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "cancel_reminder completes through generic dispatch"

        let cancellation =
            Reminders.tryCommandResult dispatcher cancelAction
            |> requireOk "cancellation command journal"
            |> Option.defaultWith (fun () -> failtest "cancellation has no atomic command result")

        Expect.equal
            (ReminderCommandResult.outcome cancellation)
            ReminderCommandOutcome.Cancelled
            "cancellation settles the active recurring reminder"

        let cancelled =
            Reminders.openReminder reminderLimits agent reminderId
            |> requireOk "cancelled reminder"

        Expect.equal (Reminder.status cancelled) ReminderStatus.Cancelled "cancelled state is durable"

        Expect.isEmpty
            (Reminders.refresh reminderLimits dispatcher (Instant 10_000L)
             |> requireOk "post-cancellation refresh")
            "cancellation prevents future reminder work"

        let recallContract = toolContract "recall" registry
        let cancelResultEvent = pendingHead agent |> openPending agent

        let recallAction =
            commitToolAction
                agent
                registry
                cancelResultEvent
                recallContract
                "{\"scope\":\"history\",\"text\":\"remember this\",\"page_size\":1}"
                (Instant 1200L)
                (Instant 1201L)

        let recallDispatch = dispatch clock dispatcher registry recallContract recallAction

        Expect.equal
            (recallDispatch |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "recall completes through generic dispatch"

        let statusContract = toolContract "status" registry
        let cancelOperationEvent = pendingHead agent |> openPending agent

        let firstStatusAction =
            commitToolAction agent registry cancelOperationEvent statusContract "{}" (Instant 1250L) (Instant 1251L)

        let firstStatusDispatch =
            dispatch clock dispatcher registry statusContract firstStatusAction

        Expect.equal
            (firstStatusDispatch |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "status can consume the preceding operation result"

        let recallResultEvent = pendingHead agent |> openPending agent
        use recallDocument = resultJson recallResultEvent
        let recallRoot = recallDocument.RootElement
        Expect.equal (recallRoot.GetProperty("status").GetString()) "ok" "recall returns a bounded success result"
        Expect.equal (recallRoot.GetProperty("items").GetArrayLength()) 1 "recall honors its requested page size"

        let recalled = recallRoot.GetProperty("items")[0]
        Expect.equal (recalled.GetProperty("scope").GetString()) "history" "recall preserves result scope"
        Expect.equal (recalled.GetProperty("exactness").GetString()) "exact" "recall labels exact retained text"

        Expect.isFalse
            (String.IsNullOrEmpty(recalled.GetProperty("content_identity").GetString()))
            "recall keeps a stable reference for exact content"

        let statusAction =
            commitToolAction agent registry recallResultEvent statusContract "{}" (Instant 1300L) (Instant 1301L)

        let statusDispatch = dispatch clock dispatcher registry statusContract statusAction

        Expect.equal
            (statusDispatch |> ToolDispatchResult.state |> ActionState.invocation)
            (Some InvocationOutcome.Returned)
            "status completes through generic dispatch"

        let statusResultEvent = pendingHead agent |> openPending agent
        use statusDocument = resultJson statusResultEvent
        let statusRoot = statusDocument.RootElement
        Expect.equal (statusRoot.GetProperty("status").GetString()) "ok" "status returns a bounded success result"

        Expect.equal
            (statusRoot.GetProperty("offered_tools").GetProperty("total").GetInt64())
            4L
            "status reports the complete offered state-tool set"

        Expect.isGreaterThan
            (statusRoot.GetProperty("open_actions").GetProperty("total").GetInt64())
            0L
            "status includes its currently open action"

        Expect.equal
            (statusRoot.GetProperty("rejected_model_calls").GetProperty("total").GetInt64())
            0L
            "status publishes the rejected model-call category"

        Expect.equal
            (statusRoot.GetProperty("active_reminders").GetProperty("total").GetInt64())
            0L
            "status observes the durable cancellation"

        Expect.equal
            (statusRoot.GetProperty("limits").GetArrayLength())
            5
            "status reports storage and four external limits"
    finally
        if Dispatcher.status dispatcher <> DispatcherLeaseStatus.Fenced then
            fence dispatcher

let tests =
    testList
        "Galatea.App.StateToolTests"
        [ testList
              "e2e"
              [ testCase
                    "state tools run through the generic action and scheduler path"
                    ``state tools run through the generic action and scheduler path`` ] ]
