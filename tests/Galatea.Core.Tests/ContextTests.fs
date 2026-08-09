module Galatea.Core.ContextTests

open Expecto
open FsCheck
open Galatea.Core
open Galatea.TestSupport

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid target context value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 4
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 512L }

let private exact value =
    ExactText.tryCreate 4096L value |> requireOk

let private content value =
    [ exact value |> AgentContent.Text ]
    |> StateContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    exact value |> NonBlankText.tryCreate |> requireOk

let private name value =
    ProposalItemName.tryCreate value |> requireOk

let private threadId = ThreadId.derive [ "context-thread" ] |> requireOk
let private otherThreadId = ThreadId.derive [ "other-thread" ] |> requireOk
let private eventId = EventId.derive [ "context-event" ] |> requireOk
let private goalOneId = GoalId.derive [ "context-goal-1" ] |> requireOk
let private goalTwoId = GoalId.derive [ "context-goal-2" ] |> requireOk
let private memoryOneId = MemoryItemId.derive [ "context-memory-1" ] |> requireOk
let private memoryTwoId = MemoryItemId.derive [ "context-memory-2" ] |> requireOk
let private historyOneId = HistoryId.derive [ "context-history-1" ] |> requireOk
let private historyTwoId = HistoryId.derive [ "context-history-2" ] |> requireOk
let private historyThreeId = HistoryId.derive [ "context-history-3" ] |> requireOk

let private source = EventSource.tryCreate "stdin" "terminal" None |> requireOk

let private event =
    AgentEvent.tryAdmit contentLimits eventId threadId source EventKind.Input [ exact "decide" |> AgentContent.Text ]
    |> requireOk

let private evidence =
    Evidence.tryCreate 1 [ EvidenceRef.Event eventId ] |> requireOk

let private goalOne =
    Goal.create goalOneId Revision.initial (content "goal one") GoalStatus.Active

let private goalTwo =
    Goal.create goalTwoId Revision.initial (content "goal two") GoalStatus.Active

let private memoryOne =
    Memory.create
        memoryOneId
        Revision.initial
        (MemoryBody.create (content "memory one") evidence MemoryKind.Observation)
        MemoryPin.Pinned

let private memoryTwo =
    Memory.create
        memoryTwoId
        Revision.initial
        (MemoryBody.create (content "memory two") evidence MemoryKind.Note)
        MemoryPin.Unpinned

let private viewLimits: CurrentViewLimits = { maxGoals = 4; maxMemoryItems = 4 }

let private views =
    CurrentViews.tryCreate
        viewLimits
        (Profile.create Revision.initial (content "persistent profile"))
        [ goalOne; goalTwo ]
        [ memoryOne; memoryTwo ]
    |> requireOk

let private position value =
    EventPosition.tryCreate value |> requireOk

let private historyPosition value =
    HistoryPosition.tryCreate value |> requireOk

let private thread =
    ThreadContext.create threadId Revision.initial (position 9L) (nonBlank "/work/galatea")

let private historyOne =
    HistoryCandidate.create
        historyOneId
        threadId
        (historyPosition 7L)
        Revision.initial
        (Instant 7000L)
        (HistorySource.Event source)
        (HistoryCandidateKind.Event EventKind.Input)
        (HistoryDetail.Available(content (String.replicate 2048 "h")))

let private goalPage =
    CandidatePage.tryCreate 4 CandidateKind.Goal [ ContextCandidate.Goal goalOne; ContextCandidate.Goal goalTwo ] None
    |> requireOk

let private historyRemainder =
    CandidateRemainder.tryCreate
        2L
        (CandidateRef.History historyTwoId)
        (CandidateRef.History historyThreeId)
        (ContextContinuation.At(CandidateRef.History historyTwoId))
    |> requireOk

let private historyPage =
    CandidatePage.tryCreate 4 CandidateKind.History [ ContextCandidate.History historyOne ] (Some historyRemainder)
    |> requireOk

let private memoryRemainder =
    CandidateRemainder.tryCreate
        1L
        (CandidateRef.Memory memoryTwoId)
        (CandidateRef.Memory memoryTwoId)
        (ContextContinuation.At(CandidateRef.Memory memoryTwoId))
    |> requireOk

let private memoryPage =
    CandidatePage.tryCreate 4 CandidateKind.Memory [ ContextCandidate.Memory memoryOne ] (Some memoryRemainder)
    |> requireOk

let private policy =
    SelectionPolicy.tryCreate
        (nonBlank "goal-history-memory-prefixes")
        [ CandidateKind.Goal; CandidateKind.History; CandidateKind.Memory ]
    |> requireOk

