module Galatea.Runtime.DelegationTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%A" detail

let private limits =
    { maxParts = 32
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body value = Content.text limits value |> ok
let private exact value = ExactText.tryCreate 65536L value |> ok

let private owner = InputSource.User

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let private temporary action =
    task {
        let root =
            Path.Combine(Path.GetTempPath(), "galatea-delegation-" + Guid.NewGuid().ToString("N"))

        try
            return! action root
        finally
            if Directory.Exists root then
                Directory.Delete(root, true)
    }

let private request (store: Store) session =
    match store.PresentationEpoch session |> ok with
    | Some epoch -> store.RecordPresentation(limits, session, epoch) |> ok
    | None -> ()

    let current = store.Session session |> ok |> Option.get
    let history, envelopes = store.Conversation(session, limits) |> ok
    let inputs = store.PendingInputs session |> ok

    { facts =
        { session = session
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          binding = current.binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = []
          inputs = inputs |> List.map _.id }
      conversation = Transcript.appendInputs history inputs
      envelopes = envelopes }

let private prepareAt (store: Store) root count goal selector =
    store.Configure
        { ExecutionLimits.defaults with
            maxOutputTokens = 128L }

    let binding =
        { model = "test"
          dialect = "test"
          reasoningEffort = None
          workingDirectory = root
          tools = set [ "delegate"; "patch"; "check" ] }

    let receipt =
        store.AdmitMessage(
            limits,
            { requestId = (if selector = "main" then "start" else selector + "-start")
              selector = selector
              requestedWorkdir = None
              binding = binding
              content = body "divide work" }
        )
        |> ok

    goal
    |> Option.iter (fun definition ->
        store.ApplyControl(
            limits,
            receipt.session,
            "goal",
            owner,
            SessionControl.Goal(0L, Some definition),
            Instant 0L
        )
        |> ok
        |> ignore)

    let declaration =
        { name = "delegate"
          description = "delegate"
          inputSchema = exact "{}"
          contractKey = "delegate" }

    let _, observation =
        store.BeginModelStep(
            (let requestFactsSource = request store receipt.session

             { requestFactsSource with
                 facts =
                     { requestFactsSource.facts with
                         tools = [ declaration ] } }),
            Instant 1L
        )
        |> ok

    let items =
        [ for index in 1..count ->
              ModelItem.ToolCall
                  { name = "delegate"
                    providerCallId = string index
                    arguments = exact "{}" } ]

    let _, calls, _ =
        store.CommitTurn(
            { limits with
                maxParts = max limits.maxParts count },
            observation.id,
            { response items with
                visibleReasoning = None
                stopReason = StopReason.ToolUse },
            (fun _ _ -> Ok(CallResources.execution None)),
            Instant 2L
        )
        |> ok

    receipt.session, calls

let private prepareWithGoal store root count goal = prepareAt store root count goal "main"
let private prepare store root count = prepareWithGoal store root count None

let private start (store: Store) (call: Call) =
    let _, observation = store.StartTool(call.id, Instant 3L) |> ok

    let brief =
        { definition = (exact "Produce a useful result.")
          inputs = body "Selected context."
          binding = call.binding
          goal = false }

    let child = store.StartChild(limits, call.id, brief) |> ok

    store.CompleteTool(limits, observation.id, CallOutcome.Returned(Some(body "pending child")), Instant 4L)
    |> ok
    |> ignore

    child, brief

let private cleanupFixture (store: Store) root =
    let parent, calls = prepare store root 1
    let child, _ = start store calls.Head
    let _, observation = store.BeginModelStep(request store child, Instant 5L) |> ok

    store.CommitTurn(limits, observation.id, response [], (fun _ _ -> Error "No tools"), Instant 6L)
    |> ok
    |> ignore

    store.ApplyControl(limits, parent, "hold-parent", owner, SessionControl.Pause, Instant 7L)
    |> ok
    |> ignore

    let settings =
        { context = ContextPolicy.defaults
          contentLimits = limits
          model =
            fun _ ->
                { imageDetailPolicy = ImageDetailPolicy.PerImage
                  turn = fun _ _ _ -> failtest "paused fixture cannot request a model" }
          tools = []
          prefix = fun _ -> body "instructions"
          notify = ignore
          clock = fun () -> Instant 10L
          operationTimeout = TimeSpan.FromSeconds 3.
          inlineResultBytes = 4096L
          limits = ExecutionLimits.defaults }

    parent, child, settings

let private stepUntil (execution: Execution) parent predicate =
    task {
        let timer = Diagnostics.Stopwatch.StartNew()

        while not (predicate ()) do
            Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 3.) "child cleanup fixture progressed"
            let! awaited1 = execution.Step(parent, CancellationToken.None)
            awaited1 |> ignore
            do! System.Threading.Tasks.Task.Delay(5)

        return ()
    }

