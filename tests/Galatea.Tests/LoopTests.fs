module Galatea.Tests.LoopTests

open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Tests.Fixtures

let private truncated = TurnContent.Truncated [ ContentBlock.Text "partial" ]
let private limit msg = Error(InferError.ContextLimit msg)
let private past = [ input "old"; answer; input "now" ]
let private doneTurn = final "done"

let private driver =
    testList
        "unit.loop"
        [
            testTask "repair is durable before input and never replays an interrupted call" {
                let initial = [ model (calls [ read "a"; read "b" ]); reply "b" ]
                let s = Scenario(initial, [ doneTurn ])
                let forbidden = tool "read" Parallel (fun _ _ _ -> failtest "replayed")
                s.Inbox.Add(User, "new", [])
                let! outcome = s.Run(tools = [ forbidden ])
                Expect.equal s.Events (History.repair (entries initial) @ [ input "new"; answer ]) "repair then input"
                Expect.isEmpty s.Lifecycle "no dispatch"
                Expect.equal outcome (Outcome.Finished "done") "steer"
            }
            testTask "repair precedes even the zero-step limit" {
                let initial = [ model (calls [ read "id" ]) ]
                let s = Scenario(initial, [])
                let! outcome = s.Run(maxSteps = 0)
                Expect.equal outcome Outcome.Exhausted "zero steps"
                Expect.equal s.Events (History.repair (entries initial)) "repair still persisted"
            }
            testTask "idle tails do not infer on reopen" {
                let saved = Event.Compaction(2L, "summary", None)

                for history, expected in
                    [
                        [], Outcome.Finished ""
                        [ input "q"; answer ], Outcome.Finished "done"
                        [ model (TurnContent.Refused "no") ], Outcome.Failed "no"
                        [ model truncated ], Outcome.Failed "Response truncated."
                        [ input "q"; answer; saved ], Outcome.Finished ""
                        past @ [ answer; saved ], Outcome.Finished "done"
                        past @ [ model (TurnContent.Refused "no"); saved ], Outcome.Failed "no"
                        past @ [ model truncated; saved ], Outcome.Failed "Response truncated."
                        [ answer; input "discard"; Event.Rewind 1L ], Outcome.Finished "done"
                    ] do
                    let s = Scenario(history, [])
                    let! outcome = s.Run()
                    Expect.equal outcome expected "last active response"
                    Expect.isEmpty s.Requests "no model request"
                    Expect.isEmpty s.Events "no append"
            }
            testTask "idle admission closes only after checking for a racing input" {
                let s = Scenario([ input "old"; answer ], [ final "new" ])
                let modes = ResizeArray<DrainMode>()

                let drain mode =
                    modes.Add mode

                    if mode = DrainMode.FinishIfEmpty && s.Events.IsEmpty then
                        [ User, "late", [] ]
                    else
                        []

                let! outcome = s.Run({ s.Ports with drainInputs = drain })
                Expect.equal outcome (Outcome.Finished "new") "new answer"
                Expect.equal s.Events [ input "late"; model (final "new") ] "racing prompt processed"

                Expect.sequenceEqual
                    modes
                    [ DrainMode.Continue; DrainMode.FinishIfEmpty; DrainMode.FinishIfEmpty ]
                    "idle and final text both check admission"
            }
            testTask "a steer at FinalText consumes the remaining step budget in the same loop" {
                let s = Scenario([ input "start" ], [ doneTurn ])

                let drain mode =
                    match mode with
                    | DrainMode.Continue -> []
                    | DrainMode.FinishIfEmpty ->
                        Expect.equal s.Events [ answer ] "answer committed before final drain"
                        [ User, "late", [] ]

                let! outcome = s.Run({ s.Ports with drainInputs = drain }, maxSteps = 1)
                Expect.equal outcome Outcome.Exhausted "no fresh budget"
                Expect.equal s.Requests.Length 1 "single inference"
                Expect.equal s.Events [ answer; input "late" ] "steer committed"
            }
            testTask "final drain persists a mid-inference steer and concatenates visible text only" {
                let finalBlocks =
                    TurnContent.FinalText [ ContentBlock.Text "a"; opaque; ContentBlock.Text "b" ]

                let s = Scenario([ input "start" ], [ doneTurn; finalBlocks ])

                let infer ctx specs ct =
                    if s.Requests.IsEmpty then
                        s.Inbox.Add(User, "steer", [ media ])

                    s.Ports.infer ctx specs ct

                let! outcome = s.Run({ s.Ports with infer = infer })
                Expect.equal outcome (Outcome.Finished "ab") "text"

                Expect.equal
                    s.Events
                    [ answer; Event.Input(User, "steer", [ media ]); model finalBlocks ]
                    "steer is durable"

                Expect.equal
                    (List.last s.Requests[1].messages)
                    (Message.Prompt(User, "steer", [ media ]))
                    "next request"
            }
            testTask "a steer after final text resets truncation and identical failure streaks" {
                let failed id = calls [ read id ]

                let s =
                    Scenario(
                        [ input "start" ],
                        [
                            failed "a"
                            failed "b"
                            truncated
                            truncated
                            doneTurn
                            truncated
                            failed "c"
                            doneTurn
                        ]
                    )

                let drain mode =
                    if mode = DrainMode.FinishIfEmpty && s.Requests.Length = 5 then
                        [ User, "next", [] ]
                    else
                        []

                let! outcome = s.Run({ s.Ports with drainInputs = drain })
                Expect.equal outcome (Outcome.Finished "done") "new response"
                Expect.equal s.Notices.Length 3 "only continuation notices"
            }
            testTask "two continuation notices then fail on the third truncation" {
                let s = Scenario([ input "start" ], List.replicate 3 truncated)
                let! outcome = s.Run()
                expectFailed outcome
                Expect.equal s.Notices.Length 2 "cap"
                Expect.equal s.Events.Length 5 "three model turns and two notices"

                for i in [ 1; 2 ] do
                    Expect.equal
                        (List.last s.Requests[i].messages)
                        (Message.Prompt(Notice, s.Notices[i - 1], []))
                        "continue"
            }
            testTask "the truncation cap resets after a tool turn" {
                let s =
                    Scenario([ input "start" ], [ truncated; truncated; calls [ read "a" ]; truncated; doneTurn ])

                let! outcome = s.Run()
                Expect.equal outcome (Outcome.Finished "done") "non-consecutive"
                Expect.equal s.Notices.Length 3 "new streak"
            }
            testTask "refusal persists and fails with its reason" {
                let refused = TurnContent.Refused "no"
                let s = Scenario([ input "q" ], [ refused ])
                let! outcome = s.Run()
                Expect.equal outcome (Outcome.Failed "no") "reason"
                Expect.equal s.Events [ model refused ] "recorded"
            }
            testTask "the step guard stops before the next budget or model call" {
                let s = Scenario([ input "q" ], [ calls [ read "a" ]; calls [ read "b" ] ])
                let mutable checks = 0

                let budget () =
                    checks <- checks + 1
                    BudgetStatus.Ok

                let! outcome = s.Run({ s.Ports with budgetStatus = budget }, maxSteps = 2)
                Expect.equal outcome Outcome.Exhausted "maxSteps"
                Expect.equal (checks, s.Requests.Length, s.Results.Length) (2, 2, 2) "exact bound"
            }
            testTask "soft warning occurs once, then exhaustion stops before input admission" {
                let s = Scenario([ input "q" ], [ truncated; truncated ])

                let budget () =
                    if s.Requests.Length = 2 then
                        s.Inbox.Add(User, "pending", [])
                        BudgetStatus.Exhausted
                    else
                        BudgetStatus.SoftWarning "low"

                let! outcome = s.Run({ s.Ports with budgetStatus = budget })
                Expect.equal outcome Outcome.Exhausted "budget"
                Expect.equal (List.filter ((=) "low") s.Notices) [ "low" ] "deduplicated"
                Expect.equal s.Inbox.Count 1 "queued input retained"
            }
            testTask "a soft warning on an idle tail leaves the next reopen idle" {
                let log = [ input "q"; answer ]
                let s = Scenario(log, [])
                let budget () = BudgetStatus.SoftWarning "low"
                let! first = s.Run({ s.Ports with budgetStatus = budget })
                let reopened = Scenario(log @ s.Events, [])
                let! second = reopened.Run()
                Expect.equal first (Outcome.Finished "done") "original answer"
                Expect.equal second first "still idle"
                Expect.isEmpty (s.Events @ reopened.Events) "no orphan notice"
                Expect.isEmpty (s.Requests @ reopened.Requests) "no inference"
            }
            testCaseTask "pre-cancelled and in-flight model cancellation return Cancelled"
            <| fun () ->
                task {
                    use stop = new CancellationTokenSource()
                    let s = Scenario([ input "q" ], [])

                    let infer _ _ _ =
                        stop.Cancel()
                        Task.FromCanceled<Result<TurnContent * Usage option, InferError>>(stop.Token)

                    let! outcome = s.Run({ s.Ports with infer = infer }, ct = stop.Token)
                    Expect.equal outcome Outcome.Cancelled "provider cancellation"
                    let! again = s.Run(ct = stop.Token)
                    Expect.equal again Outcome.Cancelled "before inference"
                    Expect.isEmpty s.Events "no response"
                }
            testTask "other provider errors do not cause compaction or retry" {
                let s = Scenario(past, [])

                let infer _ _ _ =
                    Task.FromResult(Error(InferError.Other "offline"))

                let! outcome = s.Run({ s.Ports with infer = infer })
                Expect.equal outcome (Outcome.Failed "offline") "propagate"
                Expect.isEmpty s.Events "no response"
            }
        ]

