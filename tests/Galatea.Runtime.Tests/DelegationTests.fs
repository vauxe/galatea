module Galatea.Runtime.DelegationTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture
open Galatea.TestSupport

let private request (store: Store) session =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    sessionRequest store session []

let private ctrlAt (store: Store) session id at value =
    controlAt store session id (Instant at) value |> ignore

let private prepareAt (store: Store) root count goal selector =
    store.Configure
        { ExecutionLimits.defaults with
            maxOutputTokens = 128L }

    let reqId = if selector = "main" then "start" else selector + "-start"

    let receipt =
        admitAt store root [ "delegate"; "patch"; "check" ] selector reqId "divide work"

    goal
    |> Option.iter (fun def -> ctrlAt store receipt.session "goal" 0L (SessionControl.Goal(0L, Some def)))

    let req =
        request store receipt.session
        |> withFacts (fun f ->
            { f with
                tools = [ declaration "delegate" ] })

    let _, observation = store.BeginModelStep(req, Instant 1L) |> ok
    let items = [ for index in 1..count -> toolCallArgs (string index) "delegate" "{}" ]

    let _, calls, _ =
        store.CommitTurn(
            { limits with
                maxParts = max limits.maxParts count },
            observation.id,
            { response items with
                stopReason = StopReason.ToolUse },
            allowExec,
            Instant 2L
        )
        |> ok

    receipt.session, calls

let private prepareWithGoal store root count goal = prepareAt store root count goal "main"
let private prepare store root count = prepareWithGoal store root count None

let private start (store: Store) (call: Call) =
    let _, observation = store.StartTool(call.id, Instant 3L) |> ok

    let brief =
        { definition = exact "Produce a useful result."
          inputs = body "Selected context."
          binding = call.binding
          goal = false }

    let child = store.StartChild(limits, call.id, brief) |> ok

    store.CompleteTool(limits, observation.id, CallOutcome.Returned(Some(body "pending child")), Instant 4L)
    |> ok
    |> ignore

    child, brief

let private finishAt (store: Store) session at items =
    let _, turn = store.BeginModelStep(request store session, Instant at) |> ok

    store.CommitTurn(limits, turn.id, response items, noTools, Instant(at + 1L))
    |> ok
    |> ignore

let private finish (store: Store) session items = finishAt store session 5L items

let private observationReports (store: Store) session =
    store.PendingInputs session
    |> ok
    |> List.filter (fun input -> input.kind = InputKind.Observation)

let private cleanupFixture (store: Store) root =
    let parent, calls = prepare store root 1
    let child, _ = start store calls.Head
    finish store child []
    ctrlAt store parent "hold-parent" 7L SessionControl.Pause

    let settings =
        { execSettings [] (modelTurn (fun _ _ _ -> failtest "paused fixture cannot request a model")) with
            clock = fun () -> Instant 10L
            operationTimeout = TimeSpan.FromSeconds 3. }

    parent, child, settings

let private stepUntil (execution: Execution) parent predicate =
    task {
        let timer = Diagnostics.Stopwatch.StartNew()

        while not (predicate ()) do
            Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 3.) "child cleanup fixture progressed"
            let! _ = execution.Step(parent, CancellationToken.None)
            do! Task.Delay 5
    }