let private capabilities =
    ActionCapabilities.tryCreate 1 [ ActionCapability.Reply ] |> requireOk

let private capabilityView =
    ContextCapabilities.create Revision.initial capabilities

let private requiredItemRef = RequiredContextRef.Limit(name "resource-limits")

let private requiredItem =
    RequiredContextItem.create requiredItemRef Revision.initial (content "all limits are finite")

let private requestWithItems requestEvent requestViews requiredItems pages =
    ContextRequest.tryCreate
        4
        (content "decide one transition")
        (content "return named changes and unconditional actions")
        thread
        requestViews
        requestEvent
        capabilityView
        requiredItems
        policy
        pages

let private requestWith requestEvent requestViews pages =
    requestWithItems requestEvent requestViews [ requiredItem ] pages

let private request =
    requestWith event views [ goalPage; historyPage; memoryPage ] |> requireOk

let private capacity maximumContextUnits availableRecordUnits responseReserve recoveryReserve maxReadValues =
    ContextCapacity.tryCreate maximumContextUnits availableRecordUnits responseReserve recoveryReserve maxReadValues
    |> requireOk

let ``minimum context and record reserves fail at exact boundaries`` () =
    Expect.isError (ContextCapacity.tryCreate -1L 10L 2L 2L 8) "a negative context limit is invalid"

    let minimum =
        Context.minimumRequiredUnits request |> requireOk |> ContextUnits.toInt64

    Expect.isError
        (Context.build (capacity (minimum - 1L) 10L 4L 6L 8) request)
        "one unit below the honest minimum prevents dispatch"

    let exact = Context.build (capacity minimum 10L 4L 6L 8) request |> requireOk

    Expect.equal
        (ContextAccounting.totalContextUnits (ModelContext.accounting exact)
         |> ContextUnits.toInt64)
        minimum
        "the exact minimum context boundary is accepted"

    match Context.build (capacity 100000L 9L 4L 6L 8) request with
    | Error(ContextBuildError.RecordReserveUnavailable(required, available)) ->
        Expect.equal (ContextUnits.toInt64 required) 10L "response and recovery reserves are both retained"
        Expect.equal (ContextUnits.toInt64 available) 9L "the actual record capacity is reported"
    | result -> failtestf "expected a record-reserve rejection, got %A" result

let ``omissions retain exact kind range count and continuation`` () =
    let minimum =
        Context.minimumRequiredUnits request |> requireOk |> ContextUnits.toInt64

    let context = Context.build (capacity minimum 10L 4L 6L 8) request |> requireOk

    let historyOmission =
        ModelContext.omissions context
        |> List.find (ContextOmission.kind >> (=) CandidateKind.History)

    Expect.equal (ContextOmission.count historyOmission) 3L "the materialized and unloaded suffix are both counted"

    Expect.equal
        (ContextRange.first (ContextOmission.range historyOmission))
        (CandidateRef.History historyOneId)
        "the first omitted history identity is exact"

    Expect.equal
        (ContextRange.last (ContextOmission.range historyOmission))
        (CandidateRef.History historyThreeId)
        "the known omitted range reaches the final identity"

    Expect.equal
        (ContextOmission.continuation historyOmission)
        (ContextContinuation.At(CandidateRef.History historyOneId))
        "materialized omitted content resumes at its exact identity"

    let expanded = Context.build (capacity 100000L 10L 4L 6L 8) request |> requireOk

    let remainingHistory =
        ModelContext.omissions expanded
        |> List.find (ContextOmission.kind >> (=) CandidateKind.History)

    Expect.equal (ContextOmission.count remainingHistory) 2L "only the unloaded history suffix remains omitted"

    Expect.equal
        (ContextOmission.continuation remainingHistory)
        (ContextContinuation.At(CandidateRef.History historyTwoId))
        "the page continuation remains inspectable"

