module Galatea.Core.ContextTests

open Expecto
open Galatea.Core

let private requireOk =
    function
    | Ok value -> value
    | Error error -> failtestf "expected valid context value: %A" error

let private contentLimits: ContentLimits =
    { maxParts = 4
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 512L }

let private content value =
    [ ExactText.tryCreate 4096L value |> requireOk |> ContentPart.Text ]
    |> AgentContent.tryCreate contentLimits
    |> requireOk

let private nonBlank value =
    ExactText.tryCreate 4096L value
    |> requireOk
    |> NonBlankText.tryCreate
    |> requireOk

let private threadId = ThreadId.derive [ "context-thread" ] |> requireOk
let private otherThreadId = ThreadId.derive [ "other-context-thread" ] |> requireOk
let private eventId = EventId.derive [ "context-event" ] |> requireOk
let private source = EventSource.tryCreate "stdin" "terminal" None |> requireOk

let private event =
    AgentEvent.tryAdmit
        contentLimits
        eventId
        threadId
        source
        EventKind.Input
        [ ExactText.tryCreate 4096L "decide" |> requireOk |> ContentPart.Text ]
    |> requireOk

let private thread =
    ThreadContext.tryCreate threadId 9L (nonBlank "/work/galatea") |> requireOk

let private permissions =
    DecisionPermissions.tryCreate 1 [ DecisionPermission.Call Capability.Reply ]
    |> requireOk

let private evidence =
    Evidence.tryCreate 1 [ EvidenceRef.Event eventId ] |> requireOk

let private memory id pin value =
    Memory.create id (MemoryBody.create (content value) evidence MemoryKind.Observation) pin

let private history number value =
    HistoryCandidate.create
        (EventId.derive [ "history"; string number ] |> requireOk |> HistoryId.ofEvent)
        (HistoryPosition.tryCreate (int64 number) |> requireOk)
        (Instant(int64 number))
        (HistorySource.Event source)
        (HistoryCandidateKind.Event EventKind.Input)
        (HistoryDetail.Available(content value))

let private views goals memories =
    CurrentViews.tryCreate { maxGoals = 4; maxMemoryItems = 4 } (Profile.create (content "profile")) goals memories
    |> requireOk

let private build maximum currentViews historyValues omitted =
    Context.build
        maximum
        (content "follow the instruction")
        (content "return a decision")
        thread
        currentViews
        event
        permissions
        historyValues
        omitted

let ``context always includes required input and reports invalid bounds`` () =
    let currentViews = views [] []
    let context = build 1_000_000L currentViews [] 3L |> requireOk

    Expect.equal (ModelContext.thread context) thread "thread context is retained"
    Expect.equal (ModelContext.profile context) (CurrentViews.profile currentViews) "profile is retained"
    Expect.equal (ModelContext.event context) event "the triggering event is retained"
    Expect.equal (ModelContext.permissions context) permissions "decision permissions are retained"
    Expect.equal (ModelContext.omissions context).history 3L "older durable facts remain counted"
    Expect.equal (build 0L currentViews [] 0L) (Error ContextBuildError.InvalidLimit) "zero is not a budget"

    Expect.equal
        (build 1L currentViews [] 0L)
        (Error ContextBuildError.RequiredContentTooLarge)
        "required input cannot be truncated"

let ``context rejects an event from another thread`` () =
    let wrong =
        AgentEvent.tryAdmit contentLimits eventId otherThreadId source EventKind.Input []
        |> requireOk

    let result =
        Context.build
            1_000_000L
            (content "instruction")
            (content "decision")
            thread
            (views [] [])
            wrong
            permissions
            []
            0L

    Expect.equal result (Error ContextBuildError.RequiredContentTooLarge) "one context belongs to one thread"

let ``bounded history keeps the newest facts in chronological order`` () =
    let large = String.replicate 2048 "h"
    let first = history 1 (large + "1")
    let second = history 2 (large + "2")
    let third = history 3 (large + "3")
    let context = build 3_200L (views [] []) [ first; second; third ] 4L |> requireOk

    Expect.equal (ModelContext.history context) [ third ] "the newest fitting suffix is retained"
    Expect.equal (ModelContext.omissions context).history 6L "stored and newly omitted facts are counted"

let ``pinned memory is selected before unpinned memory`` () =
    let large = String.replicate 2048 "m"
    let unpinnedId = MemoryItemId.derive [ "memory-unpinned" ] |> requireOk
    let pinnedId = MemoryItemId.derive [ "memory-pinned" ] |> requireOk
    let unpinned = memory unpinnedId MemoryPin.Unpinned (large + "u")
    let pinned = memory pinnedId MemoryPin.Pinned (large + "p")
    let context = build 3_200L (views [] [ unpinned; pinned ]) [] 0L |> requireOk

    Expect.equal (ModelContext.memories context) [ pinned ] "pinning controls bounded memory priority"
    Expect.equal (ModelContext.omissions context).memories 1L "the omitted memory is counted"

let tests =
    testList
        "Galatea.Core.ContextTests"
        [ testList
              "unit"
              [ testCase
                    "context always includes required input and reports invalid bounds"
                    ``context always includes required input and reports invalid bounds``
                testCase "context rejects an event from another thread" ``context rejects an event from another thread``
                testCase
                    "bounded history keeps the newest facts in chronological order"
                    ``bounded history keeps the newest facts in chronological order``
                testCase
                    "pinned memory is selected before unpinned memory"
                    ``pinned memory is selected before unpinned memory`` ] ]