let tests =
    testList
        "delegation"
        [ testList
              "integration"
              [ storeCase "oversized delegation objectives are rejected and a large one is presented"
                <| fun store root ->
                    let _, calls = prepare store root 2
                    let call = calls.Head
                    store.StartTool(call.id, Instant 3L) |> ok |> ignore

                    let brief goal size : DelegationBrief =
                        { definition = exact (String.replicate size "x")
                          inputs = body "Evidence"
                          binding = call.binding
                          goal = goal }

                    Expect.isError (store.StartChild(limits, call.id, brief true 65536)) "goal brief at the limit"
                    Expect.isError (store.StartChild(limits, call.id, brief true 65500)) "goal heading is counted"
                    Expect.isError (store.StartChild(limits, call.id, brief false 65536)) "assignment at the limit"
                    let child = store.StartChild(limits, call.id, brief true 65000) |> ok
                    request store child |> ignore

                storeCase "child working directories preserve the user-selected root directory"
                <| fun store root ->
                    let parent, calls = prepare store root 1
                    let call = calls.Head
                    store.StartTool(call.id, Instant 3L) |> ok |> ignore
                    let outside = Path.Combine(Path.GetDirectoryName root |> nonNull, "outside")

                    let brief =
                        { definition = exact "Inspect the environment."
                          inputs = body "Context."
                          binding =
                            { call.binding with
                                workingDirectory = outside
                                tools = Set.empty }
                          goal = false }

                    let childId = store.StartChild(limits, call.id, brief) |> ok
                    let child = store.Session childId |> ok |> Option.get
                    Expect.equal child.binding.workingDirectory outside "directory choice is not a filesystem grant"
                    Expect.equal (store.RootWorkingDirectory child.id |> ok) root "child resolves the trusted root"
                    Expect.equal (store.RootWorkingDirectory parent |> ok) root "root resolves its own directory"

                testCaseTask "child closure waits for cleanup and rechecks new guidance"
                <| fun () ->
                    task {
                        for guidance in [ false; true ] do
                            do!
                                withStore (fun store root ->
                                    task {
                                        let parent, child, settings = cleanupFixture store root

                                        let entered =
                                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                        let release =
                                            TaskCompletionSource<Result<unit, string>>(
                                                TaskCreationOptions.RunContinuationsAsynchronously
                                            )

                                        let mutable current: Execution option = None
                                        let mutable busyAtCommit = None
                                        let mutable reportedAtNotification = None

                                        use _changes =
                                            store.Changed.Subscribe(fun () ->
                                                if store.PendingChildren parent |> ok |> List.isEmpty then
                                                    busyAtCommit <- current |> Option.map _.IsBusy)

                                        let settings =
                                            { settings with
                                                notify =
                                                    function
                                                    | RuntimeEvent.SessionChanged selected when selected = child ->
                                                        reportedAtNotification <-
                                                            Some(store.PendingChildren parent |> ok |> List.isEmpty)
                                                    | _ -> () }

                                        let execution =
                                            Execution(
                                                store,
                                                settings,
                                                closeChild =
                                                    fun selected _ ->
                                                        Expect.equal selected child "cleanup receives the ending child"
                                                        entered.TrySetResult() |> ignore
                                                        release.Task
                                            )

                                        current <- Some execution

                                        Expect.isTrue
                                            execution.IsBusy
                                            "ready child closure keeps EOF waiting before cleanup starts"

                                        return!
                                            withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            stepUntil execution parent (fun () ->
                                                                entered.Task.IsCompleted)

                                                        Expect.isFalse
                                                            (store.Controls child |> ok |> ControlState.ended)
                                                            "no success before cleanup"

                                                        Expect.isTrue
                                                            execution.IsBusy
                                                            "pending cleanup belongs to execution"

                                                        if guidance then
                                                            let selected = store.Session child |> ok |> Option.get

                                                            store.AdmitMessage(
                                                                limits,
                                                                { requestId = "new-guidance"
                                                                  selector = selected.selector
                                                                  requestedWorkdir = None
                                                                  binding = selected.binding
                                                                  content = body "Inspect another case" },
                                                                target = child
                                                            )
                                                            |> ok
                                                            |> ignore

                                                        release.SetResult(Ok())

                                                        do!
                                                            stepUntil execution parent (fun () ->
                                                                not execution.IsBusy)

                                                        if not guidance then
                                                            Expect.equal
                                                                busyAtCommit
                                                                (Some true)
                                                                "script drain stays busy through the report commit"

                                                        Expect.equal
                                                            reportedAtNotification
                                                            (Some(not guidance))
                                                            "the Session notification observes the completed report scan"

                                                        Expect.equal
                                                            (store.PendingChildren parent |> ok |> List.isEmpty)
                                                            (not guidance)
                                                            "finalization checks current guidance after cleanup"

                                                        if guidance then
                                                            Expect.equal
                                                                (store.PendingInputs child |> ok |> List.length)
                                                                1
                                                                "guidance remains available"
                                                    })
                                                (fun () ->
                                                    task {
                                                        release.TrySetResult(Ok()) |> ignore
                                                        return! execution.Drain()
                                                    })
                                    })
                    }

                storeCase "completed children accept explicit followups and idle sends do not start work"
                <| fun store root ->
                    let parent, calls = prepare store root 4
                    let child, _ = start store calls[0]

                    let finishWith text =
                        finish store child [ ModelItem.Text(body text) ]
                        Expect.equal (store.AdvanceChildren(limits, Instant 7L) |> ok) 1 "one final notification"

                    finishWith "first result"
                    Expect.isFalse (store.Controls child |> ok |> ControlState.ended) "Session remains open"
                    store.StartTool(calls[1].id, Instant 8L) |> ok |> ignore

                    let sent =
                        store.SendDelegateMessage(
                            limits,
                            calls[1].id,
                            child,
                            body "context only until next task",
                            false,
                            None
                        )
                        |> ok

                    Expect.equal (store.SessionState child |> ok) SessionState.Idle "send does not start the model"

                    Expect.isError
                        (store.BeginModelStep(request store child, Instant 9L))
                        "idle messages do not authorize work"

                    store.StartTool(calls[2].id, Instant 10L) |> ok |> ignore

                    store.SendDelegateMessage(limits, calls[2].id, child, body "next task", true, None)
                    |> ok
                    |> ignore

                    Expect.isTrue
                        (store.PendingInputs child
                         |> ok
                         |> List.exists (fun item -> item.id = sent.entry))
                        "queued context survives"

                    store.CompleteTool(limits, calls[2].id, CallOutcome.Returned None, Instant 11L)
                    |> ok
                    |> ignore

                    finishWith "second result"
                    let reports = observationReports store parent
                    Expect.equal reports.Length 2 "each execution has a final report"
                    Expect.notEqual reports[0].id reports[1].id "reports have separate identities"
                    Expect.equal (store.AdvanceChildren(limits, Instant 11L) |> ok) 0 "no duplicate report"
                    ctrlAt store child "close" 12L SessionControl.Close
                    store.StartTool(calls[3].id, Instant 13L) |> ok |> ignore

                    Expect.isError
                        (store.SendDelegateMessage(limits, calls[3].id, child, body "too late", true, None))
                        "closed children reject new tasks"

                storeCase "followup Goal changes are atomic revision checked and preserve independent pause"
                <| fun store root ->
                    let _, calls = prepare store root 7
                    let child, _ = start store calls[0]
                    ctrlAt store child "pause" 5L SessionControl.Pause

                    let change index expected action text =
                        store.StartTool(calls[index].id, Instant 6L) |> ok |> ignore

                        store.SendDelegateMessage(
                            limits,
                            calls[index].id,
                            child,
                            body text,
                            true,
                            Some
                                { expectedRevision = expected
                                  action = action }
                        )

                    let set text = ChildGoalAction.Set(exact text)
                    let first = change 1 0L (set "first objective") "first task" |> ok
                    Expect.isTrue (store.Controls child |> ok).paused "followup cannot clear pause"
                    Expect.isError (change 2 0L (set "stale") "stale input") "stale change rejects"

                    Expect.isFalse
                        (store.PendingInputs child
                         |> ok
                         |> List.exists (fun item -> Content.preview item.content = "stale input"))
                        "message rolls back with objective"

                    change 3 1L ChildGoalAction.Clear "ordinary task" |> ok |> ignore
                    Expect.isNone (store.Goal child |> ok) "clear removes continuation policy"
                    Expect.isError (change 4 1L (set "obsolete") "obsolete input") "clear keeps revision tombstone"

                    Expect.isError
                        (change 5 2L ChildGoalAction.Reactivate "no objective")
                        "reactivation requires a retained objective"

                    change 6 2L (set "fresh objective") "fresh task" |> ok |> ignore
                    Expect.equal (store.Goal child |> ok |> Option.get).revision 3L "revision increases across clear"

                    let repeated =
                        store.SendDelegateMessage(
                            limits,
                            calls[1].id,
                            child,
                            body "first task",
                            true,
                            Some
                                { expectedRevision = 0L
                                  action = set "first objective" }
                        )
                        |> ok

                    Expect.equal repeated.entry first.entry "accepted message deduplicates after later changes"

                    Expect.equal
                        (store.Goal child |> ok |> Option.get).revision
                        3L
                        "deduplication cannot roll back Goal"

                storeCase "final notifications use reserved capacity and preserve exact output access"
                <| fun store root ->
                    let parent, calls = prepare store root 2

                    store.Configure
                        { ExecutionLimits.defaults with
                            maxPendingInputs = 2 }

                    let child, _ = start store calls[0]

                    let admitMsg id =
                        store.AdmitMessage(
                            limits,
                            { requestId = id
                              selector = "main"
                              requestedWorkdir = None
                              binding = calls[0].binding
                              content = body id }
                        )

                    admitMsg "fills ordinary capacity" |> ok |> ignore
                    Expect.isError (admitMsg "cannot use reservation") "user input cannot consume reserved notification"
                    store.StartTool(calls[1].id, Instant 5L) |> ok |> ignore

                    Expect.isError
                        (store.StartChild(
                            limits,
                            calls[1].id,
                            { definition = exact "new child"
                              inputs = body ""
                              binding = calls[1].binding
                              goal = false }
                        ))
                        "child creation reserves before execution"

                    finishAt store child 6L [ ModelItem.Text(body "exact final answer") ]

                    Expect.isFalse
                        (store.PendingInputs parent
                         |> ok
                         |> List.exists (fun input -> input.source = InputSource.Session child))
                        "ordinary commentary stays local"

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 8L) |> ok)
                        1
                        "full ordinary inbox cannot block final notification"

                    let report = observationReports store parent |> List.head
                    use json = JsonDocument.Parse(Content.preview report.content)

                    let digest =
                        (json.RootElement.GetProperty "output").[0].GetString()
                        |> ContentDigest.tryParse
                        |> ok

                    let reference = store.ContentReference digest |> ok |> Option.get
                    let bytes = store.ReadContent(reference, 0L, 4096, 4096) |> ok

                    Expect.stringContains
                        (Utf8.decode bytes)
                        "exact final answer"
                        "reference retains original final text"

                storeTest "delegate wait is cancellable observes messages and excludes unrelated targets"
                <| fun store root ->
                    task {
                        let parent, calls = prepare store root 2
                        let child, _ = start store calls[0]
                        store.StartTool(calls[1].id, Instant 5L) |> ok |> ignore
                        let wait = store.WaitDelegate(calls[1].id, Some child, 1000, CancellationToken.None)
                        Expect.isFalse wait.IsCompleted "subscription waits without polling"

                        admitContent store calls[0].binding "main" "while waiting" (body "new guidance")
                        |> ignore

                        let! awaited = wait
                        Expect.equal (awaited |> ok) "messages" "user input wakes waiting tool"
                        let unknown = SessionId.derive [ "unrelated" ] |> ok
                        let! rejected = store.WaitDelegate(calls[1].id, Some unknown, 100, CancellationToken.None)
                        Expect.isError rejected "unknown target rejects"

                        Expect.isTrue
                            (store.PendingInputs parent
                             |> ok
                             |> List.exists (fun input -> input.source = owner))
                            "wait does not consume messages"
                    }

                storeTest "local wait leaves a single execution slot available for child progress"
                <| fun store root ->
                    task {
                        let parent, calls = prepare store root 1
                        let child, _ = start store calls[0]

                        store.Configure
                            { ExecutionLimits.defaults with
                                maxRunningCalls = 1 }

                        let req =
                            request store parent
                            |> withFacts (fun f ->
                                { f with
                                    tools = [ declaration "delegate" ] })

                        let _, model = store.BeginModelStep(req, Instant 5L) |> ok

                        let _, waiting, _ =
                            store.CommitTurn(
                                limits,
                                model.id,
                                response [ toolCallArgs "wait" "delegate" """{"operation":"wait","timeout_ms":1000}""" ],
                                (fun _ _ -> Ok CallResources.subscription),
                                Instant 6L
                            )
                            |> ok

                        let waiting = List.exactlyOne waiting
                        store.StartTool(waiting.id, Instant 7L) |> ok |> ignore

                        let changed =
                            store.WaitDelegate(waiting.id, Some child, 1000, CancellationToken.None)

                        Expect.isOk
                            (store.BeginModelStep(request store child, Instant 8L))
                            "local waiting owns no execution slot"

                        let! result = changed
                        Expect.equal (result |> ok) "changed" "child progress wakes the subscription"
                    }

                testCase "host suspension preserves child Goals and interrupted results through restart"
                <| fun () ->
                    for sourceReturned in [ true; false ] do
                        temporarySync (fun root ->
                            let parent, child =
                                use store = Store.openDirectory root |> ok
                                let parent, calls = prepare store root 1
                                store.StartTool(calls[0].id, Instant 3L) |> ok |> ignore

                                let child =
                                    store.StartChild(
                                        limits,
                                        calls[0].id,
                                        { definition = exact "Continue after restart"
                                          inputs = body "context"
                                          binding = calls[0].binding
                                          goal = true }
                                    )
                                    |> ok

                                if sourceReturned then
                                    store.CompleteTool(limits, calls[0].id, CallOutcome.Returned None, Instant 4L)
                                    |> ok
                                    |> ignore

                                store.StopAdmission()
                                store.SuspendExecution(limits, Instant 5L) |> ok |> ignore

                                if not sourceReturned then
                                    store.CompleteTool(
                                        limits,
                                        calls[0].id,
                                        CallOutcome.Indeterminate(Problem.create (body "host stopped")),
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                store.AdvanceChildren(limits, Instant 7L) |> ok |> ignore

                                Expect.equal
                                    (store.Goal child |> ok |> Option.get).state
                                    GoalState.Active
                                    "shutdown is not a Goal cancellation"

                                parent, child

                            use reopened = Store.openDirectory root |> ok
                            reopened.AbandonRunning(limits, Instant 8L) |> ok
                            ctrlAt reopened parent "resume" 9L SessionControl.Resume

                            Expect.isFalse
                                (reopened.Controls child |> ok |> ControlState.stopped)
                                "interrupted source does not revoke child authority"

                            Expect.isOk
                                (reopened.BeginModelStep(request reopened child, Instant 10L))
                                "saved child work resumes"

                            let parentRequest = request reopened parent

                            Expect.isTrue
                                (reopened.PendingInputs parent
                                 |> ok
                                 |> List.exists (fun input ->
                                     (Content.preview input.content)
                                         .Contains(SessionId.toText child, StringComparison.Ordinal)))
                                "parent presentation retains its interrupted-source child"

                            if not sourceReturned then
                                Expect.isOk
                                    (reopened.BeginModelStep(parentRequest, Instant 11L))
                                    "interrupted tool result wakes the parent after resume")

                storeCase "unknown delegation source does not prevent a confirmed child final report"
                <| fun store root ->
                    let parent, calls = prepare store root 1
                    store.StartTool(calls[0].id, Instant 3L) |> ok |> ignore

                    let child =
                        store.StartChild(
                            limits,
                            calls[0].id,
                            { definition = exact "Finish"
                              inputs = body "context"
                              binding = calls[0].binding
                              goal = false }
                        )
                        |> ok

                    store.CompleteTool(
                        limits,
                        calls[0].id,
                        CallOutcome.Indeterminate(Problem.create (body "deadline")),
                        Instant 4L
                    )
                    |> ok
                    |> ignore

                    finish store child [ ModelItem.Text(body "done") ]

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 7L) |> ok)
                        1
                        "confirmed child report survives uncertain source outcome"

                    Expect.isEmpty (store.PendingChildren parent |> ok) "reservation is released"

                storeCase "child capacity counts tasks and context-only input does not create a task"
                <| fun store root ->
                    let parent, calls = prepare store root 3

                    store.Configure
                        { ExecutionLimits.defaults with
                            maxSubagents = 1 }

                    let child, brief = start store calls[0]
                    finish store child [ ModelItem.Text(body "done") ]
                    store.AdvanceChildren(limits, Instant 7L) |> ok |> ignore

                    let admission =
                        { requestId = "context"
                          selector = "child"
                          requestedWorkdir = None
                          binding = brief.binding
                          content = body "captured output" }

                    store.AdmitMessage(limits, admission, target = child, contextOnly = "{}")
                    |> ok
                    |> ignore

                    Expect.isEmpty (store.PendingChildren parent |> ok) "context-only input owns no task reservation"
                    Expect.equal (store.AdvanceChildren(limits, Instant 8L) |> ok) 0 "no synthetic cancelled report"
                    start store calls[1] |> ignore
                    store.StartTool(calls[2].id, Instant 9L) |> ok |> ignore

                    Expect.isError
                        (store.SendDelegateMessage(limits, calls[2].id, child, body "follow up", true, None))
                        "followup respects active task capacity"

                    Expect.isError
                        (store.AdmitMessage(
                            limits,
                            { admission with
                                requestId = "new-task" },
                            target = child
                        ))
                        "direct user task respects capacity"

                storeCase "a stale delegation invocation cannot cancel newly authorized child work"
                <| fun store root ->
                    let parent, calls = prepare store root 2
                    let child, _ = start store calls[0]
                    store.StartTool(calls[1].id, Instant 5L) |> ok |> ignore

                    store.CompleteTool(
                        limits,
                        calls[1].id,
                        CallOutcome.Refused(Problem.create (body "obsolete")),
                        Instant 6L
                    )
                    |> ok
                    |> ignore

                    Expect.isError
                        (store.ApplyControl(
                            limits,
                            child,
                            "stale-cancel",
                            InputSource.Session parent,
                            SessionControl.Cancel,
                            Instant 7L,
                            sourceCall = calls[1].id
                        ))
                        "source validation shares the cancellation transaction"

                    Expect.isFalse
                        (store.Controls child |> ok |> ControlState.stopped)
                        "the newer work remains authorized"

                testCase "child messages prevent stale waiting and wake an existing waiting Goal without clearing pause"
                <| fun () ->
                    for beforeDecision in [ true; false ] do
                        withStoreSync (fun store root ->
                            let parent, calls = prepareWithGoal store root 1 (Some(exact "Coordinate children"))
                            let child, _ = start store calls[0]

                            let startNative session decl arguments =
                                let req = request store session |> withFacts (fun f -> { f with tools = [ decl ] })
                                let _, model = store.BeginModelStep(req, Instant 5L) |> ok

                                let _, startedCalls, _ =
                                    store.CommitTurn(
                                        limits,
                                        model.id,
                                        response [ toolCallArgs "operation" decl.name arguments ],
                                        allowExec,
                                        Instant 6L
                                    )
                                    |> ok

                                let call = List.exactlyOne startedCalls
                                store.StartTool(call.id, Instant 7L) |> ok |> ignore
                                call

                            let send = startNative child (declaration "delegate") "{}"

                            let waiting =
                                startNative
                                    parent
                                    GoalTool.declaration
                                    """{"action":"wait","reason":"Await child question"}"""

                            let message () =
                                store.SendDelegateMessage(
                                    limits,
                                    send.id,
                                    parent,
                                    body "Which output format?",
                                    false,
                                    None
                                )
                                |> ok
                                |> ignore

                            if beforeDecision then
                                message ()

                            let outcome, _ =
                                store.CompleteTool(limits, waiting.id, CallOutcome.Returned None, Instant 8L)
                                |> ok

                            if beforeDecision then
                                match outcome.outcome with
                                | Some(CallOutcome.Refused _) -> ()
                                | value -> failtestf "Stale waiting decision was accepted: %A" value
                            else
                                Expect.equal
                                    (store.Goal parent |> ok |> Option.get).state
                                    GoalState.Waiting
                                    "Goal waits before message"

                                ctrlAt store parent "pause" 9L SessionControl.Pause
                                message ()

                                Expect.isTrue
                                    (store.Controls parent |> ok).paused
                                    "message cannot remove explicit pause"

                            Expect.equal
                                (store.Goal parent |> ok |> Option.get).state
                                GoalState.Active
                                "question remains actionable")

                storeCase "direct user tasks in reused children reserve a fresh report and withdrawal releases it"
                <| fun store root ->
                    let parent, calls = prepare store root 1
                    let child, _ = start store calls[0]
                    finish store child []
                    Expect.equal (store.AdvanceChildren(limits, Instant 7L) |> ok) 1 "original execution ends"
                    let selected = store.Session child |> ok |> Option.get

                    let taskMsg =
                        store.AdmitMessage(
                            limits,
                            { requestId = "new child task"
                              selector = selected.selector
                              requestedWorkdir = None
                              binding = selected.binding
                              content = body "inspect another file" },
                            target = child
                        )
                        |> ok

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 8L) |> ok)
                        0
                        "old output cannot finish the new task"

                    ctrlAt store child "withdraw" 9L (SessionControl.WithdrawInput taskMsg.entry)

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 10L) |> ok)
                        1
                        "withdrawal settles the unused notification reservation"

                    Expect.equal (observationReports store parent).Length 2 "new task has a separate final notification"
                    Expect.equal (store.SessionState child |> ok) SessionState.Idle "no task runs after withdrawal"

                storeTest "unknown child cleanup pauses without a success report and Resume rechecks resources"
                <| fun store root ->
                    task {
                        let parent, child, settings = cleanupFixture store root
                        let mutable observations = 0
                        let mutable resolved = false

                        let execution =
                            Execution(
                                store,
                                settings,
                                closeChild =
                                    fun _ _ ->
                                        Interlocked.Increment(&observations) |> ignore

                                        Task.FromResult(
                                            if resolved then
                                                Ok()
                                            else
                                                Error "session_owned: external termination is unknown"
                                        )
                            )

                        return!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do!
                                            stepUntil execution parent (fun () ->
                                                (store.Transact(fun tx -> StoreRecords.controlsIn tx child) |> ok)
                                                    .paused)

                                        Expect.isFalse
                                            (store.Controls child |> ok |> ControlState.ended)
                                            "unknown cleanup does not close the assignment"

                                        Expect.isFalse
                                            execution.HasPendingWork
                                            "suspension does not keep script drain active"

                                        Expect.equal
                                            observations
                                            1
                                            "a suspended child does not automatically retry cleanup"

                                        Expect.isTrue
                                            (store.PendingInputs child
                                             |> ok
                                             |> List.exists (fun input ->
                                                 input.source = InputSource.Runtime "child-cleanup"))
                                            "cleanup reason is retained"

                                        resolved <- true
                                        ctrlAt store child "resume-cleanup" 11L SessionControl.Resume

                                        Expect.isTrue
                                            execution.IsBusy
                                            "Resume keeps EOF waiting before the next cleanup starts"

                                        do!
                                            stepUntil execution parent (fun () ->
                                                store.PendingChildren parent |> ok |> List.isEmpty)

                                        Expect.equal
                                            observations
                                            2
                                            "explicit Resume rechecks the actual resource state"
                                    })
                                (fun () -> execution.Drain())
                    }

                storeTest "shutdown cannot bypass unfinished child cleanup"
                <| fun store root ->
                    task {
                        let _, child, settings = cleanupFixture store root

                        let entered =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let release =
                            TaskCompletionSource<Result<unit, string>>(
                                TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let returned =
                            TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                        let execution =
                            Execution(
                                store,
                                settings,
                                shutdownTimeout = TimeSpan.FromMilliseconds 100.,
                                closeChild =
                                    fun _ _ ->
                                        task {
                                            entered.TrySetResult() |> ignore
                                            let! result = release.Task
                                            returned.TrySetResult() |> ignore
                                            return result
                                        }
                            )

                        use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let running = execution.Run stop.Token

                        return!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                        stop.Cancel()

                                        do!
                                            throwsTask<AggregateException>
                                                (fun () -> running.WaitAsync(TimeSpan.FromSeconds 3.))
                                                "bounded shutdown reports unfinished cleanup"

                                        Expect.isFalse
                                            (store.Controls child |> ok |> ControlState.ended)
                                            "shutdown cannot manufacture successful closure"

                                        Expect.isTrue
                                            (store.Transact(fun tx -> StoreRecords.controlsIn tx child) |> ok).paused
                                            "unfinished cleanup is suspended"

                                        (store :> IDisposable).Dispose()
                                        release.SetResult(Ok())
                                        return! returned.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                    })
                                (fun () ->
                                    task {
                                        stop.Cancel()
                                        release.TrySetResult(Ok()) |> ignore

                                        try
                                            return! running
                                        with :? AggregateException ->
                                            return ()
                                    })
                    }

                storeCase "parent stop closes child admission before report cleanup"
                <| fun store root ->
                    let parent, calls = prepare store root 1
                    let child, _ = start store calls.Head
                    ctrlAt store parent "stop" 5L SessionControl.Cancel
                    let selected = store.Session child |> ok |> Option.get

                    Expect.isError
                        (store.AdmitMessage(
                            limits,
                            { requestId = "late-child-guidance"
                              selector = selected.selector
                              requestedWorkdir = None
                              binding = selected.binding
                              content = body "Continue" },
                            target = child
                        ))
                        "inherited cancellation prevents new child work before its report is delivered"

                    ctrlAt store parent "resume" 6L SessionControl.Resume

                    Expect.isTrue
                        (store.Controls child |> ok |> ControlState.stopped)
                        "parent resume cannot revive the cancelled assignment"

                testCase "pending final or cancellation reports suspend their parent on restart"
                <| fun () ->
                    for cancelChild in [ false; true ] do
                        temporarySync (fun root ->
                            let parent, child =
                                use store = Store.openDirectory root |> ok
                                let parent, calls = prepare store root 1
                                let child, _ = start store calls.Head
                                finishAt store parent 5L []
                                finishAt store child 7L []

                                if cancelChild then
                                    ctrlAt store child "cancel-child" 9L SessionControl.Cancel

                                Expect.isEmpty (store.ActiveCalls() |> ok) "no external operation remains"

                                Expect.isEmpty
                                    (store.PendingInputs parent |> ok)
                                    "parent already consumed the initial tool result"

                                Expect.isTrue
                                    (store.HasPendingChildReport() |> ok)
                                    "only local final insertion remains"

                                parent, child

                            use store = Store.openDirectory root |> ok
                            store.AbandonRunning(limits, Instant 10L) |> ok

                            Expect.isTrue
                                (store.Controls parent |> ok).paused
                                "unfinished local report belongs to the suspended root"

                            Expect.equal
                                (store.AdvanceChildren(limits, Instant 11L) |> ok)
                                1
                                "local report insertion can finish"

                            Expect.isFalse
                                (store.Controls child |> ok |> ControlState.ended)
                                "final reporting keeps the child open"

                            Expect.isTrue
                                (store.Controls parent |> ok).paused
                                "local delivery does not resume model execution"

                            Expect.isError
                                (store.BeginModelStep(request store parent, Instant 12L))
                                "no automatic model request"

                            ctrlAt store parent "resume" 13L SessionControl.Resume

                            Expect.isOk
                                (store.BeginModelStep(request store parent, Instant 14L))
                                "explicit resume permits observation of the report")

                storeCase "clearing an absent goal preserves ordinary assigned work"
                <| fun store root ->
                    let _, calls = prepare store root 1
                    let child, _ = start store calls.Head
                    let before = store.Goal child |> ok
                    Expect.isNone before "ordinary children have no Goal"
                    Expect.isNone (store.Goal child |> ok) "ordinary work has no continued goal"

                    let clear () =
                        controlAt store child "clear-absent-goal" (Instant 5L) (SessionControl.Goal(0L, None))

                    let accepted = clear ()
                    Expect.isFalse accepted.duplicate "first control is admitted"
                    Expect.isTrue (clear ()).duplicate "retry returns the same receipt"

                    Expect.equal
                        (store.Goal child |> ok)
                        before
                        "clearing no goal cannot cancel or revise its assignment"

                    Expect.isFalse (store.Controls child |> ok |> ControlState.ended) "the child remains available"

                storeCase "child cancellation reports bound unresolved handles without hiding additional work"
                <| fun store root ->
                    let parent, delegates = prepare store root 1
                    let child, _ = start store delegates.Head

                    let req =
                        request store child
                        |> withFacts (fun f ->
                            { f with
                                tools = [ declaration "patch" ] })

                    let _, model = store.BeginModelStep(req, Instant 5L) |> ok
                    let items = [ for index in 1..40 -> toolCallArgs (string index) "patch" "{}" ]

                    let _, calls, _ =
                        store.CommitTurn({ limits with maxParts = 64 }, model.id, response items, allowExec, Instant 6L)
                        |> ok

                    for call in calls do
                        let _, observation = store.StartTool(call.id, Instant 7L) |> ok

                        store.CompleteTool(
                            limits,
                            observation.id,
                            CallOutcome.Indeterminate(Problem.create (body "Unknown external effect.")),
                            Instant 8L
                        )
                        |> ok
                        |> ignore

                    ctrlAt store child "cancel" 9L SessionControl.Cancel
                    Expect.equal (store.AdvanceChildren(limits, Instant 10L) |> ok) 1 "cancellation report is delivered"
                    let report = observationReports store parent |> List.head
                    use json = JsonDocument.Parse(Content.preview report.content)

                    Expect.equal
                        (json.RootElement.GetProperty("unresolved").GetArrayLength())
                        32
                        "bounded handle sample"

                    Expect.isTrue
                        (json.RootElement.GetProperty("unresolved_more").GetBoolean())
                        "additional handles remain explicit"

                    Expect.equal
                        (store.Calls()
                         |> ok
                         |> List.filter (fun (call, _) -> call.session = child)
                         |> List.length)
                        41
                        "sampling does not discard tool history"

                storeCase "child preview falls back to its saved brief objective"
                <| fun store root ->
                    let parent, calls = prepare store root 1
                    let child, brief = start store calls.Head
                    Expect.equal (store.BudgetOwner child |> ok) parent "child budget belongs to root"
                    Expect.equal (store.BudgetOwner parent |> ok) parent "root owns its budget"

                    Expect.equal
                        (store.SessionPreview child |> ok)
                        (ExactText.value brief.definition)
                        "brief objective provides a readable child preview"

                    let matching =
                        store.ListSessions(true, Some "useful result", None, None, None, 10) |> ok

                    Expect.equal matching.sessions.Head.session.id child "brief objective is searchable"

                testCase "large child reports become exact references and survive restart without redelivery"
                <| fun () ->
                    temporarySync (fun root ->
                        let parent, child, reportId, reference =
                            use store = Store.openDirectory root |> ok
                            let parent, calls = prepare store root 1
                            let child, _ = start store calls.Head
                            finish store child []

                            let bounded =
                                { limits with
                                    maxInlineUtf8Bytes = 128L }

                            Expect.equal (store.AdvanceChildren(bounded, Instant 7L) |> ok) 1 "large report delivered"
                            let report = observationReports store parent |> List.head
                            let reference = AgentContent.references report.content |> List.exactlyOne

                            Expect.isGreaterThan
                                (ExactContentRef.byteLength reference)
                                bounded.maxInlineUtf8Bytes
                                "full report exceeds inline limit"

                            use document =
                                JsonDocument.Parse(store.ReadContent(reference, 0L, 4096, 4096) |> ok)

                            Expect.equal
                                (document.RootElement.GetProperty("status").GetString())
                                "returned"
                                "structured report is complete"

                            Expect.equal
                                (document.RootElement.GetProperty("child").GetString())
                                (SessionId.toText child)
                                "original child identity retained"

                            parent, child, report.id, reference

                        use reopened = Store.openDirectory root |> ok

                        Expect.equal
                            (reopened.AdvanceChildren(limits, Instant 8L) |> ok)
                            0
                            "restart does not deliver twice"

                        Expect.equal
                            (reopened.SessionState child |> ok)
                            SessionState.Idle
                            "child completion committed with report"

                        Expect.equal
                            (observationReports reopened parent |> List.map _.id)
                            [ reportId ]
                            "one durable report"

                        Expect.isGreaterThan
                            (reopened.ReadContent(reference, 0L, 4096, 4096) |> ok).Length
                            128
                            "exact bytes survive restart")

                storeCase "a delegated goal continues past a natural stop and reports its terminal outcome"
                <| fun store root ->
                    let parent, calls = prepare store root 2
                    let call = calls.Head
                    let _, started = store.StartTool(call.id, Instant 3L) |> ok

                    let child =
                        store.StartChild(
                            limits,
                            call.id,
                            { definition = exact "Finish the artifact"
                              inputs = body "Evidence"
                              binding = call.binding
                              goal = true }
                        )
                        |> ok

                    store.CompleteTool(limits, started.id, CallOutcome.Returned None, Instant 4L)
                    |> ok
                    |> ignore

                    let turn () = finish store child []

                    let nativeDecision decision =
                        store.PrepareContinuation(child, limits) |> ok |> ignore

                        let req =
                            request store child
                            |> withFacts (fun f ->
                                { f with
                                    tools = [ GoalTool.declaration ] })

                        let _, model = store.BeginModelStep(req, Instant 7L) |> ok

                        let _, decisionCalls, _ =
                            store.CommitTurn(
                                limits,
                                model.id,
                                { response [ toolCallArgs "decision" "goal_decide" decision ] with
                                    stopReason = StopReason.ToolUse },
                                allowExec,
                                Instant 8L
                            )
                            |> ok

                        let _, observation =
                            store.StartTool((List.exactlyOne decisionCalls).id, Instant 8L) |> ok

                        store.CompleteTool(limits, observation.id, CallOutcome.Returned None, Instant 8L)
                        |> ok
                        |> ignore

                    turn ()

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 6L) |> ok)
                        0
                        "natural stop cannot end a goal child"

                    nativeDecision """{"action":"wait","reason":"Select an output format.","observations":[]}"""
                    Expect.equal (store.AdvanceChildren(limits, Instant 8L) |> ok) 0 "waiting does not end assignment"

                    Expect.isTrue
                        (store.PendingInputs parent
                         |> ok
                         |> List.exists (fun input ->
                             input.source = InputSource.Session child
                             && Content.preview input.content = "Select an output format."))
                        "waiting need reaches parent"

                    store.StartTool(calls[1].id, Instant 8L) |> ok |> ignore

                    store.SendDelegateMessage(limits, calls[1].id, child, body "Use JSON.", true, None)
                    |> ok
                    |> ignore

                    turn ()
                    nativeDecision """{"action":"complete","reason":"Finished, without configured verification."}"""
                    Expect.equal (store.AdvanceChildren(limits, Instant 9L) |> ok) 1 "goal outcome ends assignment"
                    Expect.equal (store.AdvanceChildren(limits, Instant 10L) |> ok) 0 "one terminal report"
                    let report = observationReports store parent |> List.head
                    use json = JsonDocument.Parse(Content.preview report.content)

                    Expect.equal
                        (json.RootElement.GetProperty("goal").GetProperty("state").GetString())
                        "completed"
                        "report carries structured outcome"

                    Expect.equal
                        (store.SessionState child |> ok)
                        SessionState.Idle
                        "child awaits an authorized follow-up"

                testCase "child model failures retain the assignment and require explicit resume"
                <| fun () ->
                    for failure in [ CallOutcome.Failed; CallOutcome.Refused ] do
                        temporarySync (fun root ->
                            let parent, child =
                                use store = Store.openDirectory root |> ok
                                let parent, calls = prepare store root 1
                                let child, _ = start store calls.Head
                                let model, observation = store.BeginModelStep(request store child, Instant 5L) |> ok

                                store.FailTurn(
                                    observation.id,
                                    failure (Problem.create (body "Provider unavailable.")),
                                    Instant 6L
                                )
                                |> ok
                                |> ignore

                                Expect.equal
                                    (store.CallState model.id |> ok)
                                    CallState.Settled
                                    "failed request is retained without replay"

                                Expect.isTrue (store.Controls child |> ok).paused "child is suspended"
                                parent, child

                            use reopened = Store.openDirectory root |> ok
                            reopened.AbandonRunning(limits, Instant 7L) |> ok

                            Expect.isFalse
                                (reopened.HasPendingChildReport() |> ok)
                                "provider failure does not invent task failure"

                            Expect.isFalse
                                (reopened.Controls child |> ok |> ControlState.ended)
                                "assignment is still available"

                            Expect.isTrue (reopened.Controls parent |> ok).paused "restart suspends the root"
                            Expect.isNonEmpty (reopened.PendingInputs child |> ok) "child guidance remains available")

                testCase "ordinary children preserve rejected and unknown model outcomes"
                <| fun () ->
                    for outcome in
                        [ CallOutcome.Refused(Problem.create (body "Retry later."))
                          CallOutcome.Indeterminate(Problem.interrupted (body "The response is unknown."))
                          CallOutcome.Refused(
                              Problem.provider
                                  (ProviderError.create ProviderErrorKind.ContextLimit)
                                  ExecutionEvidence.NotStarted
                                  (body "Context repair is needed.")
                          ) ] do
                        withStoreSync (fun store root ->
                            let parent, calls = prepare store root 1
                            let child, _ = start store calls.Head

                            store.Configure
                                { ExecutionLimits.defaults with
                                    maxOutputTokens = 128L }

                            let model, observation = store.BeginModelStep(request store child, Instant 5L) |> ok
                            store.FailTurn(observation.id, outcome, Instant 6L) |> ok |> ignore

                            Expect.equal
                                (store.CallState model.id |> ok)
                                CallState.Settled
                                "failed requests are saved without replay"

                            Expect.isFalse
                                (store.HasPendingChildReport() |> ok)
                                "an exhausted retry or unknown outcome is not a definitive failure"

                            Expect.equal
                                (store.AdvanceChildren(limits, Instant 7L) |> ok)
                                0
                                "the assignment remains available for recovery"

                            Expect.isFalse
                                (store.Controls child |> ok |> ControlState.ended)
                                "recovery can still resume the child"

                            Expect.isEmpty (observationReports store parent) "no false failure reaches the parent")

                storeCase "bounded child scans reach later reports and revisit earlier work"
                <| fun store root ->
                    let parent, calls = prepare store root 130

                    store.Configure
                        { ExecutionLimits.defaults with
                            maxSubagents = 130
                            maxPendingInputs = 256
                            maxOutputTokens = 128L }

                    let children = calls |> List.take 129 |> List.map (start store >> fst)

                    let advance () =
                        store.AdvanceChildren(limits, Instant 10L) |> ok

                    finish store (List.last children) []
                    Expect.isTrue (store.HasPendingChildReport() |> ok) "later report is ready"
                    Expect.equal (advance ()) 0 "the first batch inspects only the first 128 waiting children"
                    Expect.equal (advance ()) 1 "the next batch reaches the ready child beyond the limit"
                    let later, _ = start store (List.last calls)
                    finish store children.Head []
                    Expect.equal (advance ()) 1 "new children cannot postpone revisiting earlier work"
                    Expect.equal (advance ()) 0 "completed reports are not delivered again"
                    Expect.equal (store.SessionState later |> ok) SessionState.Runnable "newer work remains available"
                    Expect.equal (observationReports store parent).Length 2 "each ready child reports once"
                    Expect.isFalse (store.HasPendingChildReport() |> ok) "waiting children owe no ready report"

                testCase "child identity report and exact brief survive restart without finish"
                <| fun () ->
                    temporarySync (fun root ->
                        let parent, child, handle =
                            use store = Store.openDirectory root |> ok
                            let parent, calls = prepare store root 1
                            let _, observation = store.StartTool(calls.Head.id, Instant 3L) |> ok

                            let brief =
                                { definition = exact "Analyze the evidence."
                                  inputs = body "Evidence A."
                                  binding = calls.Head.binding
                                  goal = false }

                            let child = store.StartChild(limits, calls.Head.id, brief) |> ok

                            Expect.equal
                                (store.StartChild(limits, calls.Head.id, brief) |> ok)
                                child
                                "retry finds the same child"

                            Expect.isError
                                (store.StartChild(
                                    limits,
                                    calls.Head.id,
                                    { brief with
                                        definition = exact "changed" }
                                ))
                                "same Call cannot change its brief"

                            store.CompleteTool(
                                limits,
                                observation.id,
                                CallOutcome.Returned(Some(body "pending child")),
                                Instant 4L
                            )
                            |> ok
                            |> ignore

                            let req = request store child

                            Expect.isTrue
                                (req.conversation
                                 |> List.exists (function
                                     | TranscriptItem.Input(_, content) ->
                                         (Content.preview content).Contains "Analyze the evidence."
                                     | _ -> false))
                                "authorized brief reaches the request"

                            let _, turn = store.BeginModelStep(req, Instant 5L) |> ok

                            store.CommitTurn(limits, turn.id, response [], noTools, Instant 6L)
                            |> ok
                            |> ignore

                            parent, child, calls.Head.id

                        use reopened = Store.openDirectory root |> ok

                        Expect.isTrue
                            (reopened.HasPendingChildReport() |> ok)
                            "a terminal child report is visible before the first scheduler scan"

                        Expect.equal
                            (reopened.AdvanceChildren(limits, Instant 10L) |> ok)
                            1
                            "recovery recognizes the natural final turn"

                        Expect.equal (reopened.AdvanceChildren(limits, Instant 11L) |> ok) 0 "report is deduplicated"

                        Expect.isFalse
                            (reopened.HasPendingChildReport() |> ok)
                            "delivered child report no longer keeps the host alive"

                        Expect.equal (reopened.SessionState child |> ok) SessionState.Idle "child execution finished"
                        let report = observationReports reopened parent |> List.head

                        Expect.equal
                            report.source
                            (InputSource.Session child)
                            "child report never impersonates the user"

                        Expect.stringContains
                            (Content.preview report.content)
                            (CallId.toText handle)
                            "report belongs to the start Call"

                        Expect.stringContains
                            (Content.preview report.content)
                            "returned"
                            "ordinary return does not claim verified success")

                storeCase "parent pause and tool narrowing are inherited without overwriting child controls"
                <| fun store root ->
                    let parent, calls = prepare store root 1
                    let child, _ = start store calls.Head
                    let apply id target value = ctrlAt store target id 10L value

                    apply "parent-pause" parent SessionControl.Pause
                    Expect.isTrue (store.Controls child |> ok).paused "parent pause applies immediately"
                    apply "child-pause" child SessionControl.Pause
                    apply "parent-resume" parent SessionControl.Resume
                    Expect.isTrue (store.Controls child |> ok).paused "independent child pause remains"
                    apply "child-resume" child SessionControl.Resume
                    Expect.isFalse (store.Controls child |> ok).paused "both pauses lifted"

                    apply
                        "narrow"
                        parent
                        (SessionControl.Bind
                            { BindingChange.empty with
                                tools = Some(set [ "delegate" ]) })

                    let effective = (store.Session child |> ok |> Option.get).binding

                    Expect.equal
                        effective.tools
                        (set [ "delegate" ])
                        "removed tools cannot remain granted below the parent"

                storeTest "final notifications preserve independent parent pauses"
                <| fun store root ->
                    task {
                        let parent, calls = prepare store root 1
                        let child, _ = start store calls.Head
                        let otherParent, otherCalls = prepareAt store root 1 None "other"
                        let otherChild, _ = start store otherCalls.Head

                        let output target texts =
                            let _, model = store.BeginModelStep(request store target, Instant 5L) |> ok

                            store.CommitTurn(
                                { limits with maxParts = 256 },
                                model.id,
                                response (texts |> List.map (body >> ModelItem.Text)),
                                noTools,
                                Instant 6L
                            )
                            |> ok
                            |> ignore

                        output child (List.replicate 129 "held")
                        output otherChild [ "ready" ]

                        admitContent
                            store
                            (store.Session parent |> ok |> Option.get).binding
                            "main"
                            "fill"
                            (body "guidance")
                        |> ignore

                        for session in [ parent; otherParent ] do
                            ctrlAt store session (SessionId.toText session + "-pause") 7L SessionControl.Pause

                        let delivered =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        use _changes =
                            store.Changed.Subscribe(fun () ->
                                if
                                    (store.PendingInputs otherParent |> ok)
                                    |> List.exists (fun input -> input.source = InputSource.Session otherChild)
                                then
                                    delivered.TrySetResult() |> ignore)

                        let settings =
                            { execSettings
                                  []
                                  (modelTurn (fun _ _ _ -> failtest "Paused Sessions cannot invoke a model")) with
                                clock = fun () -> Instant 10L
                                operationTimeout = TimeSpan.FromSeconds 3.
                                limits =
                                    { ExecutionLimits.defaults with
                                        maxPendingInputs = 1 } }

                        let execution = Execution(store, settings)
                        use stop = new CancellationTokenSource()
                        let running = execution.Run stop.Token

                        return!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! delivered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                                        Expect.isTrue
                                            (store.Controls otherParent |> ok).paused
                                            "local delivery preserves pause"
                                    })
                                (fun () ->
                                    task {
                                        stop.Cancel()
                                        return! running
                                    })
                    }

                storeCase "children reserve tokens atomically from the same root budget"
                <| fun store root ->
                    let parent, calls = prepare store root 2
                    let first, _ = start store calls[0]
                    let second, _ = start store calls[1]
                    let requestA = request store first
                    let requestB = request store second
                    let charged = store.BudgetUsage parent |> ok
                    let reservation = Context.estimate requestA + 128L
                    ctrlAt store parent "budget" 10L (SessionControl.Budget(charged + reservation))
                    store.BeginModelStep(requestA, Instant 11L) |> ok |> ignore

                    Expect.isError
                        (store.BeginModelStep(requestB, Instant 11L))
                        "a sibling cannot spend the same remaining tokens"

                    Expect.equal
                        (store.BudgetUsage second |> ok)
                        (charged + reservation)
                        "all descendants report root usage"

                    Expect.isError
                        (store.ApplyControl(
                            limits,
                            first,
                            "child-budget",
                            owner,
                            SessionControl.Budget Int64.MaxValue,
                            Instant 12L
                        ))
                        "child cannot create a separate budget"

                testCase "backup preserves owed child reports and inherited pause without inventing child pauses"
                <| fun () ->
                    temporarySync (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok
                        let parent, calls = prepare store root 2
                        let completed, _ = start store calls[0]
                        let pending, _ = start store calls[1]
                        finish store completed []
                        let archive = Path.Combine(root, "archive")
                        Backup.create store (Path.Combine(root, "source", "notes")) archive |> ok
                        let destination = Path.Combine(root, "restored")
                        Backup.restore limits archive destination |> ok
                        use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok
                        Expect.isTrue (restored.Controls pending |> ok).paused "children inherit restored root pause"

                        Expect.equal
                            (restored.AdvanceChildren(limits, Instant 7L) |> ok)
                            1
                            "completed report survives snapshot"

                        Expect.equal (restored.AdvanceChildren(limits, Instant 8L) |> ok) 0 "report still deduplicates"
                        ctrlAt restored parent "resume" 9L SessionControl.Resume

                        Expect.isFalse
                            (restored.Controls pending |> ok).paused
                            "root resume lifts the inherited restore pause"

                        Expect.equal
                            (restored.SessionState completed |> ok)
                            SessionState.Idle
                            "completed child stays idle")

                storeCase "a brief narrows execution authority while retained content is shared"
                <| fun store root ->
                    let _, calls = prepare store root 1
                    store.StartTool(calls.Head.id, Instant 3L) |> ok |> ignore
                    let original = calls.Head.binding

                    let brief binding =
                        { definition = exact "Inspect."
                          inputs = body "context"
                          binding = binding
                          goal = false }

                    Expect.isError
                        (store.StartChild(
                            limits,
                            calls.Head.id,
                            brief
                                { original with
                                    tools = Set.add "unknown" original.tools }
                        ))
                        "brief cannot select ungranted tools"

                    let reference =
                        store.RetainContent(1024L, "text/plain", None, Utf8.encode "shared evidence")
                        |> ok

                    let content =
                        AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                    let child =
                        store.StartChild(
                            limits,
                            calls.Head.id,
                            { brief { original with tools = Set.empty } with
                                inputs = content }
                        )
                        |> ok

                    Expect.isEmpty (store.Session child |> ok |> Option.get).binding.tools "narrowed brief is admitted"

                    let references =
                        (request store child).conversation
                        |> List.collect (function
                            | TranscriptItem.Input(_, c) -> AgentContent.references c
                            | _ -> [])

                    Expect.equal references [ reference ] "brief shares retained evidence without a grant"

                    Expect.equal
                        (store.ReadContent(reference, 0L, 1024, 1024) |> ok |> Utf8.decode)
                        "shared evidence"
                        "shared bytes remain readable"

                    ctrlAt
                        store
                        child
                        "user-selects-tools"
                        8L
                        (SessionControl.Bind
                            { BindingChange.empty with
                                tools = Some original.tools })

                    Expect.equal
                        (store.Session child |> ok |> Option.get).binding.tools
                        original.tools
                        "user can revise the child selection within the parent's tools"

                storeCase "cancelling a goal revision ends its child without cancelling the parent Session"
                <| fun store root ->
                    let parent, calls = prepareWithGoal store root 1 (Some(exact "First objective"))
                    let child, _ = start store calls.Head
                    ctrlAt store parent "new-goal" 5L (SessionControl.Goal(1L, Some(exact "New objective")))

                    store.Transact(fun tx -> StoreRecords.cancelCalls tx limits parent (Instant 6L) (Some 1L))
                    |> ok
                    |> ignore

                    Expect.isTrue
                        (store.Controls child |> ok |> ControlState.stopped)
                        "the cancelled delegation source stops child dispatch immediately"

                    Expect.equal
                        (store.Controls parent |> ok |> ControlState.boundary)
                        (CancelBoundary.Through 0L)
                        "parent conversation remains open without a global cancellation boundary"

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 7L) |> ok)
                        1
                        "child terminal report is committed"

                    Expect.equal (store.Goal parent |> ok |> Option.get).revision 2L "new objective survives"
                    Expect.isTrue (store.HasUsefulInput parent |> ok) "new objective can run"

                    Expect.isFalse
                        (store.PendingInputs parent
                         |> ok
                         |> List.exists (fun input -> input.source = InputSource.Session child))
                        "old child cannot wake the new objective"

                storeCase "parent cancellation produces durable terminal reports for all children"
                <| fun store root ->
                    let parent, calls = prepare store root 2
                    let cancelled, _ = start store calls[0]
                    let _, observation = store.StartTool(calls[1].id, Instant 3L) |> ok

                    let second =
                        store.StartChild(
                            limits,
                            calls[1].id,
                            { definition = exact "Complete the assigned task."
                              inputs = body "context"
                              binding = calls[1].binding
                              goal = false }
                        )
                        |> ok

                    store.CompleteTool(limits, observation.id, CallOutcome.Returned(Some(body "pending")), Instant 4L)
                    |> ok
                    |> ignore

                    Expect.equal
                        (store.AdvanceChildren(limits, Instant 5L) |> ok)
                        0
                        "unfinished assignments remain open"

                    Expect.isFalse (store.Controls second |> ok |> ControlState.ended) "ordinary child stays open"
                    ctrlAt store parent "cancel" 6L SessionControl.Cancel

                    Expect.isTrue
                        (store.Controls cancelled |> ok |> ControlState.stopped)
                        "cancel prevents further child dispatch immediately"

                    Expect.isTrue
                        (store.HasPendingChildReport() |> ok)
                        "cancelled child still owes a terminal report before the scan"

                    Expect.equal (store.AdvanceChildren(limits, Instant 7L) |> ok) 2 "both cancellation reports commit"
                    Expect.isEmpty (observationReports store parent) "cancelled reports cannot wake the parent" ] ]
