module Galatea.Core.StateTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid state value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 2
      maxInlineUtf8Bytes = 64L
      maxReferencedBytes = 64L
      maxPreviewUtf8Bytes = 32L }

let private exact value =
    ExactText.tryCreate 64L value |> requireOk

let private stateContent value =
    [ exact value |> AgentContent.Text ]
    |> StateContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk

let private eventId = EventId.derive [ "evidence-event" ] |> requireOk
let private historyId = HistoryId.derive [ "evidence-history" ] |> requireOk
let private goalId = GoalId.derive [ "goal" ] |> requireOk
let private memoryId = MemoryItemId.derive [ "memory" ] |> requireOk

let private evidence =
    Evidence.tryCreate 4 [ EvidenceRef.Event eventId; EvidenceRef.History historyId ]
    |> requireOk

let ``revision is non-negative monotonic and fails before overflow`` () =
    Expect.equal (Revision.toInt64 Revision.initial) 0L "new current values start at revision zero"

    let next = Revision.next Revision.initial |> requireOk
    Expect.equal (Revision.toInt64 next) 1L "one accepted change advances one revision"
    Expect.isError (Revision.tryCreate -1L) "negative persisted revisions are invalid"

    let exhausted = Revision.tryCreate System.Int64.MaxValue |> requireOk
    Expect.isError (Revision.next exhausted) "revision exhaustion cannot wrap"

let ``goal reasons and evidence are non-empty bounded values`` () =
    Expect.isError (NonBlankText.tryCreate (exact "")) "an empty reason is invalid"
    Expect.isError (NonBlankText.tryCreate (exact "   ")) "a whitespace reason is invalid"
    Expect.isError (Evidence.tryCreate 4 []) "completion cannot omit evidence"

    Expect.isError
        (Evidence.tryCreate 1 [ EvidenceRef.Event eventId; EvidenceRef.History historyId ])
        "evidence count is bounded"

    Expect.isError
        (Evidence.tryCreate 4 [ EvidenceRef.Event eventId; EvidenceRef.Event eventId ])
        "duplicate evidence does not create a larger proof set"

let ``goal status encodes the reason and completion evidence rules`` () =
    let reason = nonBlank "verified by the accepted result"
    let deferred = GoalStatus.Deferred reason
    let completed = GoalStatus.Completed(reason, evidence)
    let retired = GoalStatus.Retired reason

    Expect.equal (GoalStatus.reason GoalStatus.Active) None "active goals require no terminal judgment"
    Expect.equal (GoalStatus.reason deferred) (Some reason) "deferred goals retain a reason"
    Expect.equal (GoalStatus.reason completed) (Some reason) "completed goals retain a reason"
    Expect.equal (GoalStatus.evidence completed) (Some evidence) "completed goals retain evidence"
    Expect.equal (GoalStatus.evidence retired) None "retirement does not impersonate completion evidence"

let ``state content is non-empty and uses the shared content bounds`` () =
    Expect.isError (StateContent.tryCreate contentLimits []) "a semantic current value cannot be empty"

    let tooLarge =
        ExactText.tryCreate 65L (String.replicate 65 "x")
        |> requireOk
        |> AgentContent.Text

    Expect.isError
        (StateContent.tryCreate contentLimits [ tooLarge ])
        "profile goal and memory content share one exact aggregate limit"

let ``current views retain runtime identity revision and semantic value`` () =
    let content = stateContent "finish the target core"
    let profile = Profile.create Revision.initial content
    let goal = Goal.create goalId Revision.initial content GoalStatus.Active

    let body = MemoryBody.create content evidence MemoryKind.Observation

    let memory = Memory.create memoryId Revision.initial body MemoryPin.Pinned

    Expect.equal (Profile.revision profile) Revision.initial "profile revision is inspectable"
    Expect.equal (Goal.id goal) goalId "goal identity is runtime-owned and retained"
    Expect.equal (Goal.status goal) GoalStatus.Active "goal status is explicit"
    Expect.equal (Memory.id memory) memoryId "memory identity is runtime-owned and retained"
    Expect.equal (Memory.pin memory) MemoryPin.Pinned "pinning is current state, not provenance"

let ``inference and summary memory keep explicit epistemic metadata`` () =
    Expect.isError (Confidence.tryCreate -0.01M) "confidence cannot be below zero"
    Expect.isError (Confidence.tryCreate 1.01M) "confidence cannot exceed one"

    let inference =
        { confidence = Confidence.tryCreate 0.75M |> requireOk
          uncertainty = nonBlank "tone may not reflect intent" }
        |> MemoryKind.Inference

    let summary =
        { scope = nonBlank "events 1 through 10"
          knownOmissions = nonBlank "binary attachments" }
        |> MemoryKind.Summary

    let inferenceBody =
        MemoryBody.create (stateContent "likely preference") evidence inference

    let summaryBody =
        MemoryBody.create (stateContent "bounded summary") evidence summary

    Expect.equal (MemoryBody.kind inferenceBody) inference "an inference keeps confidence and uncertainty"
    Expect.equal (MemoryBody.kind summaryBody) summary "a summary keeps its scope omissions and exact sources"