let private compaction =
    testList
        "unit.compaction"
        [
            testTask "anchor triggers only the threshold, summary preserves the exact prefix, note and recent rounds" {
                let note =
                    { call "note" "n" with
                        args = """{"content":"keep this exact note"}"""
                    }

                let older = [ input "old"; model (calls [ note ]); reply "n"; input "more"; answer ]

                let recent =
                    [
                        for i in 1..3 do
                            model (calls [ read (string i) ])
                            reply (string i)
                    ]

                let log = older @ recent @ [ input "now" ]
                let s = Scenario(log, [ doneTurn ])
                let mutable anchors = 0

                let estimate anchored (summary: string option) (window: Entry list) _ =
                    if anchored then
                        anchors <- anchors + 1
                        101L
                    elif summary.IsSome then
                        150L
                    else
                        200L + int64 window.Length

                let summarize ctx _ _ =
                    Expect.equal ctx (Context.project "system" (entries older)) "unmodified resolved prefix"
                    Task.FromResult(Ok("summary", None))

                let! outcome =
                    s.Run(
                        { s.Ports with
                            summarize = summarize
                            estimate = estimate
                        },
                        threshold = 100L
                    )

                Expect.equal outcome (Outcome.Finished "done") "done"
                Expect.equal anchors 1 "anchor only for threshold"

                Expect.equal
                    s.Requests.Head.messages
                    (Context.project "system" (entries (recent @ [ input "now" ]))).messages
                    "three recent rounds"

                Expect.stringContains s.Requests.Head.summary.Value "keep this exact note" "successful note"

                Expect.equal
                    (Context.project "system" (entries (log @ [ s.Events.Head ])))
                    s.Requests.Head
                    "durable cut"
            }
            testTask "context limits allow three progressively smaller retries in a single step" {
                for succeeds in [ true; false ] do
                    let rounds =
                        [
                            for i in 1..10 do
                                input (string i)
                                answer
                        ]

                    let s = Scenario(rounds @ [ input "pending" ], [])
                    let sizes = ResizeArray<int>()

                    let infer (ctx: Context) _ _ =
                        sizes.Add ctx.messages.Length
                        Expect.equal (List.last ctx.messages) (Message.Prompt(User, "pending", [])) "pending preserved"

                        if succeeds && sizes.Count = 4 then
                            Task.FromResult(Ok(doneTurn, None))
                        else
                            Task.FromResult(limit (string sizes.Count))

                    let! outcome = s.Run({ s.Ports with infer = infer }, maxSteps = 1)

                    Expect.equal
                        outcome
                        (if succeeds then
                             Outcome.Finished "done"
                         else
                             Outcome.Failed "4")
                        "bounded retries"

                    Expect.sequenceEqual sizes [ 21; 11; 5; 1 ] "progressive cuts"
                    Expect.equal (s.Events |> List.filter _.IsCompaction |> List.length) 3 "three durable drops"
            }
            testTask "fallback with no settled cuts tries pinned candidates with the original window" {
                for log in
                    [
                        [ input "first" ]
                        [ input "old"; answer; Event.Compaction(2L, "saved", None); input "pending" ]
                    ] do
                    let s = Scenario(log, [ doneTurn ])
                    let expected = Context.project "system" (entries log)
                    let mutable attempts = 0

                    let infer ctx tools ct =
                        Expect.equal ctx expected "no prompt or summary lost"
                        attempts <- attempts + 1

                        if attempts < 3 then
                            Task.FromResult(Error(InferError.CompactAndRetry 1L))
                        else
                            s.Ports.infer ctx tools ct

                    let! outcome = s.Run({ s.Ports with infer = infer }, maxSteps = 1)
                    Expect.equal outcome (Outcome.Finished "done") "later fallback can still succeed"
                    Expect.equal s.Events [ answer ] "no empty compaction"
            }
            testTask "fallback compaction drops only after a window error or a non-shrinking summary" {
                for reply, expected in
                    [
                        limit "overflow", Outcome.Finished "done"
                        Ok("too large", Some usage), Outcome.Finished "done"
                        Error(InferError.Other "summary failed"), Outcome.Failed "summary failed"
                    ] do
                    let s = Scenario(past, [ doneTurn ])
                    let mutable first = true

                    let infer ctx tools ct =
                        if first then
                            first <- false
                            Task.FromResult(Error(InferError.CompactAndRetry 2L))
                        else
                            s.Ports.infer ctx tools ct

                    let summarize ctx _ _ =
                        Expect.equal ctx (Context.project "system" (entries [ input "old"; answer ])) "settled prefix"
                        Task.FromResult reply

                    let ports =
                        { s.Ports with
                            infer = infer
                            summarize = summarize
                            estimate = fun _ _ _ _ -> 3L
                        }

                    let! outcome = s.Run(ports, maxSteps = 1)
                    Expect.equal outcome expected "fallback within original step"
                    Expect.equal s.Spend (if Result.isOk reply then [ usage ] else []) "discarded summary charged once"

                    if expected.IsFailed then
                        Expect.isEmpty s.Events "terminal summary error preserves history"
                    else
                        let retry = List.exactlyOne s.Requests
                        Expect.equal retry.messages [ Message.Prompt(User, "now", []) ] "pending input preserved"
                        Expect.stringContains retry.summary.Value "omitted" "lossy drop"
            }
            testTask "proactive summary spend can exhaust the budget before inference" {
                for shrinks in [ true; false ] do
                    let s = Scenario(past, [ doneTurn ])

                    let ports =
                        { s.Ports with
                            summarize = fun _ _ _ -> Task.FromResult(Ok("saved", Some usage))
                            estimate = fun _ summary _ _ -> if shrinks && summary.IsSome then 1L else 3L
                            budgetStatus =
                                fun () ->
                                    if s.Spend.IsEmpty then
                                        BudgetStatus.Ok
                                    else
                                        BudgetStatus.Exhausted
                        }

                    let! outcome = s.Run(ports, threshold = 2L)
                    Expect.equal outcome Outcome.Exhausted "summary consumed the remaining budget"
                    Expect.equal s.Spend [ usage ] "charged once even if discarded"

                    Expect.equal
                        s.Events
                        [
                            if shrinks then
                                Event.Compaction(2L, "saved", Some usage)
                        ]
                        "durable cut"

                    Expect.isEmpty s.Requests "no main inference"
            }
            testTask "reactive compaction rechecks the budget before retrying" {
                let s = Scenario(past, [])
                let mutable attempts = 0

                let infer _ _ _ =
                    attempts <- attempts + 1
                    Task.FromResult(limit "overflow")

                let budget () =
                    if s.Events.IsEmpty then
                        BudgetStatus.Ok
                    else
                        BudgetStatus.Exhausted

                let! outcome =
                    s.Run(
                        { s.Ports with
                            infer = infer
                            budgetStatus = budget
                        }
                    )

                Expect.equal outcome Outcome.Exhausted "budget exhausted during the drop"
                Expect.equal attempts 1 "no retry"
            }

            testTask "proactive compaction keeps the latest tool turn intact" {
                let old = [ input "old"; answer ]

                let current =
                    [ input "now"; model (calls [ read "a"; read "b" ]); reply "a"; reply "b" ]

                let expected = Context.project "system" (entries current)
                let s = Scenario(old @ current, [ doneTurn ])

                let summarize ctx _ _ =
                    Expect.equal ctx (Context.project "system" (entries old)) "only earlier turns"
                    Task.FromResult(Ok("saved", None))

                let! _ = s.Run({ s.Ports with summarize = summarize }, threshold = 1L)
                Expect.equal s.Events [ Event.Compaction(2L, "saved", None); answer ] "cut before latest turn"
                Expect.equal s.Requests [ { expected with summary = Some "saved" } ] "calls and results retained"

                let single = Scenario(current, [ doneTurn ])
                let! _ = single.Run(threshold = 1L)
                Expect.equal single.Events [ answer ] "no earlier cut"
                Expect.equal single.Requests [ expected ] "unmodified tool turn"

                let reopened = Scenario(old @ current @ [ s.Events.Head ], [ doneTurn ])
                let! _ = reopened.Run(threshold = 1L)
                Expect.equal reopened.Requests s.Requests "a trailing marker still protects the tool turn"
            }
            testTask "summary errors stop before inference without changing history" {
                let s = Scenario(past, [])

                let summarize _ _ _ =
                    Task.FromResult(Error(InferError.Other "offline"))

                let! outcome = s.Run({ s.Ports with summarize = summarize }, threshold = 1L)
                Expect.equal outcome (Outcome.Failed "offline") "summary failure"
                Expect.isEmpty s.Events "no compaction"
                Expect.isEmpty s.Requests "no inference"
            }
            testTask "a failing summary that exhausts the budget still reports the summary failure" {
                let s = Scenario(past, [])
                let mutable exhausted = false

                let summarize _ _ _ =
                    exhausted <- true
                    Task.FromResult(Error(InferError.Other "summary refused"))

                let budget () =
                    if exhausted then
                        BudgetStatus.Exhausted
                    else
                        BudgetStatus.Ok

                let! outcome =
                    s.Run(
                        { s.Ports with
                            summarize = summarize
                            budgetStatus = budget
                        },
                        threshold = 1L
                    )

                Expect.equal outcome (Outcome.Failed "summary refused") "preserve summary error"
                Expect.isEmpty s.Events "no compaction"
                Expect.isEmpty s.Requests "no inference"
            }
            testCaseTask "cancellation on a context limit prevents a lossy drop"
            <| fun () ->
                task {
                    use stop = new CancellationTokenSource()
                    let s = Scenario(past, [])

                    let infer _ _ _ =
                        stop.Cancel()
                        Task.FromResult(limit "overflow")

                    let! outcome = s.Run({ s.Ports with infer = infer }, ct = stop.Token)
                    Expect.equal outcome Outcome.Cancelled "cancelled provider"
                    Expect.isEmpty s.Events "no drop"
                }
            testTask "summarize just the resolved prefix, commit shrinking summary and record both spends" {
                let s = Scenario(past, [])
                let granted = tool "any" Serial (fun _ _ _ -> failtest "unexpected tool")
                let charge = { usage with output = 30L }

                let summarize ctx specs _ =
                    Expect.equal specs [ toolSpec granted ] "reuse tool prefix"

                    Expect.equal
                        ctx
                        (Context.project "system" (entries [ input "old"; answer ]))
                        "exclude pending input"

                    Task.FromResult(Ok("saved", Some usage))

                let infer ctx specs _ =
                    Expect.equal s.Events [ Event.Compaction(2L, "saved", Some usage) ] "persist before inference"
                    Expect.equal specs [ toolSpec granted ] "same tools"

                    Expect.equal
                        ctx
                        (Context.project "system" (entries (past @ s.Events)))
                        "request matches committed log"

                    Task.FromResult(Ok(doneTurn, Some charge))

                let! outcome =
                    s.Run(
                        { s.Ports with
                            summarize = summarize
                            infer = infer
                        },
                        threshold = 2L,
                        tools = [ granted ]
                    )

                Expect.equal outcome (Outcome.Finished "done") "answer"
                Expect.equal s.Spend [ usage; charge ] "exact spend order"
                Expect.equal (List.last s.Events) (Event.ModelTurn(doneTurn, Some charge)) "response usage"
            }
            testTask "equal and larger projections skip compaction but account for summary usage" {
                for extra in [ 0L; 1L ] do
                    let s = Scenario(past, [ doneTurn ])

                    let estimate _ (summary: string option) _ _ =
                        if summary.IsSome then 3L + extra else 3L

                    let summarize _ _ _ = Task.FromResult(Ok("long", Some usage))

                    let! _ =
                        s.Run(
                            { s.Ports with
                                summarize = summarize
                                estimate = estimate
                            },
                            threshold = 2L
                        )

                    Expect.equal s.Events [ answer ] "skip"
                    Expect.equal s.Spend [ usage ] "charge uncommitted summary"
                    Expect.equal s.Requests [ Context.project "system" (entries past) ] "original request"
            }
            testTask "threshold is strict and existing compaction markers do not create resolved turns" {
                for log, threshold in
                    [
                        past, 3L
                        [ input "q" ], 0L
                        [ input "q"; answer; Event.Compaction(2L, "old", None); input "new" ], 0L
                    ] do
                    let s = Scenario(log, [ doneTurn ])
                    let! _ = s.Run(threshold = threshold)
                    Expect.equal s.Events [ answer ] "no summarize"
            }
            testTask "summary overflow drops the oldest half and keeps the prompt" {
                let pastTurns =
                    [
                        for i in 1..8 do
                            input (string i)
                            answer
                    ]

                let s = Scenario(pastTurns @ [ input "new" ], [ doneTurn ])
                let mutable attempts = 0

                let summarize _ _ _ =
                    attempts <- attempts + 1
                    Task.FromResult(limit "summary overflow")

                let! outcome = s.Run({ s.Ports with summarize = summarize }, threshold = 1L)
                Expect.equal outcome (Outcome.Finished "done") "fallback"
                Expect.equal (attempts, s.Requests.Length) (1, 1) "one attempt"

                Expect.equal
                    s.Requests.Head.messages
                    (Context.project "system" (entries ((List.skip 8 pastTurns) @ [ input "new" ]))).messages
                    "keep last half and prompt"

                Expect.equal s.Events.Length 2 "one compaction"
                Expect.isEmpty s.Spend "no reported usage"
            }
            testTask "reactive fallback skips a whole tool group and retries once within the same step" {
                let log =
                    [
                        input "old"
                        model (calls [ read "a"; read "b" ])
                        reply "a"
                        reply "b"
                        input "new"
                    ]

                let s = Scenario(log, [])
                let mutable attempts = 0

                let infer (ctx: Context) _ _ =
                    attempts <- attempts + 1

                    if attempts = 1 then
                        Task.FromResult(limit "overflow")
                    else
                        Expect.equal ctx.messages [ Message.Prompt(User, "new", []) ] "no orphan results"
                        Expect.isSome ctx.summary "recorded omission"
                        Expect.equal s.Events [ Event.Compaction(4L, ctx.summary.Value, None) ] "cut"
                        Task.FromResult(Ok(doneTurn, Some usage))

                let! outcome = s.Run({ s.Ports with infer = infer }, maxSteps = 1)
                Expect.equal outcome (Outcome.Finished "done") "retry"
                Expect.equal attempts 2 "exactly once"
                Expect.equal s.Spend [ usage ] "retry usage"
            }
            testTask "stop retrying as soon as all cutpoints have been used" {
                let s = Scenario([ input "a"; answer; input "b"; answer; input "c" ], [])
                let mutable attempts = 0

                let infer _ _ _ =
                    attempts <- attempts + 1
                    Task.FromResult(limit (string attempts))

                let! outcome = s.Run({ s.Ports with infer = infer })
                Expect.equal outcome (Outcome.Failed "3") "retry error"
                Expect.equal s.Events.Length 2 "both settled cuts"
            }
            testTask "cannot advance past the last compaction or discard an unresolved prompt" {
                for log in
                    [
                        [ input "q" ]
                        [ input "old"; answer; Event.Compaction(2L, "s", None); input "new" ]
                    ] do
                    let s = Scenario(log, [])
                    let infer _ _ _ = Task.FromResult(limit "no room")
                    let! outcome = s.Run({ s.Ports with infer = infer })
                    Expect.equal outcome (Outcome.Failed "no room") "no eligible cut"
                    Expect.isEmpty s.Events "no empty compaction"
            }
            testTask "a proactive commit cannot be repeated or rolled back by reactive fallback" {
                let s = Scenario(past, [])
                let summarize _ _ _ = Task.FromResult(Ok("s", None))
                let infer _ _ _ = Task.FromResult(limit "still too big")

                let! outcome =
                    s.Run(
                        { s.Ports with
                            summarize = summarize
                            infer = infer
                        },
                        threshold = 1L
                    )

                Expect.equal outcome (Outcome.Failed "still too big") "no further progress"
                Expect.equal s.Events [ Event.Compaction(2L, "s", None) ] "strict advance"

                let reopened = Scenario(past @ s.Events, [ doneTurn ])
                let! resumed = reopened.Run()
                Expect.equal resumed (Outcome.Finished "done") "resume after failed inference"
                Expect.equal reopened.Requests.Head.summary (Some "s") "reuse committed summary"
                Expect.equal reopened.Requests.Head.messages [ Message.Prompt(User, "now", []) ] "unanswered prompt"
            }
        ]

let tests = testList "driver" [ driver; compaction ]
