namespace Galatea.App

open System
open System.Globalization
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Galatea.Core
open Galatea.Runtime

type RunActivation =
    { model: ModelAdapter
      decode: ProposalDecoder
      tools: ToolRegistry
      modelPolicyDigest: ContentDigest
      authorityPolicies: (string * ContentDigest) list
      subagents: SubagentRunnerConfiguration option
      close: unit -> unit }

type RunConfiguration =
    { contentLimits: ContentLimits
      threadLimits: ThreadLimits
      admissionLimits: AdmissionLimits
      loopLimits: LoopLimits
      reminderLimits: ReminderLimits
      schedulerLimits: SchedulerLimits
      workLimits: WorkLimits
      contextSelectionLimits: ContextSelectionLimits
      collectionLimits: ContentCollectionLimits
      contextCapacity: ContextCapacity
      decision: StateContent
      proposalFormat: StateContent
      outputPolicy: OutputPolicy
      outputPolicyDigest: ContentDigest
      requiredItems: RequiredContextItem list
      selectionPolicy: SelectionPolicy
      maximumInputUtf8Bytes: int
      maximumCadenceSteps: int
      activate: Agent -> DispatcherLease -> CancellationToken -> Task<Result<RunActivation, string>> }

type AppServices =
    { clock: unit -> Instant
      newRunIdentity: unit -> string
      resolveConfiguration: AgentConfig -> Result<RunConfiguration, string> }

type AppResult = { agent: AgentId; thread: ThreadId }

[<RequireQualifiedAccess>]
type AppFailure =
    | AgentDirectory of AgentDirectoryError
    | Configuration of string
    | Agent of AgentError
    | Thread of ThreadError
    | Admission of AdmissionError
    | Context of string
    | Loop of LoopFailure
    | Dispatcher of DispatcherError
    | Authority of AuthorityError
    | InvalidWorkingDirectory
    | InvalidRunIdentity
    | InvalidThreadSelection
    | InvalidLimit of string
    | Activation of string
    | Orchestration of string
    | CadenceLimit
    | InputOutput of string

type AppError = { reason: AppFailure }

exception private AppAbort of AppFailure

[<RequireQualifiedAccess>]
type private InputWait =
    | Input of string option
    | Wake

[<RequireQualifiedAccess>]
type private CandidateAdvance =
    | Advanced
    | Blocked of reason: string
    | Retry of reason: string

