module Galatea.Runtime.SubagentRecordTests

open System.Threading
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.Runtime.OperationTests

let private requireOk label =
    function
    | Ok value -> value
    | Error error -> failtestf "%s failed: %A" label error

let private nonBlank value =
    ExactText.tryCreate 4096L value
    |> requireOk "exact text"
    |> NonBlankText.tryCreate
    |> requireOk "non-blank text"

let private admissionLimits =
    AdmissionLimits.tryCreate contentLimits 32 16 10_000_000L 100_000L
    |> requireOk "admission limits"

let private threadLimits =
    ThreadLimits.tryCreate 4096L 10_000_000L |> requireOk "thread limits"

let private subagentLimits =
    SubagentLimits.tryCreate admissionLimits threadLimits 4 4 8 4 2 60_000L 64
    |> requireOk "subagent limits"

let private modelBinding =
    ModelBinding.tryCreate "fake" "child-model" "bounded" "in-process" "test-binding"
    |> requireOk "model binding"

let private acquire agent =
    let owner =
        DispatcherOwner.tryCreate "subagent-record-test" |> requireOk "dispatcher owner"

    Dispatcher.acquire agent owner CancellationToken.None
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher acquisition"

let private fence dispatcher =
    Dispatcher.fence dispatcher
    |> fun work -> work.GetAwaiter().GetResult()
    |> requireOk "dispatcher fence"

let private authorize dispatcher action at =
    let conflicts = ConflictScope.tryKnown 0 [] |> requireOk "empty conflict scope"

    AuthorityGate.authorizeAction
        contentLimits
        dispatcher
        action
        { attemptSpec conflicts None with
            authorizedAt = at }
    |> requireOk "action authorization"
    |> ActionAttemptRecord.attempt

let private settleCommand agent attempt value at =
    let observation =
        InvocationObservation.tryCreate InvocationOutcome.Returned EffectSettlement.ProvenStopped (content value) None
        |> requireOk "command observation"

    Operations.recordInvocation contentLimits agent attempt observation (Some ResourceUsage.zero) at
    |> requireOk "command settlement"
    |> ignore

