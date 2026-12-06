module internal Galatea.Agent.HostDelegationTests

open System
open System.Collections.Concurrent
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

module J = JsonOutput

let rootBudgetTests =
    [
        for budgetedAtStart, setWhileRunning, expected in [ true, false, 120L; false, false, 240L; false, true, 120L ] do
            let title =
                if budgetedAtStart then
                    "an exhausted root budget stops a waiting child before its provider call"
                elif setWhileRunning then
                    "setting a root budget fences subsequent child provider admissions"
                else
                    "unbudgeted siblings reach the provider concurrently"

            testCaseTask title
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f (settings PermissionMode.Ask)

                    let setBudget () = f.host.SetBudget(root.id, Some 100L)

                    if budgetedAtStart then
                        setBudget ()

                    let first = childOf f root
                    let second = childOf f root

                    let entered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let alsoEntered =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let reply =
                        { turn "finished" [] with
                            usage = { Usage.zero with input = 120L }
                        }

                    f.model.ReplyAsync(fun _ token ->
                        task {
                            entered.SetResult()
                            do! f.release.Task.WaitAsync token
                            return reply
                        })

                    f.model.ReplyAsync(fun _ _ ->
                        alsoEntered.SetResult()
                        Task.FromResult reply)

                    send f first.id "first"
                    do! entered.Task.WaitAsync within

                    if setWhileRunning then
                        setBudget ()

                    send f second.id "second"

                    try
                        if expected = 240L then
                            do! alsoEntered.Task.WaitAsync within
                        else
                            do! eventually (fun () -> (f.store.Head second.id).IsSome) "the sibling attached input"
                    finally
                        f.release.TrySetResult() |> ignore

                    do! settle f
                    Expect.equal (Usage.spent (f.store.Session root.id).Value.spent) expected "root accounting"

                    let childRequests =
                        f.model.Requests
                        |> List.filter (fun request ->
                            request.messages
                            |> List.exists (fun message -> message.session = first.id || message.session = second.id))

                    Expect.hasLength childRequests (if expected = 120L then 1 else 2) "child provider admissions"

                    if expected = 120L then
                        match (f.store.Head second.id).Value.body with
                        | MessageBody.Notice reason ->
                            Expect.stringContains reason "budget is spent" "the sibling stops visibly"
                        | other -> failtestf "expected a budget notice, got %O" other
                }

        testCaseTask "a timed out classifier holds the root budget until its physical usage is recorded"
        <| fun () ->
            task {
                let started =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                let physical =
                    TaskCompletionSource<Result<Verdict * Usage, string>>(
                        TaskCreationOptions.RunContinuationsAsynchronously
                    )

                use f =
                    fixture (fun config ->
                        { config with
                            classifier =
                                Some(fun _ _ ->
                                    started.TrySetResult() |> ignore
                                    physical.Task)
                            classifierTimeout = TimeSpan.FromMilliseconds 100.
                        })

                let root = createdIn f (settings PermissionMode.Auto)
                f.host.SetBudget(root.id, Some 200L)
                let child = childOf f root
                f.model.Reply(fun _ -> turn "" [ call "guarded" "run" "make" ])
                send f root.id "build"

                try
                    do! started.Task.WaitAsync within

                    do!
                        eventually
                            (fun () ->
                                f.store.Tasks root.id
                                |> List.exists (fun task -> TaskState.isWaiting task.state))
                            "the logical classifier timeout opens human approval"

                    send f child.id "next charge"
                    do! eventually (fun () -> (f.store.Head child.id).IsSome) "the child attached its input"
                    Expect.hasLength f.model.Requests 1 "the classifier still owns the root admission"
                finally
                    physical.TrySetResult(Ok(Verdict.Allow, { Usage.zero with input = 120L }))
                    |> ignore

                do! settle f
                Expect.hasLength f.model.Requests 1 "late physical usage exhausted the root before the child could call"
                Expect.equal (Usage.spent (f.store.Session root.id).Value.spent) 230L "late usage is recorded once"

                Expect.isTrue
                    ((f.store.Tasks root.id)
                     |> List.exists (fun task -> TaskState.isWaiting task.state))
                    "late verdict leaves the human prompt in place"
            }
    ]