let tests =
    testList
        "delegation"
        [ testList
              "integration"
              [ testCaseTask "oversized delegation objectives are rejected and a large one is presented"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let _, calls = prepare store root 2
                                    let call = calls.Head
                                    let _ = store.StartTool(call.id, Instant 3L) |> ok

                                    let brief goal size : DelegationBrief =
                                        { definition = exact (String.replicate size "x")
                                          inputs = body "Evidence"
                                          binding = call.binding
                                          goal = goal }

                                    Expect.isError
                                        (store.StartChild(limits, call.id, brief true 65536))
                                        "goal brief at the limit"

                                    Expect.isError
                                        (store.StartChild(limits, call.id, brief true 65500))
                                        "goal heading is counted"

                                    Expect.isError
                                        (store.StartChild(limits, call.id, brief false 65536))
                                        "assignment at the limit"

                                    let child = store.StartChild(limits, call.id, brief true 65000) |> ok
                                    return request store child |> ignore
                                })

                    }
                testCaseTask "child working directories preserve the user-selected root directory"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    let call = List.head calls
                                    store.StartTool(call.id, Instant 3L) |> ok |> ignore
                                    let outside = Path.Combine(Path.GetDirectoryName root |> nonNull, "outside")

                                    let brief =
                                        { definition = (exact "Inspect the environment.")
                                          inputs = body "Context."
                                          binding =
                                            { call.binding with
                                                workingDirectory = outside
                                                tools = Set.empty }
                                          goal = false }

                                    let childId = store.StartChild(limits, call.id, brief) |> ok
                                    let child = store.Session childId |> ok |> Option.get

                                    Expect.equal
                                        child.binding.workingDirectory
                                        outside
                                        "directory choice is not a filesystem grant"

                                    Expect.equal
                                        (store.RootWorkingDirectory child.id |> ok)
                                        root
                                        "child resolves the trusted root"

                                    return
                                        Expect.equal
                                            (store.RootWorkingDirectory parent |> ok)
                                            root
                                            "root resolves its own directory"
                                })

                    }
                testCaseTask "child closure waits for cleanup and rechecks new guidance"
                <| fun () ->
                    task {
                        for guidance in [ false; true ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok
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
                                                    (fun selected _ ->
                                                        Expect.equal
                                                            selected
                                                            child
                                                            "cleanup receives the ending child"

                                                        entered.TrySetResult() |> ignore
                                                        release.Task)
                                            )

                                        current <- Some execution

                                        Expect.isTrue
                                            execution.IsBusy
                                            "ready child closure keeps EOF waiting before cleanup starts"

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        do!
                                                            stepUntil execution parent (fun () ->
                                                                entered.Task.IsCompleted)


                                                        Expect.isFalse
                                                            (store.Controls child |> ok).ended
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
                                                            return
                                                                Expect.equal
                                                                    (store.PendingInputs child |> ok |> List.length)
                                                                    1
                                                                    "guidance remains available"
                                                    })
                                                (fun () ->
                                                    task {
                                                        release.TrySetResult(Ok()) |> ignore
                                                        return! execution.Drain()
                                                    }))
                                    })

                    }
                testCaseTask "completed children accept explicit followups and idle sends do not start work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 4
                                    let child, _ = start store calls[0]

                                    let finish text =
                                        let _, model = store.BeginModelStep(request store child, Instant 5L) |> ok

                                        store.CommitTurn(
                                            limits,
                                            model.id,
                                            response [ ModelItem.Text(body text) ],
                                            (fun _ _ -> Error "no tools"),
                                            Instant 6L
                                        )
                                        |> ok
                                        |> ignore

                                        Expect.equal
                                            (store.AdvanceChildren(limits, Instant 7L) |> ok)
                                            1
                                            "one final notification"

                                    finish "first result"
                                    Expect.isFalse (store.Controls child |> ok).ended "Session remains open"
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

                                    Expect.equal
                                        (store.SessionState child |> ok)
                                        SessionState.Idle
                                        "send does not start the model"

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

                                    finish "second result"

                                    let reports =
                                        store.PendingInputs parent
                                        |> ok
                                        |> List.filter (fun input -> input.kind = InputKind.Observation)

                                    Expect.equal reports.Length 2 "each execution has a final report"
                                    Expect.notEqual reports[0].id reports[1].id "reports have separate identities"

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 11L) |> ok)
                                        0
                                        "no duplicate report"

                                    store.ApplyControl(
                                        limits,
                                        child,
                                        "close",
                                        owner,
                                        SessionControl.Close,
                                        Instant 12L
                                    )
                                    |> ok
                                    |> ignore

                                    store.StartTool(calls[3].id, Instant 13L) |> ok |> ignore

                                    return
                                        Expect.isError
                                            (store.SendDelegateMessage(
                                                limits,
                                                calls[3].id,
                                                child,
                                                body "too late",
                                                true,
                                                None
                                            ))
                                            "closed children reject new tasks"
                                })

                    }
                testCaseTask "followup Goal changes are atomic revision checked and preserve independent pause"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let _, calls = prepare store root 7
                                    let child, _ = start store calls[0]

                                    store.ApplyControl(limits, child, "pause", owner, SessionControl.Pause, Instant 5L)
                                    |> ok
                                    |> ignore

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

                                    Expect.isError
                                        (change 4 1L (set "obsolete") "obsolete input")
                                        "clear keeps revision tombstone"

                                    Expect.isError
                                        (change 5 2L ChildGoalAction.Reactivate "no objective")
                                        "reactivation requires a retained objective"

                                    change 6 2L (set "fresh objective") "fresh task" |> ok |> ignore

                                    Expect.equal
                                        (store.Goal child |> ok |> Option.get).revision
                                        3L
                                        "revision increases across clear"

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

                                    Expect.equal
                                        repeated.entry
                                        first.entry
                                        "accepted message deduplicates after later changes"

                                    return
                                        Expect.equal
                                            (store.Goal child |> ok |> Option.get).revision
                                            3L
                                            "deduplication cannot roll back Goal"
                                })

                    }
                testCaseTask "final notifications use reserved capacity and preserve exact output access"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 2

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxPendingInputs = 2 }

                                    let child, _ = start store calls[0]

                                    let admit id =
                                        store.AdmitMessage(
                                            limits,
                                            { requestId = id
                                              selector = "main"
                                              requestedWorkdir = None
                                              binding = calls[0].binding
                                              content = body id }
                                        )

                                    admit "fills ordinary capacity" |> ok |> ignore

                                    Expect.isError
                                        (admit "cannot use reservation")
                                        "user input cannot consume reserved notification"

                                    store.StartTool(calls[1].id, Instant 5L) |> ok |> ignore

                                    Expect.isError
                                        (store.StartChild(
                                            limits,
                                            calls[1].id,
                                            { definition = (exact "new child")
                                              inputs = body ""
                                              binding = calls[1].binding
                                              goal = false }
                                        ))
                                        "child creation reserves before execution"

                                    let _, model = store.BeginModelStep(request store child, Instant 6L) |> ok

                                    store.CommitTurn(
                                        limits,
                                        model.id,
                                        response [ ModelItem.Text(body "exact final answer") ],
                                        (fun _ _ -> Error "no tools"),
                                        Instant 7L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isFalse
                                        (store.PendingInputs parent
                                         |> ok
                                         |> List.exists (fun input -> input.source = InputSource.Session child))
                                        "ordinary commentary stays local"

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 8L) |> ok)
                                        1
                                        "full ordinary inbox cannot block final notification"

                                    let report =
                                        store.PendingInputs parent
                                        |> ok
                                        |> List.find (fun input -> input.kind = InputKind.Observation)

                                    use json = System.Text.Json.JsonDocument.Parse(Content.preview report.content)

                                    let digest =
                                        (json.RootElement.GetProperty("output")).[0].GetString()
                                        |> ContentDigest.tryParse
                                        |> ok

                                    let reference = store.ContentReference digest |> ok |> Option.get
                                    let bytes = store.ReadContent(reference, 0L, 4096, 4096) |> ok

                                    return
                                        Expect.stringContains
                                            (Utf8.decode bytes)
                                            "exact final answer"
                                            "reference retains original final text"
                                })

                    }
                testCaseTask "delegate wait is cancellable observes messages and excludes unrelated targets"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 2
                                    let child, _ = start store calls[0]
                                    store.StartTool(calls[1].id, Instant 5L) |> ok |> ignore

                                    let wait =
                                        store.WaitDelegate(calls[1].id, Some child, 1000, CancellationToken.None)

                                    Expect.isFalse wait.IsCompleted "subscription waits without polling"

                                    store.AdmitMessage(
                                        limits,
                                        { requestId = "while waiting"
                                          selector = "main"
                                          requestedWorkdir = None
                                          binding = calls[0].binding
                                          content = body "new guidance" }
                                    )
                                    |> ok
                                    |> ignore

                                    let! awaited5 = wait
                                    Expect.equal (awaited5 |> ok) "messages" "user input wakes waiting tool"
                                    let unknown = SessionId.derive [ "unrelated" ] |> ok

                                    let! awaited6 =
                                        store.WaitDelegate(calls[1].id, Some unknown, 100, CancellationToken.None)

                                    Expect.isError (awaited6) "unknown target rejects"

                                    return
                                        Expect.isTrue
                                            (store.PendingInputs parent
                                             |> ok
                                             |> List.exists (fun input -> input.source = owner))
                                            "wait does not consume messages"
                                })

                    }
                testCaseTask "local wait leaves a single execution slot available for child progress"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    let child, _ = start store calls[0]

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxRunningCalls = 1 }

                                    let native =
                                        { name = "delegate"
                                          providerCallId = "wait"
                                          arguments = exact """{"operation":"wait","timeout_ms":1000}""" }

                                    let declaration =
                                        { name = "delegate"
                                          description = "delegate"
                                          inputSchema = exact "{}"
                                          contractKey = "delegate" }

                                    let _, model =
                                        store.BeginModelStep(
                                            (let requestFactsSource = request store parent

                                             { requestFactsSource with
                                                 facts =
                                                     { requestFactsSource.facts with
                                                         tools = [ declaration ] } }),
                                            Instant 5L
                                        )
                                        |> ok

                                    let _, waiting, _ =
                                        store.CommitTurn(
                                            limits,
                                            model.id,
                                            response [ ModelItem.ToolCall native ],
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

                                    let! awaited7 = changed

                                    return
                                        Expect.equal (awaited7 |> ok) "changed" "child progress wakes the subscription"
                                })

                    }
                testCaseTask "host suspension preserves child Goals and interrupted results through restart"
                <| fun () ->
                    task {
                        for sourceReturned in [ true; false ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        let parent, child =
                                            use store = Store.openDirectory root |> ok
                                            let parent, calls = prepare store root 1
                                            store.StartTool(calls[0].id, Instant 3L) |> ok |> ignore

                                            let child =
                                                store.StartChild(
                                                    limits,
                                                    calls[0].id,
                                                    { definition = (exact "Continue after restart")
                                                      inputs = body "context"
                                                      binding = calls[0].binding
                                                      goal = true }
                                                )
                                                |> ok

                                            if sourceReturned then
                                                store.CompleteTool(
                                                    limits,
                                                    calls[0].id,
                                                    CallOutcome.Returned None,
                                                    Instant 4L
                                                )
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
                                        reopened.AbandonRunning(limits, Instant 8L) |> ok |> ignore

                                        reopened.ApplyControl(
                                            limits,
                                            parent,
                                            "resume",
                                            owner,
                                            SessionControl.Resume,
                                            Instant 9L
                                        )
                                        |> ok
                                        |> ignore

                                        Expect.isFalse
                                            (reopened.Controls child |> ok).stopped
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
                                            return
                                                Expect.isOk
                                                    (reopened.BeginModelStep(parentRequest, Instant 11L))
                                                    "interrupted tool result wakes the parent after resume"
                                    })

                    }
                testCaseTask "unknown delegation source does not prevent a confirmed child final report"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    store.StartTool(calls[0].id, Instant 3L) |> ok |> ignore

                                    let child =
                                        store.StartChild(
                                            limits,
                                            calls[0].id,
                                            { definition = (exact "Finish")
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

                                    let _, model = store.BeginModelStep(request store child, Instant 5L) |> ok

                                    store.CommitTurn(
                                        limits,
                                        model.id,
                                        response [ ModelItem.Text(body "done") ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 7L) |> ok)
                                        1
                                        "confirmed child report survives uncertain source outcome"

                                    return
                                        Expect.isEmpty (store.PendingChildren parent |> ok) "reservation is released"
                                })

                    }
                testCaseTask "child capacity counts tasks and context-only input does not create a task"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 3

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxSubagents = 1 }

                                    let child, brief = start store calls[0]
                                    let _, model = store.BeginModelStep(request store child, Instant 5L) |> ok

                                    store.CommitTurn(
                                        limits,
                                        model.id,
                                        response [ ModelItem.Text(body "done") ],
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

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

                                    Expect.isEmpty
                                        (store.PendingChildren parent |> ok)
                                        "context-only input owns no task reservation"

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 8L) |> ok)
                                        0
                                        "no synthetic cancelled report"

                                    start store calls[1] |> ignore
                                    store.StartTool(calls[2].id, Instant 9L) |> ok |> ignore

                                    Expect.isError
                                        (store.SendDelegateMessage(
                                            limits,
                                            calls[2].id,
                                            child,
                                            body "follow up",
                                            true,
                                            None
                                        ))
                                        "followup respects active task capacity"

                                    return
                                        Expect.isError
                                            (store.AdmitMessage(
                                                limits,
                                                { admission with
                                                    requestId = "new-task" },
                                                target = child
                                            ))
                                            "direct user task respects capacity"
                                })

                    }
                testCaseTask "a stale delegation invocation cannot cancel newly authorized child work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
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

                                    return
                                        Expect.isFalse
                                            (store.Controls child |> ok).stopped
                                            "the newer work remains authorized"
                                })

                    }
                testCaseTask
                    "child messages prevent stale waiting and wake an existing waiting Goal without clearing pause"
                <| fun () ->
                    task {
                        for beforeDecision in [ true; false ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok

                                        let parent, calls =
                                            prepareWithGoal store root 1 (Some(exact "Coordinate children"))

                                        let child, _ = start store calls[0]

                                        let native session declaration arguments =
                                            let _, model =
                                                store.BeginModelStep(
                                                    (let requestFactsSource = request store session

                                                     { requestFactsSource with
                                                         facts =
                                                             { requestFactsSource.facts with
                                                                 tools = [ declaration ] } }),
                                                    Instant 5L
                                                )
                                                |> ok

                                            let call =
                                                { name = declaration.name
                                                  providerCallId = "operation"
                                                  arguments = exact arguments }

                                            let _, calls, _ =
                                                store.CommitTurn(
                                                    limits,
                                                    model.id,
                                                    response [ ModelItem.ToolCall call ],
                                                    (fun _ _ -> Ok(CallResources.execution None)),
                                                    Instant 6L
                                                )
                                                |> ok

                                            let call = List.exactlyOne calls
                                            store.StartTool(call.id, Instant 7L) |> ok |> ignore
                                            call

                                        let send =
                                            native
                                                child
                                                { name = "delegate"
                                                  description = "delegate"
                                                  inputSchema = exact "{}"
                                                  contractKey = "delegate" }
                                                "{}"

                                        let waiting =
                                            native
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
                                            store.CompleteTool(
                                                limits,
                                                waiting.id,
                                                CallOutcome.Returned None,
                                                Instant 8L
                                            )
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

                                            store.ApplyControl(
                                                limits,
                                                parent,
                                                "pause",
                                                owner,
                                                SessionControl.Pause,
                                                Instant 9L
                                            )
                                            |> ok
                                            |> ignore

                                            message ()

                                            Expect.isTrue
                                                (store.Controls parent |> ok).paused
                                                "message cannot remove explicit pause"

                                        return
                                            Expect.equal
                                                (store.Goal parent |> ok |> Option.get).state
                                                GoalState.Active
                                                "question remains actionable"
                                    })

                    }
                testCaseTask "direct user tasks in reused children reserve a fresh report and withdrawal releases it"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    let child, _ = start store calls[0]
                                    let _, model = store.BeginModelStep(request store child, Instant 5L) |> ok

                                    store.CommitTurn(
                                        limits,
                                        model.id,
                                        response [],
                                        (fun _ _ -> Error "no tools"),
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 7L) |> ok)
                                        1
                                        "original execution ends"

                                    let selected = store.Session child |> ok |> Option.get

                                    let task =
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

                                    store.ApplyControl(
                                        limits,
                                        child,
                                        "withdraw",
                                        owner,
                                        SessionControl.WithdrawInput task.entry,
                                        Instant 9L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 10L) |> ok)
                                        1
                                        "withdrawal settles the unused notification reservation"

                                    let reports =
                                        store.PendingInputs parent
                                        |> ok
                                        |> List.filter (fun input -> input.kind = InputKind.Observation)

                                    Expect.equal reports.Length 2 "new task has a separate final notification"

                                    return
                                        Expect.equal
                                            (store.SessionState child |> ok)
                                            SessionState.Idle
                                            "no task runs after withdrawal"
                                })

                    }
                testCaseTask "unknown child cleanup pauses without a success report and Resume rechecks resources"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, child, settings = cleanupFixture store root
                                    let mutable observations = 0
                                    let mutable resolved = false

                                    let execution =
                                        Execution(
                                            store,
                                            settings,
                                            closeChild =
                                                (fun _ _ ->
                                                    Interlocked.Increment(&observations) |> ignore

                                                    Task.FromResult(
                                                        if resolved then
                                                            Ok()
                                                        else
                                                            Error "session_owned: external termination is unknown"
                                                    ))
                                        )

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do!
                                                        stepUntil execution parent (fun () ->
                                                            (store.Transact(fun transaction ->
                                                                StoreRecords.controlsIn transaction child)
                                                             |> ok)
                                                                .paused)


                                                    Expect.isFalse
                                                        (store.Controls child |> ok).ended
                                                        "unknown cleanup does not close the assignment"

                                                    Expect.isFalse
                                                        execution.HasPendingWork
                                                        "suspension does not keep script drain active"

                                                    Expect.equal
                                                        observations
                                                        1
                                                        "a suspended child does not automatically retry cleanup"

                                                    let notices = store.PendingInputs child |> ok

                                                    Expect.isTrue
                                                        (notices
                                                         |> List.exists (fun input ->
                                                             input.source = InputSource.Runtime "child-cleanup"))
                                                        "cleanup reason is retained"

                                                    resolved <- true

                                                    store.ApplyControl(
                                                        limits,
                                                        child,
                                                        "resume-cleanup",
                                                        owner,
                                                        SessionControl.Resume,
                                                        Instant 11L
                                                    )
                                                    |> ok
                                                    |> ignore

                                                    Expect.isTrue
                                                        execution.IsBusy
                                                        "Resume keeps EOF waiting before the next cleanup starts"

                                                    do!
                                                        stepUntil execution parent (fun () ->
                                                            store.PendingChildren parent |> ok |> List.isEmpty)


                                                    return
                                                        Expect.equal
                                                            observations
                                                            2
                                                            "explicit Resume rechecks the actual resource state"
                                                })
                                            (fun () -> task { return! execution.Drain() }))
                                })

                    }
                testCaseTask "shutdown cannot bypass unfinished child cleanup"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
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
                                                (fun _ _ ->
                                                    task {
                                                        entered.TrySetResult() |> ignore
                                                        let! result = release.Task
                                                        returned.TrySetResult() |> ignore
                                                        return result
                                                    })
                                        )

                                    use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                    let running = execution.Run stop.Token

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! entered.Task.WaitAsync(TimeSpan.FromSeconds 3.)
                                                    stop.Cancel()

                                                    do!
                                                        (Galatea.TestSupport.throwsTask<AggregateException>
                                                            (fun () ->
                                                                task {
                                                                    return!
                                                                        running.WaitAsync(TimeSpan.FromSeconds 3.)

                                                                })
                                                            "bounded shutdown reports unfinished cleanup")

                                                    Expect.isFalse
                                                        (store.Controls child |> ok).ended
                                                        "shutdown cannot manufacture successful closure"

                                                    Expect.isTrue
                                                        (store.Transact(fun transaction ->
                                                            StoreRecords.controlsIn transaction child)
                                                         |> ok)
                                                            .paused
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
                                                }))
                                })

                    }
                testCaseTask "parent stop closes child admission before report cleanup"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    let child, _ = start store calls.Head

                                    store.ApplyControl(
                                        limits,
                                        parent,
                                        "stop",
                                        owner,
                                        SessionControl.Cancel,
                                        Instant 5L
                                    )
                                    |> ok
                                    |> ignore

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

                                    store.ApplyControl(
                                        limits,
                                        parent,
                                        "resume",
                                        owner,
                                        SessionControl.Resume,
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                    return
                                        Expect.isTrue
                                            (store.Controls child |> ok).stopped
                                            "parent resume cannot revive the cancelled assignment"
                                })

                    }
                testCaseTask "pending final or cancellation reports suspend their parent on restart"
                <| fun () ->
                    task {
                        for cancelChild in [ false; true ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        let parent, child =
                                            use store = Store.openDirectory root |> ok
                                            let parent, calls = prepare store root 1
                                            let child, _ = start store calls.Head

                                            let finish session at =
                                                let _, turn =
                                                    store.BeginModelStep(request store session, Instant at) |> ok

                                                store.CommitTurn(
                                                    limits,
                                                    turn.id,
                                                    response [],
                                                    (fun _ _ -> Error "no tools"),
                                                    Instant(at + 1L)
                                                )
                                                |> ok
                                                |> ignore

                                            finish parent 5L
                                            finish child 7L

                                            if cancelChild then
                                                store.ApplyControl(
                                                    limits,
                                                    child,
                                                    "cancel-child",
                                                    owner,
                                                    SessionControl.Cancel,
                                                    Instant 9L
                                                )
                                                |> ok
                                                |> ignore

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
                                            (store.Controls child |> ok).ended
                                            "final reporting keeps the child open"

                                        Expect.isTrue
                                            (store.Controls parent |> ok).paused
                                            "local delivery does not resume model execution"

                                        Expect.isError
                                            (store.BeginModelStep(request store parent, Instant 12L))
                                            "no automatic model request"

                                        store.ApplyControl(
                                            limits,
                                            parent,
                                            "resume",
                                            owner,
                                            SessionControl.Resume,
                                            Instant 13L
                                        )
                                        |> ok
                                        |> ignore

                                        return
                                            Expect.isOk
                                                (store.BeginModelStep(request store parent, Instant 14L))
                                                "explicit resume permits observation of the report"
                                    })

                    }
                testCaseTask "clearing an absent goal preserves ordinary assigned work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let _, calls = prepare store root 1
                                    let child, _ = start store calls.Head
                                    let before = store.Goal child |> ok
                                    Expect.isNone before "ordinary children have no Goal"
                                    Expect.isNone (store.Goal child |> ok) "ordinary work has no continued goal"

                                    let clear () =
                                        store.ApplyControl(
                                            limits,
                                            child,
                                            "clear-absent-goal",
                                            owner,
                                            SessionControl.Goal(0L, None),
                                            Instant 5L
                                        )
                                        |> ok

                                    let accepted = clear ()
                                    Expect.isFalse accepted.duplicate "first control is admitted"
                                    Expect.isTrue (clear ()).duplicate "retry returns the same receipt"

                                    Expect.equal
                                        (store.Goal child |> ok)
                                        before
                                        "clearing no goal cannot cancel or revise its assignment"

                                    return
                                        Expect.isFalse (store.Controls child |> ok).ended "the child remains available"
                                })

                    }
                testCaseTask "child cancellation reports bound unresolved handles without hiding additional work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, delegates = prepare store root 1
                                    let child, _ = start store delegates.Head

                                    let declaration =
                                        { name = "patch"
                                          description = "patch"
                                          inputSchema = exact "{}"
                                          contractKey = "patch" }

                                    let _, model =
                                        store.BeginModelStep(
                                            (let requestFactsSource = request store child

                                             { requestFactsSource with
                                                 facts =
                                                     { requestFactsSource.facts with
                                                         tools = [ declaration ] } }),
                                            Instant 5L
                                        )
                                        |> ok

                                    let items =
                                        [ for index in 1..40 ->
                                              ModelItem.ToolCall
                                                  { name = "patch"
                                                    providerCallId = string index
                                                    arguments = exact "{}" } ]

                                    let _, calls, _ =
                                        store.CommitTurn(
                                            { limits with maxParts = 64 },
                                            model.id,
                                            response items,
                                            (fun _ _ -> Ok(CallResources.execution None)),
                                            Instant 6L
                                        )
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

                                    store.ApplyControl(
                                        limits,
                                        child,
                                        "cancel",
                                        owner,
                                        SessionControl.Cancel,
                                        Instant 9L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 10L) |> ok)
                                        1
                                        "cancellation report is delivered"

                                    let report =
                                        store.PendingInputs parent
                                        |> ok
                                        |> List.find (fun input -> input.kind = InputKind.Observation)

                                    use json = System.Text.Json.JsonDocument.Parse(Content.preview report.content)

                                    Expect.equal
                                        (json.RootElement.GetProperty("unresolved").GetArrayLength())
                                        32
                                        "bounded handle sample"

                                    Expect.isTrue
                                        (json.RootElement.GetProperty("unresolved_more").GetBoolean())
                                        "additional handles remain explicit"

                                    return
                                        Expect.equal
                                            (store.Calls()
                                             |> ok
                                             |> List.filter (fun (call, _) -> call.session = child)
                                             |> List.length)
                                            41
                                            "sampling does not discard tool history"
                                })

                    }
                testCaseTask "child preview falls back to its saved brief objective"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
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

                                    return
                                        Expect.equal
                                            matching.sessions.Head.session.id
                                            child
                                            "brief objective is searchable"
                                })

                    }
                testCaseTask "large child reports become exact references and survive restart without redelivery"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let parent, child, reportId, reference =
                                        use store = Store.openDirectory root |> ok
                                        let parent, calls = prepare store root 1
                                        let child, _ = start store calls.Head
                                        let _, turn = store.BeginModelStep(request store child, Instant 5L) |> ok

                                        store.CommitTurn(
                                            limits,
                                            turn.id,
                                            response [],
                                            (fun _ _ -> Error "no tools"),
                                            Instant 6L
                                        )
                                        |> ok
                                        |> ignore

                                        let bounded =
                                            { limits with
                                                maxInlineUtf8Bytes = 128L }

                                        Expect.equal
                                            (store.AdvanceChildren(bounded, Instant 7L) |> ok)
                                            1
                                            "large report delivered"

                                        let report =
                                            store.PendingInputs parent
                                            |> ok
                                            |> List.find (fun input -> input.kind = InputKind.Observation)

                                        let reference = AgentContent.references report.content |> List.exactlyOne

                                        Expect.isGreaterThan
                                            (ExactContentRef.byteLength reference)
                                            bounded.maxInlineUtf8Bytes
                                            "full report exceeds inline limit"

                                        use document =
                                            System.Text.Json.JsonDocument.Parse(
                                                store.ReadContent(reference, 0L, 4096, 4096) |> ok
                                            )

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
                                        (reopened.PendingInputs parent
                                         |> ok
                                         |> List.filter (fun input -> input.kind = InputKind.Observation)
                                         |> List.map _.id)
                                        [ reportId ]
                                        "one durable report"

                                    return
                                        Expect.isGreaterThan
                                            (reopened.ReadContent(reference, 0L, 4096, 4096) |> ok).Length
                                            128
                                            "exact bytes survive restart"
                                })

                    }
                testCaseTask "a delegated goal continues past a natural stop and reports its terminal outcome"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 2
                                    let call = calls.Head
                                    let _, started = store.StartTool(call.id, Instant 3L) |> ok

                                    let brief: DelegationBrief =
                                        { definition = (exact "Finish the artifact")
                                          inputs = body "Evidence"
                                          binding = call.binding
                                          goal = true }

                                    let child = store.StartChild(limits, call.id, brief) |> ok

                                    store.CompleteTool(limits, started.id, CallOutcome.Returned None, Instant 4L)
                                    |> ok
                                    |> ignore

                                    let bind _ _ = Error "No checks"

                                    let turn () =
                                        let _, observation =
                                            store.BeginModelStep(request store child, Instant 5L) |> ok

                                        store.CommitTurn(limits, observation.id, response [], bind, Instant 6L)
                                        |> ok
                                        |> ignore

                                    let nativeDecision decision =
                                        store.PrepareContinuation(child, limits) |> ok |> ignore

                                        let request =
                                            (let requestFactsSource = request store child

                                             { requestFactsSource with
                                                 facts =
                                                     { requestFactsSource.facts with
                                                         tools = [ GoalTool.declaration ] } })

                                        let _, model = store.BeginModelStep(request, Instant 7L) |> ok

                                        let native =
                                            { name = "goal_decide"
                                              providerCallId = "decision"
                                              arguments = exact decision }

                                        let bind _ _ = Ok(CallResources.execution None)

                                        let _, calls, _ =
                                            store.CommitTurn(
                                                limits,
                                                model.id,
                                                { response [ ModelItem.ToolCall native ] with
                                                    stopReason = StopReason.ToolUse },
                                                bind,
                                                Instant 8L
                                            )
                                            |> ok

                                        let _, observation =
                                            store.StartTool((List.exactlyOne calls).id, Instant 8L) |> ok

                                        store.CompleteTool(
                                            limits,
                                            observation.id,
                                            CallOutcome.Returned None,
                                            Instant 8L
                                        )
                                        |> ok
                                        |> ignore

                                    turn ()

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 6L) |> ok)
                                        0
                                        "natural stop cannot end a goal child"

                                    nativeDecision
                                        """{"action":"wait","reason":"Select an output format.","observations":[]}"""

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 8L) |> ok)
                                        0
                                        "waiting does not end assignment"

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

                                    nativeDecision
                                        """{"action":"complete","reason":"Finished, without configured verification."}"""

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 9L) |> ok)
                                        1
                                        "goal outcome ends assignment"

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 10L) |> ok)
                                        0
                                        "one terminal report"

                                    let report =
                                        store.PendingInputs parent
                                        |> ok
                                        |> List.find (fun input -> input.kind = InputKind.Observation)

                                    use json = System.Text.Json.JsonDocument.Parse(Content.preview report.content)

                                    Expect.equal
                                        (json.RootElement.GetProperty("goal").GetProperty("state").GetString())
                                        "completed"
                                        "report carries structured outcome"

                                    return
                                        Expect.equal
                                            (store.SessionState child |> ok)
                                            SessionState.Idle
                                            "child awaits an authorized follow-up"
                                })

                    }
                testCaseTask "child model failures retain the assignment and require explicit resume"
                <| fun () ->
                    task {
                        for failure in [ CallOutcome.Failed; CallOutcome.Refused ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        let parent, child =
                                            use store = Store.openDirectory root |> ok
                                            let parent, calls = prepare store root 1
                                            let child, _ = start store calls.Head

                                            let model, observation =
                                                store.BeginModelStep(request store child, Instant 5L) |> ok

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
                                            (reopened.Controls child |> ok).ended
                                            "assignment is still available"

                                        Expect.isTrue
                                            (reopened.Controls parent |> ok).paused
                                            "restart suspends the root"

                                        return
                                            Expect.isNonEmpty
                                                (reopened.PendingInputs child |> ok)
                                                "child guidance remains available"
                                    })

                    }
                testCaseTask "ordinary children preserve rejected and unknown model outcomes"
                <| fun () ->
                    task {
                        for outcome in
                            [ CallOutcome.Refused(Problem.create (body "Retry later."))
                              CallOutcome.Indeterminate(Problem.interrupted (body "The response is unknown."))
                              CallOutcome.Refused(
                                  Problem.provider
                                      (ProviderError.create ProviderErrorKind.ContextLimit)
                                      ExecutionEvidence.NotStarted
                                      (body "Context repair is needed.")
                              ) ] do
                            do!
                                temporary (fun root ->
                                    task {
                                        use store = Store.openDirectory root |> ok
                                        let parent, calls = prepare store root 1
                                        let child, _ = start store calls.Head

                                        store.Configure
                                            { ExecutionLimits.defaults with
                                                maxOutputTokens = 128L }

                                        let model, observation =
                                            store.BeginModelStep(request store child, Instant 5L) |> ok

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
                                            (store.Controls child |> ok).ended
                                            "recovery can still resume the child"

                                        return
                                            Expect.isEmpty
                                                (store.PendingInputs parent
                                                 |> ok
                                                 |> List.filter (fun input -> input.kind = InputKind.Observation))
                                                "no false failure reaches the parent"
                                    })

                    }
                testCaseTask "bounded child scans reach later reports and revisit earlier work"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 130

                                    store.Configure
                                        { ExecutionLimits.defaults with
                                            maxSubagents = 130
                                            maxPendingInputs = 256
                                            maxOutputTokens = 128L }

                                    let children = calls |> List.take 129 |> List.map (start store >> fst)

                                    let finish child =
                                        let _, observation =
                                            store.BeginModelStep(request store child, Instant 5L) |> ok

                                        store.CommitTurn(
                                            limits,
                                            observation.id,
                                            response [],
                                            (fun _ _ -> Error "No tools"),
                                            Instant 6L
                                        )
                                        |> ok
                                        |> ignore

                                    let advance () =
                                        store.AdvanceChildren(limits, Instant 10L) |> ok

                                    finish (List.last children)
                                    Expect.isTrue (store.HasPendingChildReport() |> ok) "later report is ready"

                                    Expect.equal
                                        (advance ())
                                        0
                                        "the first batch inspects only the first 128 waiting children"

                                    Expect.equal
                                        (advance ())
                                        1
                                        "the next batch reaches the ready child beyond the limit"

                                    let later, _ = start store (List.last calls)
                                    finish children.Head
                                    Expect.equal (advance ()) 1 "new children cannot postpone revisiting earlier work"
                                    Expect.equal (advance ()) 0 "completed reports are not delivered again"

                                    Expect.equal
                                        (store.SessionState later |> ok)
                                        SessionState.Runnable
                                        "newer work remains available"

                                    Expect.equal
                                        (store.PendingInputs parent
                                         |> ok
                                         |> List.filter (fun input -> input.kind = InputKind.Observation)
                                         |> List.length)
                                        2
                                        "each ready child reports once"

                                    return
                                        Expect.isFalse
                                            (store.HasPendingChildReport() |> ok)
                                            "waiting children owe no ready report"
                                })

                    }
                testCaseTask "child identity report and exact brief survive restart without finish"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    let parent, child, handle =
                                        use store = Store.openDirectory root |> ok
                                        let parent, calls = prepare store root 1
                                        let _, observation = store.StartTool(calls.Head.id, Instant 3L) |> ok

                                        let brief =
                                            { definition = (exact "Analyze the evidence.")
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
                                                    definition = (exact "changed") }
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

                                        let request = request store child

                                        Expect.isTrue
                                            (request.conversation
                                             |> List.exists (function
                                                 | TranscriptItem.Input(_, content) ->
                                                     (Content.preview content).Contains("Analyze the evidence.")
                                                 | _ -> false))
                                            "authorized brief reaches the request"

                                        let _, turn = store.BeginModelStep(request, Instant 5L) |> ok

                                        store.CommitTurn(
                                            limits,
                                            turn.id,
                                            response [],
                                            (fun _ _ -> Error "no tools"),
                                            Instant 6L
                                        )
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

                                    Expect.equal
                                        (reopened.AdvanceChildren(limits, Instant 11L) |> ok)
                                        0
                                        "report is deduplicated"

                                    Expect.isFalse
                                        (reopened.HasPendingChildReport() |> ok)
                                        "delivered child report no longer keeps the host alive"

                                    Expect.equal
                                        (reopened.SessionState child |> ok)
                                        SessionState.Idle
                                        "child execution finished"

                                    let report =
                                        reopened.PendingInputs parent
                                        |> ok
                                        |> List.find (fun input -> input.kind = InputKind.Observation)

                                    Expect.equal
                                        report.source
                                        (InputSource.Session child)
                                        "child report never impersonates the user"

                                    Expect.stringContains
                                        (Content.preview report.content)
                                        (CallId.toText handle)
                                        "report belongs to the start Call"

                                    return
                                        Expect.stringContains
                                            (Content.preview report.content)
                                            "returned"
                                            "ordinary return does not claim verified success"
                                })

                    }
                testCaseTask "parent pause and tool narrowing are inherited without overwriting child controls"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    let child, _ = start store calls.Head

                                    let control id target value =
                                        store.ApplyControl(limits, target, id, owner, value, Instant 10L)
                                        |> ok
                                        |> ignore

                                    control "parent-pause" parent SessionControl.Pause

                                    Expect.isTrue
                                        (store.Controls child |> ok).paused
                                        "parent pause applies immediately"

                                    control "child-pause" child SessionControl.Pause
                                    control "parent-resume" parent SessionControl.Resume
                                    Expect.isTrue (store.Controls child |> ok).paused "independent child pause remains"
                                    control "child-resume" child SessionControl.Resume
                                    Expect.isFalse (store.Controls child |> ok).paused "both pauses lifted"

                                    control
                                        "narrow"
                                        parent
                                        (SessionControl.Bind
                                            { BindingChange.empty with
                                                tools = Some(set [ "delegate" ]) })

                                    let effective = (store.Session child |> ok |> Option.get).binding

                                    return
                                        Expect.equal
                                            effective.tools
                                            (set [ "delegate" ])
                                            "removed tools cannot remain granted below the parent"
                                })

                    }
                testCaseTask "final notifications preserve independent parent pauses"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 1
                                    let child, _ = start store calls.Head
                                    let otherParent, otherCalls = prepareAt store root 1 None "other"
                                    let otherChild, _ = start store otherCalls.Head

                                    let output child texts =
                                        let _, model = store.BeginModelStep(request store child, Instant 5L) |> ok

                                        store.CommitTurn(
                                            { limits with maxParts = 256 },
                                            model.id,
                                            response (texts |> List.map (body >> ModelItem.Text)),
                                            (fun _ _ -> Error "no tools"),
                                            Instant 6L
                                        )
                                        |> ok
                                        |> ignore

                                    output child (List.replicate 129 "held")
                                    output otherChild [ "ready" ]

                                    store.AdmitMessage(
                                        limits,
                                        { requestId = "fill"
                                          selector = "main"
                                          requestedWorkdir = None
                                          binding = (store.Session parent |> ok |> Option.get).binding
                                          content = body "guidance" }
                                    )
                                    |> ok
                                    |> ignore

                                    for session in [ parent; otherParent ] do
                                        store.ApplyControl(
                                            limits,
                                            session,
                                            SessionId.toText session + "-pause",
                                            InputSource.User,
                                            SessionControl.Pause,
                                            Instant 7L
                                        )
                                        |> ok
                                        |> ignore

                                    let delivered =
                                        System.Threading.Tasks.TaskCompletionSource<unit>(
                                            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                                        )

                                    use _changes =
                                        store.Changed.Subscribe(fun () ->
                                            if
                                                (store.PendingInputs otherParent |> ok)
                                                |> List.exists (fun input ->
                                                    input.source = InputSource.Session otherChild)
                                            then
                                                delivered.TrySetResult() |> ignore)

                                    let execution =
                                        Execution(
                                            store,
                                            { context = ContextPolicy.defaults
                                              contentLimits = limits
                                              model =
                                                fun _ ->
                                                    { imageDetailPolicy = ImageDetailPolicy.PerImage
                                                      turn =
                                                        fun _ _ _ -> failtest "Paused Sessions cannot invoke a model" }
                                              tools = []
                                              prefix = fun _ -> body "instructions"

                                              notify = ignore
                                              clock = fun () -> Instant 10L
                                              operationTimeout = TimeSpan.FromSeconds 3.
                                              inlineResultBytes = 4096L
                                              limits =
                                                { ExecutionLimits.defaults with
                                                    maxPendingInputs = 1 } }
                                        )

                                    use stop = new System.Threading.CancellationTokenSource()
                                    let running = execution.Run stop.Token

                                    return!
                                        (Galatea.TestSupport.withAsyncCleanup
                                            (fun () ->
                                                task {
                                                    do! delivered.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                                                    return
                                                        Expect.isTrue
                                                            (store.Controls otherParent |> ok).paused
                                                            "local delivery preserves pause"
                                                })
                                            (fun () ->
                                                task {
                                                    stop.Cancel()
                                                    return! running
                                                }))
                                })

                    }
                testCaseTask "children reserve tokens atomically from the same root budget"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 2
                                    let first, _ = start store calls[0]
                                    let second, _ = start store calls[1]
                                    let requestA = request store first
                                    let requestB = request store second
                                    let charged = store.BudgetUsage parent |> ok
                                    let reservation = Context.estimate requestA + 128L

                                    store.ApplyControl(
                                        limits,
                                        parent,
                                        "budget",
                                        owner,
                                        SessionControl.Budget(charged + reservation),
                                        Instant 10L
                                    )
                                    |> ok
                                    |> ignore

                                    store.BeginModelStep(requestA, Instant 11L) |> ok |> ignore

                                    Expect.isError
                                        (store.BeginModelStep(requestB, Instant 11L))
                                        "a sibling cannot spend the same remaining tokens"

                                    Expect.equal
                                        (store.BudgetUsage second |> ok)
                                        (charged + reservation)
                                        "all descendants report root usage"

                                    return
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
                                })

                    }
                testCaseTask "backup preserves owed child reports and inherited pause without inventing child pauses"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok
                                    let parent, calls = prepare store root 2
                                    let completed, _ = start store calls[0]
                                    let pending, _ = start store calls[1]
                                    let _, turn = store.BeginModelStep(request store completed, Instant 5L) |> ok

                                    store.CommitTurn(
                                        limits,
                                        turn.id,
                                        response [],
                                        (fun _ _ -> Error "no tools"),
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                    let archive = Path.Combine(root, "archive")
                                    Backup.create store (Path.Combine(root, "source", "notes")) archive |> ok
                                    let destination = Path.Combine(root, "restored")
                                    Backup.restore limits archive destination |> ok
                                    use restored = Store.openDirectory (Path.Combine(destination, "store")) |> ok

                                    Expect.isTrue
                                        (restored.Controls pending |> ok).paused
                                        "children inherit restored root pause"

                                    Expect.equal
                                        (restored.AdvanceChildren(limits, Instant 7L) |> ok)
                                        1
                                        "completed report survives snapshot"

                                    Expect.equal
                                        (restored.AdvanceChildren(limits, Instant 8L) |> ok)
                                        0
                                        "report still deduplicates"

                                    restored.ApplyControl(
                                        limits,
                                        parent,
                                        "resume",
                                        owner,
                                        SessionControl.Resume,
                                        Instant 9L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isFalse
                                        (restored.Controls pending |> ok).paused
                                        "root resume lifts the inherited restore pause"

                                    return
                                        Expect.equal
                                            (restored.SessionState completed |> ok)
                                            SessionState.Idle
                                            "completed child stays idle"
                                })

                    }
                testCaseTask "a brief narrows execution authority while retained content is shared"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let _, calls = prepare store root 1
                                    store.StartTool(calls.Head.id, Instant 3L) |> ok |> ignore
                                    let original = calls.Head.binding

                                    let brief binding =
                                        { definition = (exact "Inspect.")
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

                                    Expect.isEmpty
                                        (store.Session child |> ok |> Option.get).binding.tools
                                        "narrowed brief is admitted"

                                    let references =
                                        (request store child).conversation
                                        |> List.collect (function
                                            | TranscriptItem.Input(_, content) -> AgentContent.references content
                                            | _ -> [])

                                    Expect.equal
                                        references
                                        [ reference ]
                                        "brief shares retained evidence without a grant"

                                    Expect.equal
                                        (store.ReadContent(reference, 0L, 1024, 1024) |> ok |> Utf8.decode)
                                        "shared evidence"
                                        "shared bytes remain readable"

                                    store.ApplyControl(
                                        limits,
                                        child,
                                        "user-selects-tools",
                                        owner,
                                        SessionControl.Bind
                                            { BindingChange.empty with
                                                tools = Some original.tools },
                                        Instant 8L
                                    )
                                    |> ok
                                    |> ignore

                                    return
                                        Expect.equal
                                            (store.Session child |> ok |> Option.get).binding.tools
                                            original.tools
                                            "user can revise the child selection within the parent's tools"
                                })

                    }
                testCaseTask "cancelling a goal revision ends its child without cancelling the parent Session"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let goal = (exact "First objective")
                                    let parent, calls = prepareWithGoal store root 1 (Some goal)
                                    let child, _ = start store calls.Head

                                    store.ApplyControl(
                                        limits,
                                        parent,
                                        "new-goal",
                                        owner,
                                        SessionControl.Goal(1L, Some(exact "New objective")),
                                        Instant 5L
                                    )
                                    |> ok
                                    |> ignore

                                    store.Transact(fun transaction ->
                                        StoreRecords.cancelCalls transaction limits parent (Instant 6L) (Some 1L))
                                    |> ok
                                    |> ignore

                                    Expect.isTrue
                                        (store.Controls child |> ok).stopped
                                        "the cancelled delegation source stops child dispatch immediately"

                                    Expect.equal
                                        (store.Controls parent |> ok).cancelPosition
                                        0L
                                        "parent conversation remains open without a global cancellation boundary"

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 7L) |> ok)
                                        1
                                        "child terminal report is committed"

                                    Expect.equal
                                        (store.Goal parent |> ok |> Option.get).revision
                                        2L
                                        "new objective survives"

                                    Expect.isTrue (store.HasUsefulInput parent |> ok) "new objective can run"

                                    return
                                        Expect.isFalse
                                            (store.PendingInputs parent
                                             |> ok
                                             |> List.exists (fun input -> input.source = InputSource.Session child))
                                            "old child cannot wake the new objective"
                                })

                    }
                testCaseTask "parent cancellation produces durable terminal reports for all children"
                <| fun () ->
                    task {
                        do!
                            temporary (fun root ->
                                task {
                                    use store = Store.openDirectory root |> ok
                                    let parent, calls = prepare store root 2
                                    let cancelled, _ = start store calls[0]
                                    let _, observation = store.StartTool(calls[1].id, Instant 3L) |> ok

                                    let brief =
                                        { definition = (exact "Complete the assigned task.")
                                          inputs = body "context"
                                          binding = calls[1].binding
                                          goal = false }

                                    let second = store.StartChild(limits, calls[1].id, brief) |> ok

                                    store.CompleteTool(
                                        limits,
                                        observation.id,
                                        CallOutcome.Returned(Some(body "pending")),
                                        Instant 4L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 5L) |> ok)
                                        0
                                        "unfinished assignments remain open"

                                    Expect.isFalse (store.Controls second |> ok).ended "ordinary child stays open"

                                    store.ApplyControl(
                                        limits,
                                        parent,
                                        "cancel",
                                        owner,
                                        SessionControl.Cancel,
                                        Instant 6L
                                    )
                                    |> ok
                                    |> ignore

                                    Expect.isTrue
                                        (store.Controls cancelled |> ok).stopped
                                        "cancel prevents further child dispatch immediately"

                                    Expect.isTrue
                                        (store.HasPendingChildReport() |> ok)
                                        "cancelled child still owes a terminal report before the scan"

                                    Expect.equal
                                        (store.AdvanceChildren(limits, Instant 7L) |> ok)
                                        2
                                        "both cancellation reports commit"

                                    return
                                        Expect.isFalse
                                            (store.PendingInputs parent
                                             |> ok
                                             |> List.exists (fun input -> input.kind = InputKind.Observation))
                                            "cancelled reports cannot wake the parent"
                                })

                    } ] ]