let ``scratch records retain one child, commands, cancellation observation, and terminal event`` () =
    let agent, actions = createToolActionsFor [ "start"; "steer"; "cancel" ]
    let startAction, steerAction, cancelAction = actions[0], actions[1], actions[2]

    AuthorityGate.setRestriction agent "test-authority" RestrictionDecision.Allowed (digest "c") (Instant 19L)
    |> requireOk "authority restriction"
    |> ignore

    let dispatcher = acquire agent

    try
        let startAttempt = authorize dispatcher startAction (Instant 20L)
        let selectedTool = ToolContractKey.create (nonBlank "test.run") (digest "a")

        let specification: SubagentStart =
            { initial = content "inspect only the selected evidence"
              tools = [ selectedTool ]
              model = modelBinding
              environment = nonBlank "isolated-test-environment"
              workingDirectory = nonBlank "/scratch/subagent"
              maximumTurns = 4
              maximumActionsPerTurn = 2
              maximumDurationMilliseconds = 30_000L
              createdAt = Instant 21L }

        let started =
            SubagentRecords.start subagentLimits dispatcher startAttempt specification
            |> requireOk "subagent start"

        let child = SubagentStartResult.subagent started

        Expect.equal
            (SubagentStartResult.disposition started)
            SubagentWriteDisposition.Created
            "the start action creates one durable child"

        Expect.equal (Subagent.tools child) [ selectedTool ] "only the selected caller capability crosses"
        Expect.equal (Subagent.depth child) 1 "the first scratch context has depth one"

        let repeated =
            SubagentRecords.start subagentLimits dispatcher startAttempt specification
            |> requireOk "repeated subagent start"

        Expect.equal
            (SubagentStartResult.disposition repeated)
            SubagentWriteDisposition.Existing
            "the start action is the stable child identity"

        let handle = Subagent.id child |> SubagentId.toText |> content

        let running =
            InvocationObservation.tryCreate
                InvocationOutcome.Returned
                EffectSettlement.MayStillRun
                (content "started")
                (Some handle)
            |> requireOk "running observation"

        Operations.recordInvocation contentLimits agent startAttempt running (Some ResourceUsage.zero) (Instant 22L)
        |> requireOk "record running child"
        |> ignore

        let steerAttempt = authorize dispatcher steerAction (Instant 23L)

        let steered =
            SubagentRecords.steer
                subagentLimits
                dispatcher
                steerAttempt
                (Subagent.id child)
                (content "also check the restart boundary")
                (Instant 24L)
            |> requireOk "steer child"

        Expect.equal
            (steered |> SubagentCommandResult.command |> SubagentCommand.outcome)
            SubagentCommandOutcome.Accepted
            "steering admits one bounded continuation"

        let repeatedSteer =
            SubagentRecords.steer
                subagentLimits
                dispatcher
                steerAttempt
                (Subagent.id child)
                (content "also check the restart boundary")
                (Instant 25L)
            |> requireOk "repeat steer"

        Expect.equal
            (SubagentCommandResult.disposition repeatedSteer)
            SubagentWriteDisposition.Existing
            "the steer action cannot duplicate its child event"

        settleCommand agent steerAttempt "steered" (Instant 26L)
        let cancelAttempt = authorize dispatcher cancelAction (Instant 27L)

        let cancelled =
            SubagentRecords.cancel subagentLimits dispatcher cancelAttempt (Subagent.id child) (Instant 28L)
            |> requireOk "request cancellation"

        Expect.equal
            (cancelled |> SubagentCommandResult.command |> SubagentCommand.outcome)
            SubagentCommandOutcome.Accepted
            "cancellation records a request without claiming prior effects were undone"

        settleCommand agent cancelAttempt "cancellation requested" (Instant 29L)

        let terminalEvidence =
            content "cancel observed; already-started actions remain independently recoverable"

        let terminal =
            SubagentRecords.finish
                subagentLimits
                dispatcher
                (Subagent.id child)
                SubagentTerminalKind.Cancelled
                terminalEvidence
                (Instant 30L)
            |> requireOk "observe cancellation"

        Expect.equal
            (SubagentTerminalResult.disposition terminal)
            SubagentWriteDisposition.Created
            "the worker records its observed terminal state before caller delivery"

        let firstDelivery =
            Operations.recordProvenStopped contentLimits agent startAttempt terminalEvidence (Instant 31L)
            |> requireOk "deliver terminal event"

        let repeatedDelivery =
            Operations.recordProvenStopped contentLimits agent startAttempt terminalEvidence (Instant 32L)
            |> requireOk "repeat terminal delivery"

        Expect.equal
            (ActionChangeRecord.disposition firstDelivery)
            ActionChangeDisposition.Created
            "the first terminal settlement creates the caller event"

        Expect.equal
            (ActionChangeRecord.disposition repeatedDelivery)
            ActionChangeDisposition.Existing
            "terminal delivery recovery reopens the same caller event"

        let reopened =
            Agent.openExisting (agent |> Agent.store |> Store.directoryPath)
            |> requireOk "reopen agent"

        let durable =
            SubagentRecords.openSubagent subagentLimits reopened (Subagent.id child)
            |> requireOk "open durable child"

        Expect.equal (Subagent.status durable) SubagentStatus.Cancelled "the observed stop is durable"

        Expect.equal
            (SubagentRecords.tryPendingEvent
                (StateLimits.tryCreate contentLimits { maxGoals = 8; maxMemoryItems = 8 } 8
                 |> requireOk "state limits")
                subagentLimits
                reopened
                (Subagent.id child)
             |> requireOk "pending child event"
             |> Option.map AgentEvent.kind)
            (Some EventKind.Input)
            "cancellation does not erase already-admitted child work"
    finally
        fence dispatcher

let tests =
    testList
        "Galatea.Runtime.SubagentRecordTests"
        [ testList
              "unit"
              [ testCase
                    "scratch records retain one child, commands, cancellation observation, and terminal event"
                    ``scratch records retain one child, commands, cancellation observation, and terminal event`` ] ]