let todoTests =
    let selected mode =
        let baseSettings = settings mode

        { baseSettings with
            tools = Set.add "todo" baseSettings.tools
        }

    let item title status : TodoItem = { title = title; status = status }

    let arguments (items: TodoItem list) =
        items
        |> List.map (fun item -> item.title, TodoStatus.key item.status)
        |> JsonOutput.todoArguments

    let active (f: Fixture) session =
        (f.store.ObserveActive(session).Value |> fst).todos

    let waitSteps (f: Fixture) =
        task {
            let! idle = f.host.WhenStepsIdle within
            Expect.isTrue idle "all current inline steps settled"
        }

    [
        testCase "tool input enforces exact keys, title bytes, statuses and array size"
        <| fun () ->
            let title = String('界', 66) + "ab"
            let items = [ for _ in 1..12 -> item title TodoStatus.InProgress ]

            for valid in [ []; items ] do
                Expect.equal
                    (HostBuiltIns.todo (arguments valid))
                    (Outcome.Returned [ Part.TodoList valid ])
                    "valid list is preserved in order"

            for invalid in
                [
                    arguments (item "13" TodoStatus.Done :: items)
                    for title in [ String('界', 67); "  "; "a\nb"; "a\rb"; "\tname"; "x\u0000"; "x\u2028" ] do
                        arguments [ item title TodoStatus.Pending ]
                    """{"items":[],"items":[]}"""
                    """{"items":[],"extra":true}"""
                    """{"items":[{"title":"a","title":"b","status":"done"}]}"""
                    """{"items":[{"title":"a","title":"b"}]}"""
                    """{"items":[{"title":"a","status":"done","extra":true}]}"""
                    """{"items":[{"title":"a","status":"unknown"}]}"""
                    """{"items":[{"title":"a","status":true}]}"""
                    """{"items":null}"""
                    """{"items":[null]}"""
                    """{"\uD800":[]}"""
                    """{"\uDC00":[]}"""
                    """{"items":[{"\uD800":"x","status":"done"}]}"""
                    """{"items":[{"title":"\uD800","status":"done"}]}"""
                    "[]"
                ] do
                match HostBuiltIns.todo invalid with
                | Outcome.Failed _ -> ()
                | other -> failtestf "Invalid todo returned %O for %s." other invalid

        for mode in
            [
                PermissionMode.Auto
                PermissionMode.Ask
                PermissionMode.Plan
                PermissionMode.Bypass
            ] do
            testCaseTask $"todo is inline and allowed by default in {mode}"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f (selected mode)
                    let list = [ item "One" TodoStatus.InProgress; item "Two" TodoStatus.Pending ]

                    f.model.Reply(fun request ->
                        Expect.exists request.tools (fun tool -> tool.name = "todo") "tool is offered"
                        turn "" [ call "set" "todo" (arguments list) ])

                    f.model.Reply(fun _ -> turn "finished" [])
                    send f s.id "start"
                    do! settle f
                    Expect.equal (active f s.id) (Some list) "the list was committed"

                    Expect.isTrue
                        (hasResult
                            "set"
                            ((=) (TaskReply.Finished(Outcome.Returned [ Part.TodoList list ])))
                            (f.Bodies s.id))
                        "result is inline"

                    let task = f.store.Tasks s.id |> List.exactlyOne

                    Expect.equal
                        task.state
                        (TaskState.Done(Outcome.Returned [ Part.Text "Todo list updated." ]))
                        "the task stores its confirmation"

                    Expect.isEmpty (notifications (f.Bodies s.id)) "no background report"
                }

            testCaseTask $"todo honors explicit ask and deny rules in {mode}"
            <| fun () ->
                task {
                    let rule = { tool = "todo"; pattern = None }

                    let mutable rules =
                        { Permissions.empty with
                            ask = [ rule ]
                        }

                    use f = fixture (fun config -> { config with rules = fun () -> rules })
                    let s = createdIn f (selected mode)
                    let list = [ item "Approved" TodoStatus.Done ]
                    f.model.Reply(fun _ -> turn "" [ call "review" "todo" (arguments list) ])
                    send f s.id "review"
                    do! waitSteps f
                    let pending = f.store.Tasks s.id |> List.exactlyOne

                    Expect.equal
                        pending.state
                        ((TaskState.Active(ActiveTaskState.WaitingForPermission(Some "/work"))))
                        "explicit ask parks the task"

                    Expect.isNone (active f s.id) "list stays empty until approval"
                    f.model.Reply(fun _ -> turn "finished" [])
                    Expect.isOk (f.host.Answer(pending.id, true)) "approve"
                    do! settle f
                    Expect.equal (active f s.id) (Some list) "approved update committed"
                    rules <- { rules with deny = [ rule ] }
                    f.model.Reply(fun _ -> turn "" [ call "deny" "todo" (arguments []) ])
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f s.id "try again"
                    do! settle f

                    let denied =
                        function
                        | TaskReply.Finished(Outcome.Denied _) -> true
                        | _ -> false

                    Expect.isTrue (hasResult "deny" denied (f.Bodies s.id)) "deny takes precedence"
                    Expect.equal (active f s.id) (Some list) "denied clear leaves the checklist intact"
                }

        testCaseTask "approving todo with a malformed property name settles the turn with a failed result"
        <| fun () ->
            task {
                let rules =
                    { Permissions.empty with
                        ask = [ { tool = "todo"; pattern = None } ]
                    }

                use f = fixture (fun config -> { config with rules = fun () -> rules })
                let s = createdIn f (selected PermissionMode.Ask)
                let callId = "malformed"
                f.model.Reply(fun _ -> turn "" [ call callId "todo" """{"\uD800":[]}""" ])
                send f s.id "review"
                do! waitSteps f

                let pending = f.store.Tasks s.id |> List.exactlyOne

                Expect.equal
                    pending.state
                    ((TaskState.Active(ActiveTaskState.WaitingForPermission(Some "/work"))))
                    "explicit ask parks the task"

                f.model.Reply(fun _ -> turn "finished" [])
                Expect.isOk (f.host.Answer(pending.id, true)) "approve"
                do! settle f

                let finished = f.store.Tasks s.id |> List.exactlyOne

                match finished.state with
                | TaskState.Done(Outcome.Failed reason) ->
                    let reply = TaskReply.Finished(Outcome.Failed reason)
                    Expect.isTrue (hasResult callId ((=) reply) (f.Bodies s.id)) "the failed result is attached"
                | state -> failtestf "Expected a failed todo task, got %O" state

                Expect.equal (f.host.State s.id) (Some SessionState.Idle) "the turn is no longer suspended"
                Expect.isNone (active f s.id) "the checklist was not changed"
            }

        testCaseTask "todo commits inline with a full leaf pool and rejects mixed invalid lists atomically"
        <| fun () ->
            task {
                let poolFull =
                    TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                use f =
                    fixture (fun config ->
                        let busy =
                            tool "probe" ToolKind.Read TimeSpan.Zero (fun _ cancellation ->
                                task {
                                    poolFull.SetResult()
                                    do! Task.Delay(Timeout.Infinite, cancellation)
                                    return Outcome.Cancelled
                                })

                        { config with
                            maxTasks = 1
                            toolSnapshot =
                                fun () ->
                                    { config.toolSnapshot () with
                                        adapters = [ busy ]
                                    }
                        })

                let s = createdIn f (selected PermissionMode.Ask)
                let list = [ item "Keep" TodoStatus.InProgress ]
                f.model.Reply(fun _ -> turn "" [ call "leaf" "probe" "{}" ])
                f.model.Reply(fun _ -> turn "slot held" [])
                send f s.id "hold slot"
                do! poolFull.Task.WaitAsync within
                do! waitSteps f
                f.model.Reply(fun _ -> turn "" [ call "set" "todo" (arguments list) ])

                f.model.Reply(fun _ ->
                    turn
                        ""
                        [
                            call
                                "invalid"
                                "todo"
                                """{"items":[{"title":"A","status":"done"},{"title":" ","status":"pending"}]}"""
                        ])

                f.model.Reply(fun _ -> turn "finished" [])
                send f s.id "track it"
                do! waitSteps f
                Expect.equal (active f s.id) (Some list) "the invalid list leaves the previous one intact"

                let invalid =
                    function
                    | TaskReply.Finished(Outcome.Failed _) -> true
                    | _ -> false

                Expect.isTrue (hasResult "invalid" invalid (f.Bodies s.id)) "invalid result is completed inline"

                Expect.equal
                    (f.store.Tasks s.id |> List.find (fun task -> task.callId = "leaf")).state
                    (TaskState.Active ActiveTaskState.Running)
                    "slot still occupied"

                Expect.equal f.model.Requests.Length 5 "the model continued without releasing a slot"
            }

        testCaseTask "todo keeps the exact prefix across updates and survives repeated full compactions"
        <| fun () ->
            task {
                let mutable instructions = "original instructions"

                use f =
                    fixture (fun config ->
                        { config with
                            instructions = fun _ -> instructions
                        })

                let s = createdIn f (selected PermissionMode.Ask)
                let list = [ item "First" TodoStatus.Done; item "Second" TodoStatus.InProgress ]

                let compact () =
                    task {
                        f.model.Reply(fun _ -> turn "continuation" [])
                        Expect.isOk (f.host.Compact s.id) "compaction starts"
                        do! settle f

                        match (f.store.Path s.id).Head.body with
                        | MessageBody.Summary value -> return value
                        | other -> return failtestf "Expected a Summary, got %O." other
                    }

                f.model.Reply(fun _ -> turn "initial response" [])
                send f s.id "start"
                do! settle f
                let! before = compact ()
                Expect.isFalse (before.Contains "Current todo list") "an unused checklist is omitted"

                f.model.Reply(fun _ -> turn "" [ call "first" "todo" (arguments [ item "First" TodoStatus.Pending ]) ])

                f.model.Reply(fun _ ->
                    instructions <- "later workspace instructions"
                    turn "" [ call "second" "todo" (arguments list) ])

                f.model.Reply(fun _ -> turn "updated" [])
                send f s.id "track it"
                do! settle f

                for request in List.skip 2 f.model.Requests do
                    Expect.equal
                        request.instructions
                        "original instructions"
                        "updates keep the frozen prefix byte for byte"

                let! first = compact ()
                let! second = compact ()

                let json =
                    """[{"status":"done","title":"First"},{"status":"in_progress","title":"Second"}]"""

                for summary in [ first; second ] do
                    Expect.stringContains
                        summary
                        ("Current todo list:\n" + json)
                        "deterministic JSON in the continuation"

                Expect.equal (active f s.id) (Some list) "compaction leaves the active checklist unchanged"

                f.model.Reply(fun _ -> turn "" [ call "clear" "todo" (arguments []) ])
                f.model.Reply(fun _ -> turn "cleared" [])
                send f s.id "clear it"
                do! settle f
                let! cleared = compact ()
                Expect.stringContains cleared "Current todo list:\n[]" "a clear is retained explicitly"
                Expect.equal (active f s.id) (Some []) "explicit clear remains available internally"
            }

        testCaseTask "child todo starts empty and respects both tool intersections"
        <| fun () ->
            task {
                for parentOffers, delegateOffers in [ true, true; false, true; true, false ] do
                    use f = fixture id

                    let root =
                        createdIn
                            f
                            (if parentOffers then
                                 selected PermissionMode.Ask
                             else
                                 settings PermissionMode.Ask)

                    let parentItems = [ item "Parent" TodoStatus.InProgress ]

                    if parentOffers then
                        f.model.Reply(fun _ -> turn "" [ call "parent" "todo" (arguments parentItems) ])
                        f.model.Reply(fun _ -> turn "parent ready" [])
                        send f root.id "parent list"
                        do! settle f

                    let childItems = [ item "Child" TodoStatus.Done ]
                    let expected = parentOffers && delegateOffers
                    let tools = if delegateOffers then [ "todo" ] else [ "probe" ]

                    f.model.Reply(fun _ ->
                        turn
                            ""
                            [
                                call
                                    "delegate"
                                    "agent_spawn"
                                    (J.objectText [ "prompt", J.text "delegated"; "tools", J.items J.text tools ])
                            ])

                    let reply (request: ModelRequest) =
                        match request.messages.Head.body, (List.last request.messages).body with
                        | MessageBody.Input(Source.Peer(PeerOrigin.Session _), _),
                          MessageBody.Input(Source.Peer(PeerOrigin.Session _), _) ->
                            let child = f.store.DirectChildren root.id |> List.exactlyOne
                            Expect.isNone (active f child.id) "child does not inherit the parent's checklist"

                            Expect.equal
                                (request.tools |> List.exists (fun tool -> tool.name = "todo"))
                                expected
                                "offered tools respect both intersections"

                            turn "" [ call "child" "todo" (arguments childItems) ]
                        | _ -> turn "finished" []

                    for _ in 1..4 do
                        f.model.Reply reply

                    send f root.id "delegate"
                    do! settle f
                    let child = f.store.DirectChildren root.id |> List.exactlyOne

                    Expect.equal
                        (active f child.id)
                        (if expected then Some childItems else None)
                        "child owns only its own permitted update"

                    Expect.equal
                        (active f root.id)
                        (if parentOffers then Some parentItems else None)
                        "child cannot update the parent"
            }
    ]

