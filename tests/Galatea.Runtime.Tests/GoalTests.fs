module Galatea.Runtime.GoalTests

open System
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private setGoal (store: Store) session id revision objective instant =
    controlAt store session id instant (SessionControl.Goal(revision, objective))

let private goalForChecks (store: Store) session instant =
    setGoal store session "completion-goal" 0L (Some(exact "Finish checked output")) instant
    |> ignore

    store.Goal session |> ok |> Option.get

let private prepare (store: Store) root =
    (admit store root "message" "Goal on this task.").session

let private goalCase name run =
    storeCase name (fun store root -> run store root (prepare store root))

let private ready (store: Store) session =
    store.PendingInputs session
    |> ok
    |> List.filter (fun input -> input.kind = InputKind.Continuation)

let private checkCalls (store: Store) root names =
    let session = prepare store root
    let declarations = names |> List.distinct |> List.map declaration

    let _, observation =
        store.BeginModelStep(sessionRequest store session declarations, Instant 1L)
        |> ok

    let turnReply =
        { response (
              names
              |> List.mapi (fun i name -> toolCallArgs (string i) name """{"name":"tests"}""")
          ) with
            stopReason = StopReason.ToolUse }

    let _, calls, _ =
        store.CommitTurn(limits, observation.id, turnReply, allowExec, Instant 2L) |> ok

    session, calls