let ``state changes omit new identities and require revisions for existing values`` () =
    let content = stateContent "revised value"
    let expected = Revision.tryCreate 7L |> requireOk
    let body = MemoryBody.create content evidence MemoryKind.Note

    let changes =
        [ StateChange.ReplaceProfile(expected, content)
          StateChange.CreateGoal content
          StateChange.ReviseGoal(goalId, expected, content)
          StateChange.ChangeGoalStatus(goalId, expected, GoalStatus.Deferred(nonBlank "waiting"))
          StateChange.CreateMemory(body, MemoryPin.Unpinned)
          StateChange.ReviseMemory(memoryId, expected, body)
          StateChange.SetMemoryPin(memoryId, expected, MemoryPin.Pinned)
          StateChange.RetireMemory(memoryId, expected) ]

    match changes with
    | [ StateChange.ReplaceProfile(profileRevision, _)
        StateChange.CreateGoal _
        StateChange.ReviseGoal(revisedGoal, goalRevision, _)
        StateChange.ChangeGoalStatus(statusGoal, statusRevision, _)
        StateChange.CreateMemory _
        StateChange.ReviseMemory(revisedMemory, memoryRevision, _)
        StateChange.SetMemoryPin(pinnedMemory, pinRevision, _)
        StateChange.RetireMemory(retiredMemory, retireRevision) ] ->
        Expect.equal
            [ profileRevision
              goalRevision
              statusRevision
              memoryRevision
              pinRevision
              retireRevision ]
            (List.replicate 6 expected)
            "every existing current value names the expected revision"

        Expect.equal revisedGoal goalId "goal updates name the runtime identity"
        Expect.equal statusGoal goalId "goal status updates name the runtime identity"
        Expect.equal revisedMemory memoryId "memory revisions name the runtime identity"
        Expect.equal pinnedMemory memoryId "pin updates name the runtime identity"
        Expect.equal retiredMemory memoryId "memory retirement names the runtime identity"
    | unexpected -> failtestf "unexpected state-change shape: %A" unexpected

let ``retention is bounded revisioned state distinct from summary memory`` () =
    let second = HistoryId.derive [ "second-history" ] |> requireOk
    let firstTarget = HistoryRetention.create historyId Revision.initial
    let secondTarget = HistoryRetention.create second Revision.initial

    Expect.isError (RetentionChange.tryCreate 2 []) "retention cannot retire no detail"

    Expect.isError
        (RetentionChange.tryCreate 1 [ firstTarget; secondTarget ])
        "one state change cannot retire unbounded history"

    Expect.isError
        (RetentionChange.tryCreate 2 [ firstTarget; firstTarget ])
        "the same history detail cannot be retired twice"

    let retention =
        RetentionChange.tryCreate 2 [ firstTarget; secondTarget ] |> requireOk

    let change = StateChange.RetireHistoryDetail retention

    Expect.equal
        (RetentionChange.history retention |> List.map HistoryRetention.id)
        [ historyId; second ]
        "retention names exact history identities without carrying a summary"

    Expect.equal
        (RetentionChange.history retention |> List.map HistoryRetention.expectedRevision)
        [ Revision.initial; Revision.initial ]
        "retention records the revision of every detail it changes"

    match change with
    | StateChange.RetireHistoryDetail actual -> Expect.equal actual retention "retention remains its own state change"
    | _ -> failtest "summary memory and history retirement must remain distinct"

let tests =
    testList
        "Galatea.Core.StateTests"
        [ testList
              "unit"
              [ testCase
                    "revision is non-negative monotonic and fails before overflow"
                    ``revision is non-negative monotonic and fails before overflow``
                testCase
                    "goal reasons and evidence are non-empty bounded values"
                    ``goal reasons and evidence are non-empty bounded values``
                testCase
                    "goal status encodes the reason and completion evidence rules"
                    ``goal status encodes the reason and completion evidence rules``
                testCase
                    "state content is non-empty and uses the shared content bounds"
                    ``state content is non-empty and uses the shared content bounds``
                testCase
                    "current views retain runtime identity revision and semantic value"
                    ``current views retain runtime identity revision and semantic value``
                testCase
                    "inference and summary memory keep explicit epistemic metadata"
                    ``inference and summary memory keep explicit epistemic metadata``
                testCase
                    "state changes omit new identities and require revisions for existing values"
                    ``state changes omit new identities and require revisions for existing values``
                testCase
                    "retention is bounded revisioned state distinct from summary memory"
                    ``retention is bounded revisioned state distinct from summary memory`` ] ]