let delegationPolicyTests =
    testList
        "delegation policy/unit"
        [
            testCase "agent_spawn distinguishes inherited, cleared and explicit reasoning effort"
            <| fun () ->
                use f = fixture id

                let parent =
                    { settings PermissionMode.Bypass with
                        effort = Some "high"
                    }

                let parse = HostTools.agentArguments parent

                for arguments, expected in
                    [
                        """{"prompt":"go"}""", Some "high"
                        """{"prompt":"go","reasoning_effort":null}""", None
                        """{"prompt":"go","reasoning_effort":"low"}""", Some "low"
                    ] do
                    let child =
                        parse arguments
                        |> Result.bind f.config.resolveSpawn
                        |> Result.defaultWith failtest

                    Expect.equal child.effort expected arguments

                for value in [ "\"\""; "\" \""; "\"x\\u0000y\""; "1"; "true"; "{}"; "[]" ] do
                    Expect.isError (parse ($"""{{"prompt":"go","reasoning_effort":%s{value}}}""")) value

            testCase "default model binding applies provider, model and three-state effort"
            <| fun () ->
                use f = fixture id

                let current =
                    { settings PermissionMode.Bypass with
                        providerProfile = Some "original"
                        effort = Some "high"
                    }

                let resolve provider model effort =
                    f.config.resolveBindModel
                        current
                        {
                            provider = provider
                            model = model
                            effort = effort
                        }

                Expect.equal (resolve None None None) (Ok current) "omitted fields preserve the settings"

                Expect.equal
                    (resolve (Some "other") (Some "new-model") (Some None))
                    (Ok
                        { current with
                            providerProfile = Some "other"
                            model = "new-model"
                            effort = None
                        })
                    "explicit provider and model replace the originals while null clears effort"

                Expect.equal
                    (resolve None None (Some(Some "low")))
                    (Ok { current with effort = Some "low" })
                    "an explicit tier replaces the previous effort"

            testCaseTask "child web fetch follows tool intersections and URL permissions"
            <| fun () ->
                task {
                    let url = "https://example.com/result"

                    let web =
                        { tool "web_fetch" ToolKind.Read (TimeSpan.FromSeconds 5.) (fun _ _ -> returned "page body") with
                            target = fun _ _ -> Ok(Target.Url url)
                        }

                    let rule =
                        {
                            tool = "web_fetch"
                            pattern = Some url
                        }

                    let allowed = Outcome.Returned [ Part.Text "page body" ]
                    let unselected = Outcome.Denied "This tool is not selected for the Session."

                    for writable in [ false; true ] do
                        for parentSelects, filter, mode, rules, expected in
                            [
                                true, None, PermissionMode.Ask, Permissions.empty, allowed
                                true,
                                Some [ "web_fetch" ],
                                PermissionMode.Ask,
                                { Permissions.empty with
                                    allow = [ rule ]
                                },
                                allowed
                                true, None, PermissionMode.Auto, Permissions.empty, allowed
                                true,
                                None,
                                PermissionMode.Ask,
                                { Permissions.empty with
                                    deny = [ rule ]
                                },
                                Outcome.Denied "A deny rule blocks web_fetch."
                                false, Some [ "web_fetch" ], PermissionMode.Ask, Permissions.empty, unselected
                                true, Some [ "probe" ], PermissionMode.Ask, Permissions.empty, unselected
                            ] do
                            let classified = ConcurrentQueue<Target>()

                            use f =
                                fixtureWithStore (fun store config ->
                                    { config with
                                        worktrees.acquire =
                                            fun id dir lease ct -> acquireWorktree store id dir (Some lease) ct
                                        toolSnapshot =
                                            fun () ->
                                                { config.toolSnapshot () with
                                                    adapters = [ web ]
                                                }
                                        rules = fun () -> rules
                                        classifier =
                                            Some(fun request _ ->
                                                classified.Enqueue request.subject.target
                                                Task.FromResult(Ok(Verdict.Allow, Usage.zero)))
                                    })

                            let parentSettings = settings mode

                            let root =
                                createdIn
                                    f
                                    (if parentSelects then
                                         { parentSettings with
                                             tools = parentSettings.tools.Add "web_fetch"
                                         }
                                     else
                                         parentSettings)

                            let parameters =
                                [
                                    yield "prompt", J.text "fetch page"
                                    if writable then
                                        yield "workspace", J.text "worktree"
                                    for names in Option.toList filter do
                                        yield "tools", J.items J.text names
                                ]
                                |> J.objectText

                            f.model.Reply(fun _ -> turn "" [ call "spawn" "agent_spawn" parameters ])

                            let isFetchRequest (request: ModelRequest) =
                                match (List.last request.messages).body with
                                | MessageBody.Input(Source.Peer(PeerOrigin.Session _), [ Part.Text "fetch page" ]) ->
                                    true
                                | _ -> false

                            for _ in 1..5 do
                                f.model.Reply(fun request ->
                                    if isFetchRequest request then
                                        turn "" [ call "fetch" "web_fetch" (J.objectText [ "url", J.text url ]) ]
                                    else
                                        turn "finished" [])

                            send f root.id "delegate"

                            let requiresApproval =
                                expected = allowed && mode = PermissionMode.Ask && rules.allow.IsEmpty

                            if requiresApproval then
                                do!
                                    eventually
                                        (fun () ->
                                            f.events
                                            |> Seq.exists (function
                                                | Event.PermissionRequested _ -> true
                                                | _ -> false))
                                        "the child requested approval"
                            else
                                do! settle f

                            let child = f.store.DirectChildren root.id |> List.exactlyOne
                            let request = f.model.Requests |> List.find isFetchRequest

                            Expect.equal
                                (Workspace.isWritable child.settings.workspace)
                                writable
                                "the intended child scope is used"

                            for name in [ "agent_spawn"; "agent_send"; "agent_manage" ] do
                                Expect.isFalse (child.settings.tools.Contains name) "new children omit delegation tools"

                            for selected in
                                [
                                    child.settings.tools.Contains "web_fetch"
                                    request.tools |> List.exists (fun spec -> spec.name = "web_fetch")
                                ] do
                                Expect.equal selected (expected <> unselected) "both tool intersections apply"

                            let fetch = f.store.Tasks child.id |> List.exactlyOne

                            let prompts =
                                f.events
                                |> Seq.choose (function
                                    | Event.PermissionRequested prompt -> Some prompt.id
                                    | _ -> None)
                                |> List.ofSeq

                            if requiresApproval then
                                Expect.equal
                                    fetch.state
                                    ((TaskState.Active(ActiveTaskState.WaitingForPermission child.settings.directory)))
                                    "the child fetch is parked"

                                Expect.equal prompts [ fetch.id ] "the child approval reaches the host client"
                                Expect.isOk (f.host.Answer(fetch.id, true)) "the child fetch can be approved"
                                do! settle f
                            else
                                Expect.isEmpty prompts "the call settles without a prompt"

                            let reviewed =
                                if mode = PermissionMode.Auto then
                                    [ Target.Url url ]
                                else
                                    []

                            Expect.equal (List.ofSeq classified) reviewed "Auto reviews the child URL"

                            Expect.equal
                                (f.store.Task fetch.id).Value.state
                                (TaskState.Done expected)
                                "the permission outcome is returned"
                }

            testCaseTask "children cannot select or call private delegation tools"
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f (settings PermissionMode.Bypass)
                    let child = childOf f root

                    let calls =
                        [
                            call "spawn" "agent_spawn" """{"prompt":"work"}"""
                            call "manage" "agent_manage" """{"session":"unused","action":"close"}"""
                            call "send" "agent_send" """{"session":"unused","message":"work"}"""
                        ]

                    f.model.Reply(fun _ -> turn "" calls)
                    f.model.Reply(fun _ -> turn "finished" [])
                    send f child.id "delegate"
                    do! settle f

                    for attempt in calls do
                        Expect.contains (f.host.UnavailableBuiltInTools(child)) attempt.name "unavailable to a child"

                        Expect.isFalse (child.settings.tools.Contains attempt.name) "child settings exclude delegation"

                        Expect.isFalse
                            (f.model.Requests.Head.tools
                             |> List.exists (fun spec -> spec.name = attempt.name))
                            "the model cannot see the tool"

                        let record =
                            f.store.Tasks child.id |> List.find (fun record -> record.callId = attempt.id)

                        Expect.equal
                            record.state
                            (TaskState.Done(Outcome.Denied "Only a Root Session can delegate to children."))
                            "a direct call is denied to a child"

                    Expect.isEmpty (f.store.DirectChildren child.id) "no grandchild was created"
                }
        ]