let ``context preserves sources order and the triggering event last`` () =
    let context = Context.build (capacity 100000L 10L 4L 6L 8) request |> requireOk

    let selectedHistory =
        ModelContext.selectedCandidates context
        |> List.choose (function
            | ContextCandidate.History history -> Some history
            | ContextCandidate.Goal _
            | ContextCandidate.Memory _ -> None)
        |> List.exactlyOne

    Expect.equal
        (HistoryCandidate.source selectedHistory)
        (HistorySource.Event source)
        "history attribution is retained"

    Expect.equal
        (HistoryCandidate.kind selectedHistory)
        (HistoryCandidateKind.Event EventKind.Input)
        "the exact event kind is retained"

    Expect.equal (HistoryCandidate.recordedAt selectedHistory) (Instant 7000L) "the recorded time is retained"

    Expect.equal
        (HistoryCandidate.detail selectedHistory)
        (HistoryDetail.Available(content (String.replicate 2048 "h")))
        "available history remains explicit"

    Expect.equal
        (SelectionPolicy.mode (ModelContext.policy context))
        ContextSelectionMode.OrderedPrefixes
        "the actual bounded selection algorithm is structural metadata"

    Expect.equal
        (ModelContext.measurementPolicy context)
        ContextMeasurementPolicy.LogicalUtf8V1
        "the accounting policy is recorded with the context"

    match ModelContext.sequence context |> List.last with
    | ContextSequenceItem.TriggeringEvent actual ->
        Expect.equal (AgentEvent.id actual) eventId "the trigger follows candidates"
    | item -> failtestf "expected the triggering event last, got %A" item

    Expect.equal
        (ModelContext.requiredItems context)
        [ requiredItem ]
        "inspectable open-work capability and limit details remain structural"

let ``read set covers required views and every materialized current candidate`` () =
    let context = Context.build (capacity 100000L 10L 4L 6L 8) request |> requireOk
    let currentReads = ModelContext.currentReadSet context

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.State CurrentStateRef.Profile) currentReads)
        (Some Revision.initial)
        "profile is always read"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.State(CurrentStateRef.Goal goalOneId)) currentReads)
        (Some Revision.initial)
        "all goal identities are read"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.State(CurrentStateRef.Goal goalTwoId)) currentReads)
        (Some Revision.initial)
        "the complete goal set is read"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.State(CurrentStateRef.Memory memoryOneId)) currentReads)
        (Some Revision.initial)
        "a measured memory candidate enters the read set even when omitted"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.State(CurrentStateRef.Memory memoryTwoId)) currentReads)
        None
        "unloaded remainder metadata does not pretend to read current memory content"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.State(CurrentStateRef.History historyOneId)) currentReads)
        (Some Revision.initial)
        "materialized history detail is protected from concurrent retirement"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.Thread threadId) currentReads)
        (Some Revision.initial)
        "thread position and working directory are versioned current input"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.Capabilities threadId) currentReads)
        (Some Revision.initial)
        "the offered capability set is versioned"

    Expect.equal
        (ContextReadSet.tryFind (ContextCurrentRef.Required requiredItemRef) currentReads)
        (Some Revision.initial)
        "open work and limit details carry their own versions"

    Expect.isError
        (Context.build (capacity 100000L 10L 4L 6L 7) request)
        "the complete eight-value read set is bounded rather than silently truncated"

let ``context request rejects mixed snapshots and incomplete policies`` () =
    let wrongThreadEvent =
        AgentEvent.tryAdmit
            contentLimits
            eventId
            otherThreadId
            source
            EventKind.Input
            [ exact "wrong thread" |> AgentContent.Text ]
        |> requireOk

    Expect.isError
        (requestWith wrongThreadEvent views [ goalPage; historyPage; memoryPage ])
        "the trigger must belong to the selected thread"

    Expect.isError
        (requestWith event views [ goalPage; historyPage ])
        "every declared candidate kind has completeness metadata"

    let changedMemory =
        Memory.create memoryOneId (Revision.next Revision.initial |> requireOk) (Memory.body memoryOne) MemoryPin.Pinned

    let staleMemoryPage =
        CandidatePage.tryCreate 1 CandidateKind.Memory [ ContextCandidate.Memory changedMemory ] None
        |> requireOk

    Expect.isError
        (requestWith event views [ goalPage; historyPage; staleMemoryPage ])
        "candidate values must come from the same current snapshot"

    Expect.isError
        (CandidateRemainder.tryCreate
            1L
            (CandidateRef.Memory memoryTwoId)
            (CandidateRef.Memory memoryTwoId)
            (ContextContinuation.At(CandidateRef.Memory memoryOneId)))
        "a continuation cannot skip the first remaining identity"

    Expect.isError
        (CandidateRemainder.tryCreate
            1L
            (CandidateRef.History historyTwoId)
            (CandidateRef.History historyThreeId)
            (ContextContinuation.At(CandidateRef.History historyTwoId)))
        "a one-item remainder cannot name two different range endpoints"

    Expect.isError
        (CandidateRemainder.tryCreate
            2L
            (CandidateRef.History historyTwoId)
            (CandidateRef.History historyTwoId)
            (ContextContinuation.At(CandidateRef.History historyTwoId)))
        "a multi-item remainder cannot collapse its known range to one identity"

    Expect.isError
        (SelectionPolicy.tryCreate (nonBlank "incomplete-prefix-policy") [ CandidateKind.Goal; CandidateKind.History ])
        "a policy cannot silently omit an entire candidate kind"