let tests =
    testList
        "goals"
        [ testList
              "integration"
              [ goalCase "goal updates reject stale revisions and preserve duplicate receipts" (fun store _ session ->
                    let change id revision value =
                        store.ApplyControl(
                            limits,
                            session,
                            id,
                            owner,
                            SessionControl.Goal(revision, value),
                            Instant 1L
                        )

                    let first = change "create" 0L (Some(exact "original")) |> ok
                    change "other" 1L (Some(exact "newer")) |> ok |> ignore
                    let before = store.PendingInputs session |> ok

                    Expect.isError (change "stale" 1L (Some(exact "stale draft"))) "unseen concurrent edit is rejected"
                    Expect.equal (store.PendingInputs session |> ok) before "conflict admits no input or continuation"

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).definition
                        (exact "newer")
                        "newer definition survives"

                    let duplicate = change "create" 0L (Some(exact "original")) |> ok
                    Expect.equal duplicate.entry first.entry "redelivery keeps its receipt after revision changes"
                    Expect.isTrue duplicate.duplicate "revision guard runs after deduplication"

                    Expect.isError
                        (change "create" 1L (Some(exact "original")))
                        "precondition belongs to request identity"

                    Expect.isError (change "clear-stale" 1L None) "stale clear cannot cancel newer work"
                    change "clear" 2L None |> ok |> ignore
                    Expect.equal (store.Goal session |> ok |> Option.get).revision 3L "clearing invalidates old drafts"

                    Expect.isError
                        (change "after-clear" 2L (Some(exact "stale")))
                        "cleared goal cannot be revived by old draft"

                    change "fresh" 3L (Some(exact "fresh")) |> ok |> ignore
                    controlAt store session "cancel" (Instant 2L) SessionControl.Cancel |> ignore

                    Expect.isError
                        (change "after-cancel" 4L (Some(exact "stale")))
                        "cancelled goal cannot be revived by old draft")
                goalCase
                    "cancelling a goal revision stops only its work and retains late outcomes"
                    (fun store _ session ->
                        let sessionBinding = (store.Session session |> ok |> Option.get).binding

                        let tool identity =
                            store.Transact(fun tx ->
                                let call =
                                    { id = CallId.derive [ identity ] |> ok
                                      session = session
                                      position = StoreRecords.nextPosition tx
                                      parent = None
                                      target =
                                        CallTarget.Tool(
                                            { name = "work"
                                              arguments = exact "{}" },
                                            None
                                        )
                                      binding = sessionBinding
                                      resources = CallResources.execution None }

                                StoreRecords.enqueueTool tx call
                                call)
                            |> ok

                        let unrelated = tool "ordinary"

                        setGoal store session "goal1" 0L (Some(exact "First objective")) (Instant 1L)
                        |> ignore

                        let queued = tool "queued"
                        let active = tool "running"
                        let _, effect = store.StartTool(active.id, Instant 2L) |> ok

                        let req =
                            sessionRequest store session []
                            |> withFacts (fun f -> { f with prefixDigest = "instructions" })

                        let model, observation = store.BeginModelStep(req, Instant 3L) |> ok

                        setGoal store session "goal2" 1L (Some(exact "New objective")) (Instant 4L)
                        |> ignore

                        let newer = tool "new-goal"
                        let readyIds = store.PendingInputs session |> ok |> List.map _.id

                        store.Transact(fun tx -> StoreRecords.cancelCalls tx limits session (Instant 5L) (Some 1L))
                        |> ok
                        |> ignore

                        Expect.isTrue (store.CallCancelled model.id |> ok) "old running model is signalled"

                        Expect.isFalse
                            (store.CallCancelled unrelated.id |> ok)
                            "ordinary earlier work remains authorized"

                        Expect.isFalse (store.CallCancelled newer.id |> ok) "new revision remains authorized"

                        Expect.equal
                            (store.PendingInputs session |> ok |> List.map _.id)
                            readyIds
                            "new guidance and continuation survive"

                        let lateReply = billedResponse 5L 6L [ ModelItem.Text(body "Late old reply") ]

                        let completed, actions, replies =
                            store.CommitTurn(
                                limits,
                                observation.id,
                                lateReply,
                                (fun _ _ -> failtest "cancelled model admitted an action"),
                                Instant 6L
                            )
                            |> ok

                        Expect.isEmpty actions "a late old response cannot create task actions"
                        Expect.isEmpty replies "old goal text is not published"
                        Expect.equal completed.usage.outputTokens (Some 6L) "known usage is retained"

                        store.CompleteTool(
                            limits,
                            effect.id,
                            CallOutcome.Returned(Some(body "known effect")),
                            Instant 7L
                        )
                        |> ok
                        |> ignore

                        let outcomes = store.Observations() |> ok

                        Expect.isTrue
                            (outcomes
                             |> List.exists (fun item ->
                                 item.id = active.id
                                 && item.outcome = Some(
                                     CallOutcome.Returned(InvocationOutput.Tool(Some(body "known effect")))
                                 )))
                            "known tool effect is not erased"

                        Expect.isTrue
                            (outcomes
                             |> List.exists (fun item ->
                                 item.id = queued.id
                                 && match item.outcome with
                                    | Some(CallOutcome.Refused _) -> true
                                    | _ -> false))
                            "unstarted work is conclusively refused"

                        Expect.equal
                            (store.ReadyTools session |> ok |> List.map _.id |> Set.ofList)
                            (set [ unrelated.id; newer.id ])
                            "only unaffected work remains eligible"

                        let pending = store.PendingInputs session |> ok

                        let next =
                            { req with
                                facts =
                                    { req.facts with
                                        inputs = pending |> List.map _.id }
                                conversation = Transcript.appendInputs [] pending }

                        let replacement, _ = store.BeginModelStep(next, Instant 9L) |> ok

                        Expect.notEqual
                            replacement.id
                            model.id
                            "new goal continuation gives replacement request a new identity")
                testCase "goal creation revision and redelivery commit one ready continuation" (fun () ->
                    temporarySync (fun root ->
                        let session, source =
                            use store = Store.openDirectory root |> ok
                            let session = prepare store root

                            let first =
                                setGoal store session "goal1" 0L (Some(exact "Original task")) (Instant 1L)

                            let repeated =
                                setGoal store session "goal1" 0L (Some(exact "Original task")) (Instant 2L)

                            Expect.isTrue repeated.duplicate "redelivery acknowledged"
                            Expect.equal repeated.entry first.entry "same authorization"
                            Expect.equal (ready store session).Length 1 "one initial continuation"

                            store.RecordPresentation(
                                limits,
                                session,
                                store.PresentationEpoch session |> ok |> Option.get
                            )
                            |> ok

                            Expect.isError
                                (store.ApplyControl(
                                    limits,
                                    session,
                                    "goal1",
                                    owner,
                                    SessionControl.Goal(0L, Some(exact "Changed meaning")),
                                    Instant 3L
                                ))
                                "request identity cannot change its goal"

                            let revised =
                                setGoal store session "goal2" 1L (Some(exact "Revised task")) (Instant 4L)

                            let current = store.Goal session |> ok |> Option.get
                            Expect.equal current.revision 2L "revision advances once"
                            Expect.equal current.source revised.entry "records its authorizing Input"
                            Expect.equal (ready store session).Length 1 "old continuation retired atomically"

                            store.RecordPresentation(
                                limits,
                                session,
                                store.PresentationEpoch session |> ok |> Option.get
                            )
                            |> ok

                            let presented =
                                store.PendingInputs session
                                |> ok
                                |> List.filter (fun input -> input.kind = InputKind.Presentation)
                                |> List.map (fun input -> Content.preview input.content)
                                |> String.concat "\n"

                            Expect.stringContains
                                presented
                                "Revised task"
                                "presentation supplies the current direction"

                            Expect.isFalse
                                (presented.Contains("Original task", StringComparison.Ordinal))
                                "old presentation retired"

                            session, revised.entry

                        use restored = Store.openDirectory root |> ok
                        let current = restored.Goal session |> ok |> Option.get
                        Expect.equal current.source source "authorization survives restart"
                        Expect.equal current.state GoalState.Active "restart preserves the goal"
                        Expect.equal (ready restored session).Length 1 "restart creates no duplicate continuation"))
                goalCase "actions from an in-flight turn retain their admitted goal revision" (fun store _ session ->
                    setGoal store session "goal1" 0L (Some(exact "First task")) (Instant 1L)
                    |> ignore

                    let decl =
                        { declaration "check" with
                            contractKey = "check-v1" }

                    let call, observation =
                        store.BeginModelStep(sessionRequest store session [ decl ], Instant 2L) |> ok

                    setGoal store session "goal2" 1L (Some(exact "Revised task")) (Instant 3L)
                    |> ignore

                    let turnReply =
                        { response [ toolCallArgs "check" "check" """{"name":"tests"}""" ] with
                            stopReason = StopReason.ToolUse }

                    let _, children, _ =
                        store.CommitTurn(limits, observation.id, turnReply, allowExec, Instant 4L) |> ok

                    for recorded in call :: children do
                        let revision =
                            store.Transact(fun tx ->
                                StoreRecords.scalar
                                    tx
                                    "SELECT goal_revision FROM calls WHERE id = @id;"
                                    [ "@id", box (CallId.toText recorded.id) ]
                                |> unbox<int64>)
                            |> ok

                        Expect.equal revision 1L "old work is not relabelled as the new goal revision"

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).revision
                        2L
                        "current direction is independent"

                    Expect.equal (ready store session).Length 1 "the new revision still has its continuation")
                goalCase
                    "empty objectives and unauthorized goal controls have no partial effects"
                    (fun store _ session ->
                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                session,
                                "invalid",
                                owner,
                                SessionControl.Goal(0L, Some(exact " ")),
                                Instant 1L
                            ))
                            "empty objective refused"

                        Expect.isError
                            (store.ApplyControl(
                                limits,
                                session,
                                "foreign",
                                InputSource.Session(SessionId.ofSelector "another" |> ok),
                                SessionControl.Goal(0L, Some(exact "Goal")),
                                Instant 2L
                            ))
                            "source cannot grant a goal"

                        Expect.isNone (store.Goal session |> ok) "nothing persisted"
                        Expect.isEmpty (ready store session) "no orphan continuation"

                        setGoal store session "invalid" 0L (Some(exact "Valid now")) (Instant 3L)
                        |> ignore

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).revision
                            1L
                            "refused request did not reserve identity")
                goalCase "clearing a goal leaves ordinary guidance and cancel cannot revive it" (fun store _ session ->
                    setGoal store session "goal" 0L (Some(exact "Goal")) (Instant 1L) |> ignore
                    setGoal store session "clear" 1L None (Instant 2L) |> ignore

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).state
                        GoalState.Cancelled
                        "cleared pursuit is recorded"

                    Expect.isEmpty (ready store session) "queued automatic continuation retired"

                    Expect.isTrue
                        (store.PendingInputs session
                         |> ok
                         |> List.exists (fun input -> input.kind = InputKind.Message))
                        "ordinary guidance remains"

                    setGoal store session "next" 2L (Some(exact "Another task")) (Instant 3L)
                    |> ignore

                    controlAt store session "cancel" (Instant 4L) SessionControl.Cancel |> ignore
                    controlAt store session "resume" (Instant 5L) SessionControl.Resume |> ignore

                    Expect.equal
                        (store.Goal session |> ok |> Option.get).state
                        GoalState.Cancelled
                        "resume does not recreate cancelled goals"

                    Expect.isEmpty (ready store session) "old goal stays stopped")
                testCase "ordinary check output remains sourced evidence and cannot complete a Goal" (fun () ->
                    temporarySync (fun root ->
                        let session, calls =
                            use store = Store.openDirectory root |> ok
                            let session, calls = checkCalls store root [ "check"; "echo" ]
                            goalForChecks store session (Instant 3L) |> ignore

                            for index in 0..1 do
                                let _, observation = store.StartTool(calls[index].id, Instant 4L) |> ok

                                let observed =
                                    body (
                                        if index = 0 then
                                            """{"verdict":"pass"}"""
                                        else
                                            """{"verdict":"fail"}"""
                                    )

                                store.CompleteTool(
                                    limits,
                                    observation.id,
                                    CallOutcome.Returned(Some observed),
                                    Instant 5L
                                )
                                |> ok
                                |> ignore

                            Expect.equal
                                (store.Goal session |> ok |> Option.get).state
                                GoalState.Active
                                "verdict text cannot end Goal"

                            let inputs =
                                store.PendingInputs session
                                |> ok
                                |> List.filter (fun input ->
                                    match input.kind with
                                    | InputKind.ToolResult _ -> true
                                    | _ -> false)

                            Expect.equal inputs.Length 2 "both observations are retained"

                            Expect.equal
                                (inputs |> List.map _.source |> Set.ofList)
                                (calls |> List.map (fun call -> InputSource.Call call.id) |> Set.ofList)
                                "each observation retains its actual tool source"

                            session, calls

                        use store = Store.openDirectory root |> ok
                        let inputs = store.PendingInputs session |> ok

                        for call in calls do
                            Expect.isTrue
                                (inputs |> List.exists (fun input -> input.source = InputSource.Call call.id))
                                "source survives reopening"

                        Expect.equal
                            (store.Goal session |> ok |> Option.get).state
                            GoalState.Active
                            "reopening keeps Goal active"))
                goalCase
                    "an objective that cannot be presented is rejected and a maximal one is presented"
                    (fun store _ session ->
                        let large size = exact (String.replicate size "x")

                        let set id objective =
                            store.ApplyControl(
                                limits,
                                session,
                                id,
                                owner,
                                SessionControl.Goal(0L, Some objective),
                                Instant 1L
                            )

                        Expect.isError
                            (set "full" (large 65536))
                            "objective at content limit leaves no room for heading"

                        Expect.isError (set "near" (large 65500)) "the heading is counted"
                        Expect.isNone (store.Goal session |> ok) "rejection leaves no goal"
                        set "maximal" (large 65300) |> ok |> ignore
                        Expect.isSome (store.Goal session |> ok) "a presentable objective is accepted"

                        match store.PresentationEpoch session |> ok with
                        | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
                        | None -> ()

                        store.Conversation(session, limits) |> ok |> ignore)
                testCase "notices keep fitting text and shorten oversized text on character boundaries" (fun () ->
                    let small =
                        { limits with
                            maxInlineUtf8Bytes = 256L
                            maxPreviewUtf8Bytes = 1024L }

                    let notice text =
                        StoreRecords.notice small text |> Content.preview

                    Expect.equal (notice "short") "short" "fitting text is unchanged"

                    for unit in [ "x"; "\u00e9"; "\u754c"; "\U0001F600" ] do
                        for size in [ 100; 257; 5000 ] do
                            let actual = notice (String.replicate size unit)
                            Expect.isLessThanOrEqual (Utf8.byteCount actual) 256 "bounded"
                            Expect.isFalse (actual.Contains "\uFFFD") "no split character"

                            if Utf8.byteCount (String.replicate size unit) > 256 then
                                Expect.stringContains actual "bytes]" "omission is stated"
                                Expect.stringContains actual "[omitted " "omission is stated"

                    for size in [ 3; 300 ] do
                        let actual = notice (String.replicate size "a" + "\ud800")
                        Expect.isLessThanOrEqual (Utf8.byteCount actual) 256 "a lone surrogate never fails the notice") ] ]