module App =

    let private abort reason = raise (AppAbort reason)

    let private require mapping =
        function
        | Ok value -> value
        | Error failure -> abort (mapping failure)

    let private normalizedDirectory value =
        try
            let directory = Path.GetFullPath value

            if Directory.Exists directory then
                directory
            else
                abort AppFailure.InvalidWorkingDirectory
        with
        | :? ArgumentException
        | :? NotSupportedException
        | :? PathTooLongException -> abort AppFailure.InvalidWorkingDirectory

    let private source =
        EventSource.tryCreate "console" "stdin" None
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid console source: %A" failure))

    let private startupSource =
        EventSource.tryCreate "console" "startup" None
        |> Result.defaultWith (fun failure -> invalidOp (sprintf "invalid startup source: %A" failure))

    let private capabilityValues replyDestination activation =
        let tools =
            activation.tools |> ToolRegistry.capabilities |> ActionCapabilities.values

        let values =
            if String.Equals(EventSource.adapter replyDestination, "console", StringComparison.Ordinal) then
                ActionCapability.Reply :: ActionCapability.InternalContinuation :: tools
            else
                ActionCapability.InternalContinuation :: tools

        ActionCapabilities.tryCreate values.Length values
        |> Result.defaultWith (fun failure ->
            invalidOp (sprintf "activated target capabilities are invalid: %A" failure))

    let private requiredItems configuration activation =
        let toolItems =
            activation.tools
            |> ToolRegistry.publications
            |> List.map (fun publication ->
                let contract = ToolPublication.contract publication
                let digest = contract |> ToolContractKey.digest |> ContentDigest.toText

                let text =
                    String.concat
                        "\n"
                        [ "tool_name="
                          + (contract |> ToolContractKey.name |> NonBlankText.text |> ExactText.value)
                          "contract_digest=" + digest
                          "description=" + (publication |> ToolPublication.description |> ExactText.value)
                          "input_schema="
                          + (publication |> ToolPublication.inputSchema |> ExactText.value) ]

                let content =
                    ExactText.tryCreate configuration.contentLimits.maxInlineUtf8Bytes text
                    |> require (fun failure -> AppFailure.Context(sprintf "tool context is too large: %A" failure))
                    |> AgentContent.Text
                    |> List.singleton
                    |> StateContent.tryCreate configuration.contentLimits
                    |> require (fun failure -> AppFailure.Context(sprintf "tool context is invalid: %A" failure))

                let name =
                    ProposalItemName.tryCreate digest
                    |> require (fun failure ->
                        AppFailure.Context(sprintf "tool context identity is invalid: %A" failure))

                RequiredContextItem.create (RequiredContextRef.Capability name) Revision.initial content)

        configuration.requiredItems @ toolItems

    let private buildContext configuration activation agent dispatcher event =
        let stateLimits = LoopLimits.state configuration.loopLimits

        let pending =
            State.readPending stateLimits agent (AgentEvent.id event)
            |> require (fun failure -> AppFailure.Context(sprintf "%A" failure))

        let pages =
            ContextSelection.read
                configuration.contextSelectionLimits
                stateLimits
                configuration.selectionPolicy
                agent
                (AgentEvent.thread event)
            |> require (fun failure -> AppFailure.Context(sprintf "%A" failure))

        let openOperations =
            Work.requiredOpenOperations configuration.workLimits stateLimits agent (AgentEvent.thread event)
            |> require (fun failure -> AppFailure.Context(sprintf "%A" failure))

        let currentInputs =
            CurrentInputs.synchronize
                dispatcher
                (AgentEvent.thread event)
                (capabilityValues (PendingState.replyDestination pending) activation)
                (requiredItems configuration activation @ openOperations)
            |> require (fun failure -> AppFailure.Context(sprintf "%A" failure))

        let request =
            ContextRequest.tryCreate
                (currentInputs |> CurrentInputSnapshot.requiredItems |> List.length)
                configuration.decision
                configuration.proposalFormat
                (PendingState.thread pending)
                (PendingState.views pending)
                (PendingState.event pending)
                (CurrentInputSnapshot.capabilities currentInputs)
                (CurrentInputSnapshot.requiredItems currentInputs)
                configuration.selectionPolicy
                pages
            |> require (fun failure -> AppFailure.Context(sprintf "%A" failure))

        Context.build configuration.contextCapacity request
        |> require (fun failure -> AppFailure.Context(sprintf "%A" failure))

    let private renderReplyText content =
        content
        |> StateContent.content
        |> List.map (function
            | AgentContent.Text text -> ExactText.value text
            | AgentContent.Media _
            | AgentContent.Reference _ -> invalidOp "console reply content must be text")
        |> String.concat "\n"

    let private outputAdapter policy (writer: TextWriter) =
        OutputAdapter.create policy (fun request cancellation ->
            task {
                let delivery = OutputRequest.delivery request
                let destination = ReplyDelivery.destination delivery

                if not (String.Equals(EventSource.adapter destination, "console", StringComparison.Ordinal)) then
                    invalidOp "the console adapter received another destination"

                let text = delivery |> ReplyDelivery.content |> renderReplyText
                let sequence = delivery |> ReplyDelivery.sequence |> HistoryPosition.toInt64

                let line = JsonSerializer.Serialize {| sequence = sequence; text = text |}
                do! writer.WriteLineAsync(line.AsMemory(), cancellation)
                do! writer.FlushAsync cancellation
            })

    let private processEvent services configuration activation agent dispatcher output cancellation event =
        task {
            let context = buildContext configuration activation agent dispatcher event

            let! result =
                Loop.advance
                    configuration.loopLimits
                    services.clock
                    activation.decode
                    dispatcher
                    activation.model
                    (Some output)
                    context
                    cancellation

            return result
        }

    let private withDispatcher dispatcher work =
        task {
            try
                let! result = work ()

                match! Dispatcher.fence dispatcher with
                | Ok() -> return result
                | Error failure -> return abort (AppFailure.Dispatcher failure)
            with failure ->
                let! _ = Dispatcher.fence dispatcher
                return raise failure
        }

    let private admit services configuration agent thread runIdentity (sequence: int64) eventSource kind content =
        let suffix = sequence.ToString(CultureInfo.InvariantCulture)

        let upstream =
            UpstreamIdentity.tryCreate (runIdentity + ":" + suffix)
            |> require (fun _ -> AppFailure.InvalidRunIdentity)

        let occurrence: EventOccurrence =
            { upstreamIdentity = upstream
              thread = ThreadContext.id thread
              source = eventSource
              kind = kind
              content = content
              admittedAt = services.clock () }

        Admission.admit configuration.admissionLimits agent occurrence
        |> require AppFailure.Admission
        |> AdmissionResult.event

    let private actionId candidate =
        candidate
        |> SchedulerCandidate.identity
        |> ActionId.tryParse
        |> require (fun failure -> AppFailure.Orchestration(sprintf "invalid action work identity: %A" failure))

    let private eventId candidate =
        candidate
        |> SchedulerCandidate.identity
        |> EventId.tryParse
        |> require (fun failure -> AppFailure.Orchestration(sprintf "invalid event work identity: %A" failure))

    let private isSubagent contract =
        contract
        |> ToolContractKey.name
        |> NonBlankText.text
        |> ExactText.value
        |> fun value -> String.Equals(value, "subagent", StringComparison.Ordinal)

    let private conflictingAction (failure: ToolDispatchError) =
        match failure.reason with
        | ToolDispatchFailure.Authority authority ->
            match authority.reason with
            | AuthorityFailure.Operation operation ->
                match operation.reason with
                | OperationFailure.ConflictingAction blocker -> Some blocker
                | _ -> None
            | _ -> None
        | _ -> None

    let private advanceTool services configuration activation dispatcher cancellation action status contract =
        task {
            let binding =
                ToolRegistry.resolve contract activation.tools
                |> Option.defaultWith (fun () ->
                    abort (AppFailure.Orchestration "a committed tool has no configured recovery binding"))

            match status, activation.subagents with
            | ActionWorkStatus.Active, Some runner when isSubagent contract ->
                let child =
                    SubagentRecords.tryOpenByStartAction runner.limits (Dispatcher.agent dispatcher) action
                    |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))

                match child with
                | Some subagent ->
                    let! advanced = Subagents.advance runner dispatcher (Subagent.id subagent) cancellation

                    advanced
                    |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))
                    |> ignore

                    return CandidateAdvance.Advanced
                | None ->
                    let! recovered =
                        ToolDispatch.recover
                            configuration.contentLimits
                            services.clock
                            dispatcher
                            binding
                            action
                            cancellation

                    recovered
                    |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))
                    |> ignore

                    return CandidateAdvance.Advanced
            | ActionWorkStatus.Recorded, _ ->
                let! dispatched =
                    ToolDispatch.execute
                        configuration.contentLimits
                        services.clock
                        dispatcher
                        binding
                        action
                        cancellation

                match dispatched with
                | Ok _ -> return CandidateAdvance.Advanced
                | Error failure ->
                    match conflictingAction failure with
                    | Some blocker ->
                        return
                            CandidateAdvance.Blocked(
                                sprintf
                                    "action %s conflicts with open action %s"
                                    (ActionId.toText action)
                                    (ActionId.toText blocker)
                            )
                    | None -> return abort (AppFailure.Orchestration(sprintf "%A" failure))
            | ActionWorkStatus.Active, _ ->
                let! recovered =
                    ToolDispatch.recover
                        configuration.contentLimits
                        services.clock
                        dispatcher
                        binding
                        action
                        cancellation

                recovered
                |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))
                |> ignore

                return CandidateAdvance.Advanced
            | ActionWorkStatus.Complete, _ -> return CandidateAdvance.Advanced
        }

    let private advanceReply services configuration dispatcher output cancellation action =
        task {
            let! delivered =
                ReplyDispatcher.deliverAction
                    configuration.loopLimits
                    services.clock
                    dispatcher
                    output
                    action
                    cancellation

            match delivered with
            | ReplyDispatch.Delivered _
            | ReplyDispatch.NoReply -> return CandidateAdvance.Advanced
            | ReplyDispatch.Unsent _ -> return CandidateAdvance.Retry "reply delivery is waiting for authorization"
            | ReplyDispatch.Uncertain _ -> return CandidateAdvance.Blocked "reply delivery outcome is uncertain"
        }

    let private advanceAction services configuration activation dispatcher output cancellation candidate =
        task {
            let action = actionId candidate

            let work =
                Work.openAction (Dispatcher.agent dispatcher) action
                |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))
                |> Option.defaultWith (fun () -> abort (AppFailure.Orchestration "selected action work is missing"))

            match ActionWork.status work, ActionWork.kind work with
            | ActionWorkStatus.Complete, _ -> return CandidateAdvance.Advanced
            | ActionWorkStatus.Recorded, ActionWorkKind.Reply
            | ActionWorkStatus.Active, ActionWorkKind.Reply ->
                return! advanceReply services configuration dispatcher output cancellation action
            | ActionWorkStatus.Recorded, ActionWorkKind.InternalContinuation ->
                Continuation.dispatch configuration.admissionLimits dispatcher (services.clock ()) action
                |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))
                |> ignore

                return CandidateAdvance.Advanced
            | ActionWorkStatus.Active, ActionWorkKind.InternalContinuation ->
                return abort (AppFailure.Orchestration "an internal action has an external-attempt status")
            | status, ActionWorkKind.Tool contract ->
                return! advanceTool services configuration activation dispatcher cancellation action status contract
        }

    let private advanceCandidate services configuration activation dispatcher output cancellation claim =
        task {
            let candidate = SchedulerClaim.candidate claim

            match SchedulerCandidate.kind candidate with
            | ScheduledWorkKind.Event ->
                let id = eventId candidate

                match
                    State.readPending (LoopLimits.state configuration.loopLimits) (Dispatcher.agent dispatcher) id
                with
                | Error { reason = StateFailure.EventNotPending } -> return CandidateAdvance.Advanced
                | Error failure -> return abort (AppFailure.Context(sprintf "%A" failure))
                | Ok pending ->
                    let! result =
                        processEvent
                            services
                            configuration
                            activation
                            (Dispatcher.agent dispatcher)
                            dispatcher
                            output
                            cancellation
                            (PendingState.event pending)

                    match result with
                    | LoopResult.Committed _
                    | LoopResult.ModelFailed
                    | LoopResult.ModelLost
                    | LoopResult.InvalidProposal
                    | LoopResult.TransitionRejected _ -> return CandidateAdvance.Advanced
                    | LoopResult.RuntimeFailure failure -> return abort (AppFailure.Loop failure)
            | ScheduledWorkKind.Action
            | ScheduledWorkKind.Recovery ->
                return! advanceAction services configuration activation dispatcher output cancellation candidate
            | ScheduledWorkKind.Reminder ->
                match Reminders.deliver configuration.reminderLimits dispatcher claim (services.clock ()) with
                | Ok _ -> return CandidateAdvance.Advanced
                | Error { reason = ReminderFailure.Admission AdmissionFailure.ActiveThreadCapacityExhausted } ->
                    return CandidateAdvance.Retry "active thread capacity is full"
                | Error failure -> return abort (AppFailure.Orchestration(sprintf "%A" failure))
        }

    let private delayedRetryAt =
        function
        | Instant value when value <= Int64.MaxValue - 1000L -> Instant(value + 1000L)
        | _ -> Instant Int64.MaxValue

    let private blockClaim configuration services dispatcher claim reason retryAt =
        let blockedAt = services.clock ()

        let blocker =
            SchedulerBlocker.tryCreate
                configuration.schedulerLimits
                reason
                (retryAt |> Option.map (fun create -> create blockedAt))
            |> require (fun issue -> AppFailure.Orchestration(sprintf "%A" issue))

        Scheduler.block dispatcher claim blockedAt blocker
        |> require (fun issue -> AppFailure.Orchestration(sprintf "%A" issue))

    let private runCadence services configuration activation dispatcher output cancellation =
        let rec run steps =
            task {
                let candidates =
                    Work.candidates configuration.workLimits configuration.reminderLimits dispatcher (services.clock ())
                    |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))

                match candidates with
                | [] -> return ()
                | _ when steps >= configuration.maximumCadenceSteps -> return abort AppFailure.CadenceLimit
                | _ ->
                    let claim =
                        Scheduler.claim configuration.schedulerLimits dispatcher (services.clock ()) candidates
                        |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))

                    match claim with
                    | None -> return ()
                    | Some selected ->
                        let! advanced =
                            task {
                                try
                                    let! outcome =
                                        advanceCandidate
                                            services
                                            configuration
                                            activation
                                            dispatcher
                                            output
                                            cancellation
                                            selected

                                    return Ok outcome
                                with AppAbort failure ->
                                    return Error failure
                            }

                        match advanced with
                        | Error failure ->
                            blockClaim
                                configuration
                                services
                                dispatcher
                                selected
                                (sprintf "%A" failure)
                                (Some delayedRetryAt)

                            return abort failure
                        | Ok CandidateAdvance.Advanced ->
                            Scheduler.complete dispatcher selected (services.clock ())
                            |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))

                            return! run (steps + 1)
                        | Ok(CandidateAdvance.Blocked reason) ->
                            blockClaim configuration services dispatcher selected reason None
                            return! run (steps + 1)
                        | Ok(CandidateAdvance.Retry reason) ->
                            blockClaim configuration services dispatcher selected reason (Some delayedRetryAt)
                            return! run (steps + 1)
            }

        task {
            do! run 0

            Content.collect configuration.collectionLimits (Dispatcher.agent dispatcher |> Agent.store)
            |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))
            |> ignore
        }

    let private validateConfiguration configuration =
        if configuration.maximumInputUtf8Bytes <= 0 then
            abort (AppFailure.InvalidLimit "maximumInputUtf8Bytes")

        if configuration.maximumCadenceSteps <= 0 then
            abort (AppFailure.InvalidLimit "maximumCadenceSteps")

        if
            configuration.contentLimits.maxInlineUtf8Bytes <= 0L
            || configuration.contentLimits.maxInlineUtf8Bytes > int64 Int32.MaxValue
            || int64 configuration.maximumInputUtf8Bytes > configuration.contentLimits.maxInlineUtf8Bytes
            || StateLimits.content (LoopLimits.state configuration.loopLimits)
               <> configuration.contentLimits
        then
            abort (AppFailure.InvalidLimit "inconsistent content limits")

    let private storePollMilliseconds = 1000

    let private waitForInputOrWake services workLimits agent (read: Task<string option>) cancellation =
        task {
            let wakeAt =
                Work.nextWakeAt workLimits agent
                |> require (fun failure -> AppFailure.Orchestration(sprintf "%A" failure))

            let (Instant now) = services.clock ()

            let pollAt =
                if now <= Int64.MaxValue - int64 storePollMilliseconds then
                    now + int64 storePollMilliseconds
                else
                    Int64.MaxValue

            let delay =
                match wakeAt with
                | Some(Instant dueAt) when dueAt <= now -> 0
                | Some(Instant dueAt) when dueAt <= pollAt -> int (dueAt - now)
                | _ -> storePollMilliseconds

            let wake = Task.Delay(delay, cancellation)
            let! completed = Task.WhenAny(read :> Task, wake)

            if Object.ReferenceEquals(completed, read :> Task) then
                let! line = read
                return InputWait.Input line
            else
                return InputWait.Wake
        }

    let private sourceText maximumBytes value failure =
        ExactText.tryCreate maximumBytes value
        |> require (fun _ -> AppFailure.Context failure)
        |> NonBlankText.tryCreate
        |> require (fun _ -> AppFailure.Context failure)

    let run
        (services: AppServices)
        hostWorkingDirectory
        (options: CliOptions)
        (input: Stream)
        (stdout: TextWriter)
        (stderr: TextWriter)
        cancellation
        : Task<Result<AppResult, AppError>> =
        task {
            try
                let directory =
                    AgentDirectory.select options.agentDirectory
                    |> require AppFailure.AgentDirectory

                let config =
                    AgentDirectory.loadConfig directory |> require AppFailure.AgentDirectory

                let configuration =
                    services.resolveConfiguration config |> require AppFailure.Configuration

                validateConfiguration configuration

                match options.mode, options.thread with
                | CliMode.Create, ThreadSelection.Default
                | CliMode.Open, _ -> ()
                | CliMode.Create, _ -> abort AppFailure.InvalidThreadSelection

                let requestedWorkingDirectory =
                    options.workingDirectory |> Option.map normalizedDirectory

                let fallbackWorkingDirectory = normalizedDirectory hostWorkingDirectory

                let agent =
                    match options.mode with
                    | CliMode.Create ->
                        let maximumSeedBytes = int configuration.contentLimits.maxInlineUtf8Bytes

                        let seed =
                            AgentDirectory.loadSeed maximumSeedBytes directory
                            |> require AppFailure.AgentDirectory

                        let initialDirectory =
                            requestedWorkingDirectory |> Option.defaultValue fallbackWorkingDirectory

                        let creation: AgentCreation =
                            { seed = seed
                              seedSource = sourceText 4096L (AgentDirectory.seedPath directory) "invalid seed source"
                              defaultWorkingDirectory =
                                sourceText
                                    (ThreadLimits.maximumWorkingDirectoryUtf8Bytes configuration.threadLimits)
                                    initialDirectory
                                    "invalid initial working directory"
                              createdAt = services.clock ()
                              contentLimits = configuration.contentLimits }

                        Agent.create (AgentDirectory.storeDirectory directory) creation
                        |> require AppFailure.Agent
                    | CliMode.Open ->
                        Agent.openExisting (AgentDirectory.storeDirectory directory)
                        |> require AppFailure.Agent

                let thread =
                    match options.thread with
                    | ThreadSelection.New ->
                        Thread.create
                            configuration.threadLimits
                            agent
                            (requestedWorkingDirectory |> Option.defaultValue fallbackWorkingDirectory)
                        |> require AppFailure.Thread
                    | ThreadSelection.Default ->
                        Thread.openExisting configuration.threadLimits agent (Agent.defaultThread agent)
                        |> require AppFailure.Thread
                    | ThreadSelection.Existing threadId ->
                        Thread.openExisting configuration.threadLimits agent threadId
                        |> require AppFailure.Thread

                let thread =
                    match requestedWorkingDirectory, options.thread with
                    | Some workingDirectory, ThreadSelection.New -> thread
                    | Some workingDirectory, _ ->
                        Thread.setWorkingDirectory
                            configuration.threadLimits
                            agent
                            (ThreadContext.id thread)
                            workingDirectory
                        |> require AppFailure.Thread
                    | None, _ -> thread

                do! stderr.WriteLineAsync("galatea: thread " + ThreadId.toText (ThreadContext.id thread))
                do! stderr.FlushAsync cancellation

                let runIdentity = services.newRunIdentity ()

                if String.IsNullOrWhiteSpace runIdentity then
                    abort AppFailure.InvalidRunIdentity

                let owner =
                    DispatcherOwner.tryCreate runIdentity
                    |> require (fun _ -> AppFailure.InvalidRunIdentity)

                let! acquired = Dispatcher.acquire agent owner cancellation
                let dispatcher = acquired |> require AppFailure.Dispatcher

                let! result =
                    withDispatcher dispatcher (fun () ->
                        task {
                            let! activated = configuration.activate agent dispatcher cancellation
                            let activation = activated |> require AppFailure.Activation

                            try
                                let modelAccount = activation.model |> ModelAdapter.binding |> ModelBinding.account

                                let output = outputAdapter configuration.outputPolicy stdout

                                let outputAuthority =
                                    output
                                    |> OutputAdapter.policy
                                    |> OutputPolicy.binding
                                    |> ActionBinding.authority

                                let policies =
                                    (modelAccount, activation.modelPolicyDigest)
                                    :: (outputAuthority, configuration.outputPolicyDigest)
                                    :: activation.authorityPolicies
                                    |> List.groupBy fst
                                    |> List.map (fun (authority, values) ->
                                        let digests = values |> List.map snd |> List.distinct

                                        match digests with
                                        | [ digest ] -> authority, digest
                                        | _ ->
                                            abort (
                                                AppFailure.Activation(
                                                    sprintf "authority '%s' has conflicting policies" authority
                                                )
                                            ))

                                for authority, digest in policies do
                                    AuthorityGate.setRestriction
                                        agent
                                        authority
                                        RestrictionDecision.Allowed
                                        digest
                                        (services.clock ())
                                    |> require AppFailure.Authority
                                    |> ignore

                                let drain () =
                                    runCadence services configuration activation dispatcher output cancellation

                                admit
                                    services
                                    configuration
                                    agent
                                    thread
                                    ("startup:" + runIdentity)
                                    0L
                                    startupSource
                                    EventKind.Startup
                                    []
                                |> ignore

                                do! drain ()

                                let readLine =
                                    BoundedIO.utf8LineReader configuration.maximumInputUtf8Bytes "console input" input

                                let mutable lineNumber = 0L
                                let mutable reading = true
                                let mutable pendingRead = readLine ()

                                while reading do
                                    match!
                                        waitForInputOrWake
                                            services
                                            configuration.workLimits
                                            agent
                                            pendingRead
                                            cancellation
                                    with
                                    | InputWait.Wake -> do! drain ()
                                    | InputWait.Input None ->
                                        do! drain ()
                                        reading <- false
                                    | InputWait.Input(Some line) ->
                                        lineNumber <- lineNumber + 1L

                                        if not (String.IsNullOrWhiteSpace line) then
                                            let text =
                                                ExactText.tryCreate (int64 configuration.maximumInputUtf8Bytes) line
                                                |> require (fun failure ->
                                                    AppFailure.InputOutput(sprintf "%A" failure))

                                            admit
                                                services
                                                configuration
                                                agent
                                                thread
                                                ("input:" + runIdentity)
                                                lineNumber
                                                source
                                                EventKind.Input
                                                [ AgentContent.Text text ]
                                            |> ignore

                                            do! drain ()

                                        pendingRead <- readLine ()

                                return
                                    { agent = Agent.id agent
                                      thread = ThreadContext.id thread }
                            finally
                                activation.close ()
                        })

                return Ok result
            with
            | AppAbort failure -> return Error { reason = failure }
            | :? UnauthorizedAccessException as failure ->
                return Error { reason = AppFailure.InputOutput failure.Message }
            | :? IOException as failure -> return Error { reason = AppFailure.InputOutput failure.Message }
            | :? InvalidDataException as failure -> return Error { reason = AppFailure.InputOutput failure.Message }
        }