let ``history pages require durable recorded order`` () =
    let earlier =
        HistoryCandidate.create
            historyTwoId
            threadId
            (historyPosition 8L)
            Revision.initial
            (Instant 8000L)
            (HistorySource.Event source)
            HistoryCandidateKind.Reply
            (HistoryDetail.Available(content "earlier"))

    let later =
        HistoryCandidate.create
            historyThreeId
            otherThreadId
            (historyPosition 9L)
            Revision.initial
            (Instant 9000L)
            (HistorySource.Agent(AgentId.derive [ "context-agent" ] |> requireOk))
            HistoryCandidateKind.ActionResult
            (HistoryDetail.Available(content "later"))

    Expect.isOk
        (CandidatePage.tryCreate
            4
            CandidateKind.History
            [ ContextCandidate.History earlier; ContextCandidate.History later ]
            None)
        "ascending durable positions preserve recorded order across sourced threads"

    Expect.isError
        (CandidatePage.tryCreate
            4
            CandidateKind.History
            [ ContextCandidate.History later; ContextCandidate.History earlier ]
            None)
        "a caller cannot relabel reversed history as recorded order"

    let duplicatePosition =
        HistoryCandidate.create
            historyThreeId
            threadId
            (historyPosition 8L)
            Revision.initial
            (Instant 8100L)
            (HistorySource.Event source)
            HistoryCandidateKind.Failure
            (HistoryDetail.Unavailable(nonBlank "retired by accepted compaction"))

    Expect.isError
        (CandidatePage.tryCreate
            4
            CandidateKind.History
            [ ContextCandidate.History earlier; ContextCandidate.History duplicatePosition ]
            None)
        "durable history positions are unique"

    Expect.equal
        (HistoryCandidate.detail duplicatePosition)
        (HistoryDetail.Unavailable(nonBlank "retired by accepted compaction"))
        "retired detail is an explicit disposition, not invented replacement content"

let ``required current inputs have canonical order`` () =
    let operationRef =
        RequiredContextRef.OpenOperation(ActionId.derive [ "context-open-operation" ] |> requireOk)

    let operation =
        RequiredContextItem.create operationRef Revision.initial (content "running operation")

    let pages = [ memoryPage; historyPage; goalPage ]

    let first =
        requestWithItems event views [ requiredItem; operation ] pages
        |> requireOk
        |> Context.build (capacity 100000L 10L 4L 6L 9)
        |> requireOk

    let second =
        requestWithItems event views [ operation; requiredItem ] pages
        |> requireOk
        |> Context.build (capacity 100000L 10L 4L 6L 9)
        |> requireOk

    Expect.equal first second "set-like current inputs and page order cannot perturb the exact context"

let ``bounded selection is deterministic and never exceeds capacity`` (NonNegativeInt extra) =
    let minimum =
        Context.minimumRequiredUnits request |> requireOk |> ContextUnits.toInt64

    let maximum = minimum + int64 (extra % 8192)
    let available = capacity maximum 10L 4L 6L 8
    let first = Context.build available request |> requireOk
    let second = Context.build available request |> requireOk

    let total =
        ContextAccounting.totalContextUnits (ModelContext.accounting first)
        |> ContextUnits.toInt64

    first = second
    && total <= maximum
    && ModelContext.thread first = thread
    && CurrentViews.profile views = Profile.create Revision.initial (content "persistent profile")

let tests =
    testList
        "Galatea.Core.ContextTests"
        [ testList
              "unit"
              [ testCase
                    "minimum context and record reserves fail at exact boundaries"
                    ``minimum context and record reserves fail at exact boundaries``
                testCase
                    "omissions retain exact kind range count and continuation"
                    ``omissions retain exact kind range count and continuation``
                testCase
                    "context preserves sources order and the triggering event last"
                    ``context preserves sources order and the triggering event last``
                testCase
                    "read set covers required views and every materialized current candidate"
                    ``read set covers required views and every materialized current candidate``
                testCase
                    "context request rejects mixed snapshots and incomplete policies"
                    ``context request rejects mixed snapshots and incomplete policies``
                testCase "history pages require durable recorded order" ``history pages require durable recorded order``
                testCase "required current inputs have canonical order" ``required current inputs have canonical order``
                testPropertyWithConfig
                    fsConfig
                    "bounded selection is deterministic and never exceeds capacity"
                    ``bounded selection is deterministic and never exceeds capacity`` ] ]
