module internal Galatea.Agent.HostCompactionTests

open Galatea.Core
open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let private messageText (MessageId id) = id

let private limits window reservedOutput : ContextLimits =
    {
        window = window
        reservedOutput = reservedOutput
        maxInput = None
    }

let private withWindow window (config: HostConfig) settings =
    { config.contextLimits settings with
        window = window
    }

let compactionTests =
    [
        testCase "request preview reads the cold prefix, attached branch and queue without changing the next request"
        <| fun () ->
            let mutable prefix = "first"

            use f =
                fixture (fun config ->
                    { config with
                        instructions = fun _ -> prefix
                        contextLimits = withWindow 12L config
                    })

            let s = createdIn f askSettings
            let now = DateTimeOffset.UtcNow
            let append body = f.store.Append(s.id, body, now).message
            let abandoned = append (MessageBody.Assistant(turn "abandoned" []))
            f.store.MoveHead(s.id, None) |> ignore
            let prior = append (MessageBody.Assistant(turn "prior" []))

            append (
                MessageBody.Result("archived", TaskReply.Finished(Outcome.Returned [ Part.Text(String('x', 500_000)) ]))
            )
            |> ignore

            let boundary = append (MessageBody.Summary "boundary")
            let last = append (MessageBody.Assistant(turn "after summary" []))

            let queued =
                f.store.Queue(s.id, MessageBody.Input(Source.User, [ Part.Text "later" ]), now)
                |> Result.defaultWith failtest

            let before = f.store.PreviewInputs s.id
            let inspect () = f.host.PreviewRequest(s.id).Value
            let first = inspect ()
            Expect.isFalse first.frozen "prefix starts cold"
            Expect.equal first.request.instructions "first" "cold instructions rendered"
            Expect.equal first.session.head (Some last.id) "head before queued input"
            Expect.equal first.summaryBoundary (Some boundary.id) "effective path boundary"
            Expect.equal (first.request.messages |> List.map _.id) [ boundary.id; last.id ] "effective suffix only"
            Expect.equal (first.queuedInputs |> List.map _.id) [ queued.message.id ] "queue kept separate"

            Expect.equal
                (List.map _.messageId first.cacheTurns)
                [ prior.id; last.id ]
                "audit crosses summary and excludes abandoned turns"

            Expect.isFalse
                (first.cacheTurns |> List.exists (fun t -> t.messageId = abandoned.id))
                "abandoned usage excluded"

            Expect.equal first.cacheTurns[1].comparison CacheComparison.Summary "reset recorded"

            Expect.equal
                first.cacheSummary.totalUsage
                (Usage.add (turn "" []).usage (turn "" []).usage)
                "projected usage"

            prefix <- "second"
            let second = inspect ()
            Expect.isFalse second.frozen "read did not freeze"
            Expect.equal second.request.instructions "second" "subsequent cold render observes changes"

            Expect.isTrue (second.estimatedInput >= second.limits.usableInput) "compaction would be needed"

            Expect.equal second.cutoff None "read did not pin a cutoff"
            Expect.isFalse second.anchored "stored usage does not install a live anchor"

            Expect.equal
                (f.host.ContextBreakdown(s.id).Value.cacheAudit)
                second.cacheSummary
                "same branch diagnostics in context"

            Expect.equal (f.store.PreviewInputs s.id) before "head and queued input stayed intact"
            Expect.isEmpty f.model.Requests "no model call"

        testCase "context tool groups use structured origins independently of display labels"
        <| fun () ->
            let remote =
                { tool "remote" ToolEffect.HostOrExternal TimeSpan.Zero (fun _ _ -> returned "remote") with
                    source = ToolSource.External("fixture", "Remote tools")
                }

            let local =
                { tool "local" ToolEffect.ReadOnly TimeSpan.Zero (fun _ _ -> returned "local") with
                    source = ToolSource.Local "MCP (misleading label)"
                }

            use f =
                fixture (fun config ->
                    { config with
                        toolSnapshot = fun () -> ToolSnapshot.defaults [ remote; local ]
                    })

            let session =
                createdIn
                    f
                    { askSettings with
                        tools = Set.ofList [ "remote"; "local" ]
                    }

            let report = f.host.ContextBreakdown(session.id).Value

            let remoteOnly =
                f.host.PreviewRequest(session.id).Value
                |> fun preview ->
                    { preview with
                        request =
                            { preview.request with
                                tools = [ remote.spec ]
                            }
                    }
                |> Context.breakdown (fun name -> if name = "remote" then Some "fixture" else None)

            Expect.equal report.mcpToolsTokens remoteOnly.mcpToolsTokens "only the structured external group is counted"
            Expect.isGreaterThan report.mcpToolsTokens 0L "custom display labels retain external accounting"

        testCaseTask "microcompaction pins the cutoff across turns without changing retained results"
        <| fun () ->
            task {
                let mutable window = 1_000L

                use f =
                    fixture (fun c ->
                        { c with
                            contextLimits = fun _ -> limits window 100L
                        })

                let s = createdIn f { askSettings with tools = Set.empty }

                let old, recent, head = seedCompaction f s.id 1_200
                expectObservation f s.id "before the microcompaction view is pinned" |> ignore

                f.model.Reply(fun _ -> turn "microscopic" [])
                send f s.id "continue"
                do! settle f

                expectObservation f s.id "the pinned view adjusts costs already in the cache"
                |> ignore

                let first = List.exactlyOne f.model.Requests
                let (MessageId oldId) = old.id

                expectNoArchive f s.id

                let tombstone =
                    $"[Result cleared. session_query SQL: SELECT body FROM messages WHERE id='%s{oldId}']"

                let cleared =
                    { old with
                        body = MessageBody.Result("first", TaskReply.Finished(Outcome.Returned [ Part.Text tombstone ]))
                    }

                Expect.equal first.messages[2] cleared "the result keeps the original message and call identity"
                Expect.equal first.messages[4] recent "recent result stays verbatim"

                let stored =
                    (f.store.Log s.id
                     |> List.filter (fun stored -> not stored.queued)
                     |> List.map (fun stored -> stored.message.id, stored.message)
                     |> Map.ofList)

                Expect.equal stored[old.id] old "the original SQLite result stays available"

                f.model.Reply(fun _ -> turn "second answer" [])
                send f s.id "what next?"
                do! settle f
                expectObservation f s.id "the pinned view persists across an append" |> ignore

                let second = List.last f.model.Requests
                Expect.equal f.model.Requests.Length 2 "both turns reach the model without a summary"

                Expect.equal
                    { second with
                        messages = List.take first.messages.Length second.messages
                    }
                    first
                    "the request prefix is identical"

                expectNoArchive f s.id
                let preview = f.host.PreviewRequest(s.id).Value
                Expect.isTrue preview.frozen "running the step froze the prefix"
                Expect.equal preview.cutoff (Some old.id) "inspection uses the pinned cutoff"
                Expect.equal preview.cleared (Set.singleton old.id) "cleared result reported by identity"
                Expect.equal preview.request.messages[2] cleared "preview matches effective model content"

                let laterStored =
                    (f.store.Log s.id
                     |> List.filter (fun stored -> not stored.queued)
                     |> List.map (fun stored -> stored.message.id, stored.message)
                     |> Map.ofList)

                Expect.equal laterStored[old.id] old "later requests still preserve the SQLite result"

                let rawSecond =
                    second.messages
                    |> List.map (fun message -> if message.id = old.id then old else message)

                Expect.equal
                    (Context.selectMicrocompaction (fun _ -> None) None rawSecond
                     |> Option.map _.cutoff)
                    (Some recent.id)
                    "a sliding cutoff would move"

                window <- 100_000L
                f.model.Reply(fun _ -> turn "private response" [])
                let! answer = f.host.SideQuestion(s.id, "why this result?", CancellationToken.None)
                Expect.equal answer (Ok "private response") "side turn completes"
                let side = List.last f.model.Requests

                Expect.equal
                    { side with
                        messages = side.messages |> List.take preview.request.messages.Length
                    }
                    preview.request
                    "pinned replay preserved"

                let afterSide = f.host.PreviewRequest(s.id).Value

                Expect.equal
                    (afterSide.cutoff, afterSide.frozen, afterSide.request)
                    (preview.cutoff, true, preview.request)
                    "view stays pinned"

                Expect.isOk (f.host.Bind(s.id, fun settings -> Ok { settings with model = "other" })) "rebind model"
                Expect.isTrue (f.host.SyncTools(s.id, Set.add "probe")) "sync tools"
                Expect.equal (f.host.ContextBreakdown(s.id).Value.microcompactedResults) 1 "the cutoff stays pinned"

                expectObservation f s.id "same-head tool changes retain the pinned view"
                |> ignore

                f.model.Reply(fun _ -> turn "print" [])

                f.host.SendWhenIdle(
                    s.id,
                    Source.User,
                    [ Part.Text "print" ],
                    {
                        id = "print"
                        digest = "print"
                        nonInteractive = true
                    },
                    None,
                    None
                )
                |> Result.defaultWith failtest
                |> ignore

                do! settle f
                Expect.equal (List.last f.model.Requests).messages[2] cleared "print sees the pinned result"
                Expect.equal (f.host.PreviewRequest s.id).Value.cutoff (Some old.id) "print preserves the pin"

                let reader =
                    createdIn
                        f
                        { askSettings with
                            workspace = Workspace.Dir("/reader", WorkspaceAccess.ReadWrite)
                        }

                let! results =
                    historyCalls f reader.id [ sqlCall $"SELECT body FROM messages WHERE id='%s{oldId}'" ]

                let rows = results |> List.exactlyOne |> historyText |> historyRows

                Expect.equal
                    (rows[0].[0].GetString() |> nonNull |> StoreJson.decodeBody)
                    old.body
                    "cleared result SQL returns the original body"

                Expect.isFalse
                    (Directory.Exists(Path.Combine(f.store.SessionDirectory reader.id, "results")))
                    "large history pages produce no saved conversation files"

                expectNoArchive f s.id
                let! rewound = f.host.Rewind(s.id, Some head.id)
                Expect.equal rewound (Ok()) "rewind keeps the original tool results"
                expectObservation f s.id "rewind restores full result costs" |> ignore
                f.model.Reply(fun _ -> turn "after rewind" [])
                send f s.id "branch"
                do! settle f

                let request = List.last f.model.Requests
                Expect.equal request.messages[2] old "the pinned view is cleared by rewind"
            }

        testCaseTask "print tools invalidate provider anchors without replacing frozen interactive instructions"
        <| fun () ->
            task {
                let mutable workspace = "original"

                let instructions (key: InstructionKey) =
                    workspace
                    + (if key.offeredTools.Contains "ask_user" then
                           " interactive"
                       else
                           " print")

                use f = fixture (fun c -> { c with instructions = instructions })
                let session = createdIn f askSettings

                let preview () =
                    (f.host.PreviewRequest session.id).Value

                let answer () =
                    { turn "reply" [] with
                        usage = { Usage.zero with input = 10000L }
                    }

                f.model.Reply(fun _ -> answer ())
                send f session.id "first"
                do! settle f
                Expect.isTrue (preview ()).anchored "interactive usage trusted"

                workspace <- "changed"
                let mutable anchoredDuringPrint = true

                f.model.Reply(fun _ ->
                    anchoredDuringPrint <- (preview ()).anchored
                    workspace <- "changed again"

                    { turn "" [ call "ask" "ask_user" """{"question":"Continue?"}""" ] with
                        usage = { Usage.zero with input = 10000L }
                    })

                f.model.Reply(fun _ -> answer ())

                f.host.SendWhenIdle(
                    session.id,
                    Source.User,
                    [ Part.Text "print" ],
                    {
                        id = "print"
                        digest = "print"
                        nonInteractive = true
                    },
                    None,
                    None
                )
                |> Result.defaultWith failtest
                |> ignore

                do! settle f
                Expect.isFalse anchoredDuringPrint "print cannot use the interactive input count"
                Expect.isFalse (preview ()).anchored "interactive cannot use the print input count"
                Expect.isTrue (preview ()).frozen "the original snapshot survives"

                f.model.Reply(fun _ -> answer ())
                send f session.id "last"
                do! settle f

                Expect.equal
                    (f.model.Requests |> List.map _.instructions)
                    [
                        "original interactive"
                        "changed print"
                        "changed print"
                        "original interactive"
                    ]
                    "each turn uses its own frozen prefix"

                Expect.isTrue (preview ()).anchored "new interactive usage is trusted"
            }

        testCaseTask "rebinding or syncing tools invalidates reported input for the old prefix"
        <| fun () ->
            task {
                let mutable prefix = ""

                use f =
                    fixture (fun c ->
                        { c with
                            instructions = fun key -> prefix + defaultArg key.instructions ""
                        })

                let s = createdIn f { askSettings with tools = Set.empty }

                let report () = f.host.ContextBreakdown(s.id).Value

                let establishAnchor () =
                    task {
                        f.model.Reply(fun _ -> turn "answer" [])
                        send f s.id "question"
                        do! settle f
                        Expect.isTrue (report ()).anchoredToReported "the unpinned turn establishes trust"
                    }

                let expectStructural change =
                    let current, path = (f.store.ActivePath s.id).Value

                    let tools =
                        (f.config.toolSnapshot ()).adapters
                        |> List.map _.spec
                        |> List.filter (fun spec -> current.settings.tools.Contains spec.name)

                    let expected =
                        Context.estimateInput
                            None
                            (f.config.instructions (
                                InstructionKey.create current.settings (tools |> List.map _.name |> Set.ofList)
                            ))
                                .Length
                            tools
                            path

                    let actual = report ()
                    Expect.isFalse actual.anchoredToReported change
                    Expect.equal actual.estimatedInput expected change

                for name, change in
                    [
                        "provider",
                        fun s ->
                            { s with
                                providerProfile = Some "other"
                            }
                        "model", fun s -> { s with model = "other" }
                        "effort", fun s -> { s with effort = Some "high" }
                        "directory",
                        fun s ->
                            { s with
                                workspace = Workspace.Dir("/elsewhere", WorkspaceAccess.ReadWrite)
                            }
                        "tools", fun s -> { s with tools = Set.singleton "probe" }
                        "mode", fun s -> { s with mode = PermissionMode.Bypass }
                        "instructions",
                        fun s ->
                            { s with
                                instructions = Some "additional session instructions"
                            }
                    ] do
                    do! establishAnchor ()
                    Expect.isOk (f.host.Bind(s.id, change >> Ok)) name
                    expectStructural name

                do! establishAnchor ()
                Expect.isOk (f.host.Bind(s.id, Ok)) "same settings"
                Expect.isTrue (report ()).anchoredToReported "an unchanged binding retains trust"
                Expect.isTrue (f.host.SyncTools(s.id, Set.add "big")) "sync adds a tool"
                expectStructural "the estimate includes the new tool"

                do! establishAnchor ()
                prefix <- "refreshed instructions"
                Expect.isTrue (f.host.SyncTools(s.id, id)) "sync keeps the same tool names"
                expectStructural "the estimate includes the refreshed instructions"
            }

        for sync in [ false; true ] do
            let change = if sync then "instruction refresh" else "model rebind"

            testCaseTask ($"an in-flight turn cannot restore reported input after %s{change}")
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings

                    f.model.Reply(fun _ ->
                        if sync then
                            Expect.isTrue (f.host.SyncTools(s.id, id)) change
                        else
                            Expect.isOk
                                (f.host.Bind(s.id, fun settings -> Ok { settings with model = "other" }))
                                change

                        turn "old request" [])

                    send f s.id "question"
                    do! settle f

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Assistant(turn "old request" []))
                        "turn commits"

                    Expect.isFalse (f.host.ContextBreakdown(s.id).Value.anchoredToReported) "old usage stays untrusted"
                }

        for manual in [ false; true ] do
            let mode = if manual then "manual" else "normal"

            testCaseTask ($"restarted host admits %s{mode} compaction from the full replay and rebuilds its anchor")
            <| fun () ->
                task {
                    use f =
                        fixture (fun c ->
                            { c with
                                contextLimits = fun _ -> limits 1_000L 100L
                            })

                    let s = createdIn f { askSettings with tools = Set.empty }

                    let old, _, _ = seedCompaction f s.id 1_200

                    f.model.Reply(fun _ ->
                        { turn "small reply" [] with
                            usage = { Usage.zero with input = 10L }
                        })

                    send f s.id "continue"
                    do! settle f
                    let pinned = List.exactlyOne f.model.Requests
                    Expect.notEqual pinned.messages[2] old "first host sent a placeholder"

                    Expect.isFalse
                        (f.host.ContextBreakdown(s.id).Value.anchoredToReported)
                        "pinned usage stays untrusted"

                    let window = 300L
                    f.CloseStore()
                    use reopened = Store.Open f.directory

                    use host =
                        Host.Start(
                            reopened,
                            { f.config with
                                contextLimits = fun settings -> withWindow window f.config settings
                            }
                        )

                    let restarted = { f with host = host; store = reopened }
                    let current, path = reopened.ActivePath(s.id).Value
                    let report () = host.ContextBreakdown(s.id).Value
                    let structural = Context.estimateInput None 0 [] path
                    let prompt = HostModel.compactionPrompt f.config current Loop.compactionInstructions
                    let stale = Context.estimateInput current.head 0 [] (path @ [ prompt ])
                    Expect.isLessThan (stale + 100L) window "stale usage would admit even the manual prefix"
                    Expect.isGreaterThan structural window "full replay exceeds the window"
                    Expect.isFalse (report ()).anchoredToReported "restart has no trusted turn"
                    Expect.equal (report ()).estimatedInput structural "breakdown sees the entire tool result"

                    Expect.equal
                        (host.ObserveSession(s.id, liveInstructions = true).Value.estimatedTokens)
                        structural
                        "live estimate"

                    Expect.equal (host.ObserveSession(s.id).Value.estimatedTokens) structural "cached estimate"

                    f.model.Reply(fun _ -> turn "short summary" [])

                    if manual then
                        Expect.isOk (host.Compact s.id) "manual compaction starts"
                        do! settle restarted
                        let lean = List.exactlyOne f.model.Requests.Tail
                        Expect.equal lean.messages.Head path.Head "full history goes to the lean request"
                        Expect.equal lean.messages[2] old "lean manual request sees the original result"
                        Expect.isFalse (report ()).anchoredToReported "summary usage cannot supply an anchor"

                    f.model.Reply(fun _ -> turn "after summary" [])
                    send restarted s.id "next"
                    do! settle restarted

                    match f.model.Requests.Tail with
                    | [ summary; normal ] ->
                        Expect.equal summary.instructions Loop.compactionInstructions "first request was a lean summary"

                        match normal.messages.Head.body with
                        | MessageBody.Summary _ -> ()
                        | other -> failtestf "Expected normal replay after summary, got %O." other
                    | requests -> failtestf "Expected summary then normal request, got %d." requests.Length

                    Expect.isTrue (report ()).anchoredToReported "the new unpinned normal turn establishes trust"

                    let! rewound = host.Rewind(s.id, current.head)
                    Expect.isOk rewound "rewind onto the pre-summary history"
                    Expect.isFalse (report ()).anchoredToReported "the abandoned turn cannot anchor the rewound branch"
                    Expect.equal (report ()).estimatedInput structural "the old pinned reply is still untrusted"
                }

        testCaseTask "microcompaction falls through at eighty percent and the summary records touched files"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            contextLimits = fun _ -> limits 1_000L 100L
                        })

                let s = createdIn f { askSettings with tools = Set.empty }

                let old, _, _ = seedCompaction f s.id 2_500

                f.model.Reply(fun _ -> turn "file work" [])

                f.model.Reply(fun _ ->
                    { turn "after summary" [] with
                        usage = { Usage.zero with input = 925L }
                    })

                send f s.id "pending question"
                do! settle f

                let summarize, resumed =
                    match f.model.Requests with
                    | [ summarize; resumed ] -> summarize, resumed
                    | requests -> failtestf "Expected summary and resumed request, got %d." requests.Length

                Expect.equal summarize.instructions Loop.compactionInstructions "the model performs full compaction"
                Expect.isEmpty summarize.tools "the proactive summary offers no tools"
                let candidate = summarize.messages |> List.take (summarize.messages.Length - 1)
                let estimate = Context.estimateInput None 0 [] candidate + 100L

                Expect.isTrue
                    (estimate >= 800L && estimate < 1_000L)
                    "this candidate fits the window but misses the target"

                expectNoArchive f s.id
                Expect.notEqual candidate[2] old "the summary request has a microcompacted result"

                Expect.equal
                    (resumed.messages |> List.map _.body)
                    [
                        summaryWithHistory
                            "file work\n\nRecently referenced files:\n- second.fs\n- first.fs\n\nNewest completed exchange:\nUser: Inspect files\nAssistant: first observation\nAssistant: latest observation"
                        MessageBody.Input(Source.User, [ Part.Text "pending question" ])
                    ]
                    "the summary preserves file recency and keeps the pending question"

                let stored =
                    (f.store.Log s.id
                     |> List.filter (fun stored -> not stored.queued)
                     |> List.map (fun stored -> stored.message.id, stored.message)
                     |> Map.ofList)

                Expect.equal stored[old.id] old "full compaction keeps original tool results in history"

                expectObservation f s.id "persistent compaction and the resumed turn replace cached costs"
                |> ignore

                Expect.isGreaterThan
                    (f.host.ContextBreakdown s.id).Value.estimatedInput
                    925L
                    "the cleared cutoff restores provider-anchored estimation"
            }

        testCaseTask "instructions freeze per Session and refresh after summary, rewind, or workdir bind"
        <| fun () ->
            task {
                let mutable prefix = "original"
                let mutable reads = 0

                use f =
                    fixture (fun c ->
                        { c with
                            instructions =
                                fun current ->
                                    reads <- reads + 1
                                    prefix + " " + current.directory.Value
                        })

                let s = createdIn f askSettings
                let other = createdIn f s.settings

                let reply id =
                    task {
                        f.model.Reply(fun _ -> turn "answer" [])
                        send f id "question"
                        do! settle f
                        return (List.last f.model.Requests).instructions
                    }

                let! first = reply s.id
                let firstHead = (f.store.Session s.id).Value.head
                prefix <- "workspace instructions changed"

                Expect.equal
                    (f.host.PreviewRequest s.id).Value.request.instructions.Length
                    first.Length
                    "estimate uses frozen length"

                Expect.equal (f.host.Bind(s.id, fun s -> Ok { s with model = "other-model" })) (Ok()) "model can change"
                let! second = reply s.id
                Expect.equal second first "ordinary turns and model binding keep the exact prefix"
                Expect.equal reads 1 "frozen text does not invoke supplier"

                let! separate = reply other.id
                Expect.equal separate (prefix + " /work") "a separate Session gets its own prefix in the same workdir"

                f.model.Fail
                    {
                        kind = ProviderErrorKind.Other
                        message = "failed summary"
                        started = false
                        retryOverride = None
                        retryAfter = None
                    }

                Expect.equal (f.host.Compact s.id) (Ok()) "failed compaction starts"
                do! settle f
                let! afterFailure = reply s.id
                Expect.equal afterFailure first "a failed compaction keeps the snapshot"

                f.model.Fail
                    {
                        kind = ProviderErrorKind.ContextLimit
                        message = "window"
                        started = false
                        retryOverride = None
                        retryAfter = None
                    }

                f.model.Reply(fun _ -> turn "summary" [])
                let! afterSummary = reply s.id
                Expect.equal afterSummary (prefix + " /work") "successful reactive Summary refreshes the prefix"

                prefix <- "after rewind"
                let! rewound = f.host.Rewind(s.id, firstHead)
                Expect.equal rewound (Ok()) "rewind succeeds"
                let! rewound = reply s.id
                Expect.equal rewound (prefix + " /work") "rewind refreshes the prefix"

                prefix <- "after bind"

                Expect.equal
                    (f.host.Bind(
                        s.id,
                        fun s ->
                            Ok
                                { s with
                                    workspace = Workspace.Dir("/elsewhere", WorkspaceAccess.ReadWrite)
                                }
                    ))
                    (Ok())
                    "workdir changes"

                let! bound = reply s.id
                Expect.equal bound (prefix + " /elsewhere") "new workdir refreshes the prefix"
            }
    ]

let compactionFallbackTests =
    let contextLimit started =
        {
            kind = ProviderErrorKind.ContextLimit
            message = "window exceeded"
            started = started
            retryOverride = None
            retryAfter = None
        }

    let invalidTurns =
        [
            turn "call instead" [ call "bad" "probe" "{}" ]
            turn "  \t" []
            { turn "partial output" [] with
                stop = StopReason.OutputLimit
            }
            { turn "partial context" [] with
                stop = StopReason.ContextLimit
            }
            { turn "incomplete tool use" [] with
                stop = StopReason.ToolUse
            }
            { turn "partial reply" [] with
                stop = StopReason.Other "pause_turn"
            }
        ]

    [
        testCaseTask "side questions refuse queued, suspended and unpaired work and release normal wakes"
        <| fun () ->
            task {
                use f = fixture id
                let root = createdIn f askSettings
                let s = childOf f root

                let ask session =
                    f.host.SideQuestion(session, "side question", CancellationToken.None)

                f.model.ReplyAsync(fun _ cancellation ->
                    task {
                        do! f.release.Task.WaitAsync cancellation
                        return turn "" [ call "discard" "probe" "{}" ]
                    })

                let side = ask s.id
                do! eventually (fun () -> f.model.Requests.Length = 1) "side provider started"
                let! busy = ask s.id
                Expect.isError busy "busy slot rejected"
                let before = f.host.PreviewRequest(s.id).Value
                Expect.isFalse before.frozen "side turn did not install cold prefix"
                Expect.isEmpty before.request.messages "question was transient"
                f.model.Reply(fun _ -> turn "ordinary reply" [])
                send f s.id "normal input"
                f.release.SetResult()
                let! rejected = side
                Expect.isError rejected "tool call rejected"
                do! settle f

                Expect.equal
                    (f.Bodies s.id)
                    [
                        MessageBody.Input(Source.User, [ Part.Text "normal input" ])
                        MessageBody.Assistant(turn "ordinary reply" [])
                    ]
                    "ordinary wake ran once"

                Expect.isEmpty (f.store.Tasks s.id) "side call never dispatched"

                for session in [ s.id; root.id ] do
                    Expect.equal
                        (f.store.Session session).Value.spent
                        (Usage.add (turn "" []).usage (turn "" []).usage)
                        "discarded turn charged including root"

                let callsBeforeRefusals = f.model.Requests.Length
                let queued = createdIn f askSettings

                f.store.Queue(queued.id, MessageBody.Input(Source.User, [ Part.Text "queued" ]), DateTimeOffset.UtcNow)
                |> Result.defaultWith failtest
                |> ignore

                let! refused = ask queued.id
                Expect.isError refused "queued work rejected"
                let orphan = createdIn f askSettings

                f.store.Append(
                    orphan.id,
                    MessageBody.Assistant(turn "" [ call "missing" "probe" "{}" ]),
                    DateTimeOffset.UtcNow
                )
                |> ignore

                let! refused = ask orphan.id
                Expect.isError refused "unanswered call rejected"
                let waiting = createdIn f askSettings
                f.model.Reply(fun _ -> turn "" [ call "ask" "ask_user" """{"question":"continue?"}""" ])
                send f waiting.id "ask me"
                do! settle f
                Expect.isTrue (f.host.PreviewRequest(waiting.id).Value.suspended) "suspended after step completed"
                let! refused = ask waiting.id
                Expect.isError refused "suspended turn rejected"

                Expect.hasLength
                    f.model.Requests
                    (callsBeforeRefusals + 1)
                    "only the ordinary waiting turn contacted the provider"
            }

        testCaseTask "side questions enforce both budget gates and refuse oversized or incomplete turns"
        <| fun () ->
            task {
                let mutable window = 500_000L

                use f =
                    fixture (fun config ->
                        { config with
                            contextLimits = fun settings -> withWindow window config settings
                        })

                let root = createdIn f askSettings
                let child = childOf f root

                let ask () =
                    f.host.SideQuestion(child.id, "private", CancellationToken.None)

                for id in [ root.id; child.id ] do
                    f.store.UpdateSession(id, fun s -> { s with budget = Some 0L }) |> ignore
                    let! result = ask ()
                    Expect.isError result "root and child budget each gate the call"
                    f.store.UpdateSession(id, fun s -> { s with budget = None }) |> ignore

                window <- 1L
                let! result = ask ()
                Expect.isError result "overfull request refused"
                Expect.isEmpty f.model.Requests "admission failures do not call the provider"
                window <- 500_000L

                for rejected in
                    [
                        { turn "partial" [] with
                            stop = StopReason.OutputLimit
                        }
                        turn "  " []
                    ] do
                    f.model.Reply(fun _ -> rejected)
                    let! result = ask ()
                    Expect.isError result "discard incomplete or blank answer"

                Expect.equal
                    (f.store.Session child.id).Value.spent
                    (Usage.add (turn "" []).usage (turn "" []).usage)
                    "both unusable turns charged"

                Expect.isEmpty (f.store.Log child.id) "no transcript rows after rejection"
            }

        testCaseTask "side questions retry unstarted overload without publishing a main retry"
        <| fun () ->
            task {
                use f =
                    fixture (fun config ->
                        { config with
                            retryDelays = [ TimeSpan.Zero ]
                        })

                let root = createdIn f askSettings

                let error =
                    {
                        kind = ProviderErrorKind.Unavailable
                        message = "busy"
                        started = false
                        retryOverride = None
                        retryAfter = None
                    }

                f.model.Fail error
                f.model.Reply(fun _ -> turn "answer" [])
                let! answer = f.host.SideQuestion(root.id, "try again", CancellationToken.None)
                Expect.equal answer (Ok "answer") "transient failure retried"
                Expect.hasLength f.model.Requests 2 "one retry"

                Expect.isFalse
                    (f.events
                     |> Seq.exists (function
                         | Event.Retry _ -> true
                         | _ -> false))
                    "no main retry event"

                f.model.Fail { error with started = true }
                let! failed = f.host.SideQuestion(root.id, "already started", CancellationToken.None)
                Expect.isError failed "failed after generation"
                Expect.hasLength f.model.Requests 3 "no retry after starting"
            }

        testCaseTask "side question interruption charges a late return and keeps the original session"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f askSettings
                let before = f.host.PreviewRequest(s.id).Value

                f.model.ReplyAsync(fun _ cancel ->
                    task {
                        use _onCancel = cancel.Register(fun () -> f.release.TrySetResult() |> ignore)
                        do! f.release.Task.WaitAsync within
                        return turn "late answer" []
                    })

                let answer = f.host.SideQuestion(s.id, "side", CancellationToken.None)
                do! eventually (fun () -> f.model.Requests.Length = 1) "request started"
                f.host.Interrupt s.id
                let! rejected = answer
                Expect.isError rejected "stop cancels side question"
                let after = f.host.PreviewRequest(s.id).Value

                Expect.equal
                    { after with
                        session =
                            { after.session with
                                spent = before.session.spent
                            }
                    }
                    before
                    "only spend changed"

                Expect.equal after.session.spent (turn "" []).usage "late completion charged"
                Expect.sequenceEqual f.events [ Event.SessionChanged s.id ] "only the step release is published"
            }

        testCaseTask "manual compaction reuses frozen instructions, ordered tools and the pinned message prefix"
        <| fun () ->
            task {
                let mutable instructions = "first instructions"

                use f =
                    fixture (fun c ->
                        { c with
                            contextLimits = fun _ -> limits 1_000L 100L
                            instructions = fun _ -> instructions
                        })

                let s =
                    createdIn
                        f
                        { askSettings with
                            tools = set [ "run"; "probe" ]
                        }

                let old, _, _ = seedCompaction f s.id 1_200

                let answer =
                    { turn "answer" [] with
                        usage = { Usage.zero with input = 2_000L }
                    }

                f.model.Reply(fun _ -> answer)
                send f s.id "continue"
                do! settle f

                let normal = List.exactlyOne f.model.Requests
                let latest = List.last (f.store.Path s.id)
                instructions <- "changed instructions"
                f.model.Reply(fun _ -> turn "summary" [])
                Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                do! settle f

                let candidate = List.item 1 f.model.Requests
                let prompt = List.last candidate.messages
                Expect.equal (normal.tools |> List.map _.name) [ "probe"; "run" ] "normal tool order"
                Expect.notEqual normal.messages[2] old "normal turn pinned the cutoff"

                Expect.equal
                    candidate
                    { normal with
                        messages = normal.messages @ [ latest; prompt ]
                    }
                    "prefix identity"

                Expect.equal
                    prompt.body
                    (MessageBody.Input(Source.System "compaction", [ Part.Text Loop.compactionInstructions ]))
                    "structured summary prompt"

                Expect.stringContains Loop.compactionInstructions "summary text only" "requires a text response"
                Expect.stringContains Loop.compactionInstructions "do not call any tools" "forbids tool use"

                f.model.Reply(fun _ -> turn "resumed" [])
                send f s.id "next"
                do! settle f

                Expect.equal
                    (List.last f.model.Requests).instructions
                    instructions
                    "successful compaction refreshes the snapshot"
            }

        testCaseTask "manual compaction counts the appended prompt and reserved output at exact admission capacity"
        <| fun () ->
            task {
                let mutable window = 10_000L
                let reserved = 100L

                use f =
                    fixture (fun c ->
                        { c with
                            contextLimits = fun _ -> limits window reserved
                        })

                let s = createdIn f askSettings
                f.model.Reply(fun _ -> turn "answer" [])
                send f s.id "question"
                do! settle f

                let normal = List.exactlyOne f.model.Requests
                let path = f.store.Path s.id

                let prompt =
                    { path.Head with
                        body = MessageBody.Input(Source.System "compaction", [ Part.Text Loop.compactionInstructions ])
                    }

                let estimate = Context.estimate (f.store.Session s.id).Value.head

                let input =
                    estimate
                        { normal with
                            messages = path @ [ prompt ]
                        }

                window <- input + reserved
                Expect.isLessThan input window "the input alone fits"

                Expect.isLessThan
                    (estimate { normal with messages = path } + reserved)
                    window
                    "the path without the prompt fits"

                f.model.Reply(fun _ -> turn "summary" [])
                Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                do! settle f
                let summary = List.exactlyOne f.model.Requests.Tail
                Expect.isEmpty summary.tools "goes directly to the lean request"
                Expect.equal summary.instructions Loop.compactionInstructions "dedicated instructions"
            }

        testCaseTask "manual prefix failures fall back once, charge every returned turn and never dispatch"
        <| fun () ->
            task {
                for invalid in None :: List.map Some invalidTurns do
                    use f = fixture id
                    let root = createdIn f askSettings
                    let child = childOf f root

                    f.store.Append(child.id, MessageBody.Notice "history", DateTimeOffset.UnixEpoch)
                    |> ignore

                    let discarded =
                        {
                            input = 44L
                            output = 9L
                            cacheRead = 17L
                            cacheWrite = 4L
                        }

                    let accepted =
                        {
                            input = 21L
                            output = 6L
                            cacheRead = 8L
                            cacheWrite = 2L
                        }

                    match invalid with
                    | None -> f.model.Fail(contextLimit false)
                    | Some turn -> f.model.Reply(fun _ -> { turn with usage = discarded })

                    f.model.Reply(fun _ ->
                        { turn "usable" [] with
                            usage = accepted
                        })

                    Expect.isOk (f.host.Compact child.id) "manual compaction starts"
                    do! settle f

                    let prefix, lean =
                        match f.model.Requests with
                        | [ prefix; lean ] -> prefix, lean
                        | requests -> failtestf "Expected prefix and lean requests, got %d." requests.Length

                    Expect.isNonEmpty prefix.tools "the child offers its usual tools"
                    Expect.isEmpty lean.tools "fallback offers no tools"
                    Expect.equal lean.instructions Loop.compactionInstructions "dedicated instructions"
                    Expect.equal lean.messages.Head prefix.messages.Head "fallback starts with the same history"

                    Expect.equal
                        (f.Bodies child.id)
                        [ summaryWithHistory "usable" ]
                        "only the accepted summary is committed"

                    let expected =
                        if invalid.IsSome then
                            Usage.add discarded accepted
                        else
                            accepted

                    for id in [ child.id; root.id ] do
                        Expect.equal (f.store.Session id).Value.spent expected "each returned turn is charged once"

                    Expect.isEmpty (f.store.Tasks child.id) "no tool was dispatched"

                    Expect.isFalse
                        (f.events
                         |> Seq.exists (function
                             | Event.Delta _ -> true
                             | _ -> false))
                        "no speculative summary is streamed"
            }

        testCaseTask "root compaction retries a shorter suffix even when its synthetic prefix costs more"
        <| fun () ->
            task {
                let mutable stops = 0

                use f =
                    fixture (fun c ->
                        { c with
                            stop =
                                fun _ _ _ ->
                                    stops <- stops + 1
                                    Task.FromResult(Ok())
                        })

                let s = createdIn f askSettings

                let append body =
                    (f.store.Append(s.id, body, DateTimeOffset.UnixEpoch)).message

                let first = append (MessageBody.Input(Source.User, [ Part.Text "x" ]))
                let last = append (MessageBody.Assistant(turn "y" []))
                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Reply(fun _ -> turn "complete" [])
                Expect.isOk (f.host.Compact(s.id, "preserve the decisions")) "root compaction starts"
                do! settle f

                match f.model.Requests with
                | [ _; lean; reduced ] ->
                    for candidate in [ f.model.Requests.Head; lean; reduced ] do
                        Expect.stringContains
                            (Transcript.formatBody (List.last candidate.messages).body)
                            "Summary focus: preserve the decisions"
                            "focus survives every attempt"

                    let prompt = List.last lean.messages
                    Expect.equal lean.messages [ first; last; prompt ] "full lean request"
                    Expect.equal reduced.messages.Head.id (MessageId "compaction-prefix") "synthetic user prefix"
                    Expect.equal reduced.messages.Tail [ last; prompt ] "the retained original suffix"

                    Expect.isNone
                        (Context.trimForCompaction [ reduced.messages.Head; last ])
                        "no shorter suffix remains"

                    Expect.isGreaterThan
                        (Context.estimate None reduced)
                        (Context.estimate None lean)
                        "token estimate increases"
                | other -> failtestf "Expected prefix, lean and trimmed requests, got %d." other.Length

                Expect.equal
                    (f.Bodies s.id)
                    [
                        summaryWithHistory "complete\n\nNewest completed exchange:\nUser: x\nAssistant: y"
                    ]
                    "the trimmed retry succeeded"

                Expect.equal stops 0 "manual compaction bypasses the root Stop hook"
            }

        testCaseTask "oversized manual prefix leaves unsent instructions unfrozen"
        <| fun () ->
            task {
                let mutable rendered = "before"
                let mutable window = 100L

                use f =
                    fixture (fun c ->
                        { c with
                            instructions = fun _ -> rendered
                            contextLimits = fun _ -> limits window 0L
                        })

                let s = createdIn f askSettings

                f.store.Append(s.id, MessageBody.Notice "history", DateTimeOffset.UnixEpoch)
                |> ignore

                f.model.Reply(fun _ ->
                    { turn "unfinished" [] with
                        stop = StopReason.Other "content_filter"
                    })

                Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                do! settle f
                let lean = List.exactlyOne f.model.Requests
                Expect.equal lean.instructions Loop.compactionInstructions "the oversized prefix was skipped"

                rendered <- "updated before the first normal request"
                window <- 100_000L
                f.model.Reply(fun _ -> turn "answer" [])
                send f s.id "continue"
                do! settle f

                Expect.equal
                    (List.last f.model.Requests).instructions
                    rendered
                    "first normal request reads current instructions"
            }

        testCase "manual compaction refuses a spent Session or root budget before reserving a step"
        <| fun () ->
            use f = fixture id
            let root = createdIn f askSettings
            let child = childOf f root
            f.store.AddSpend(child.id, (turn "previous" []).usage)

            for limited in [ child.id; root.id ] do
                f.store.UpdateSession(
                    limited,
                    fun s ->
                        { s with
                            budget = Some(Usage.spent s.spent)
                        }
                )
                |> ignore

                for id in
                    (if limited = root.id then
                         [ root.id; child.id ]
                     else
                         [ child.id ]) do
                    Expect.equal (f.host.Compact id) (Error "The Session budget is spent.") "refused at admission"
                    Expect.isFalse (f.host.IsStepping id) "no step reserved"

                f.store.UpdateSession(limited, fun s -> { s with budget = None }) |> ignore

            Expect.isEmpty f.model.Requests "no provider spend"

        testCaseTask "invalid lean summaries preserve the active history and frozen instructions and count their usage"
        <| fun () ->
            task {
                for invalid in invalidTurns do
                    let mutable instructions = "frozen"

                    use f =
                        fixture (fun c ->
                            { c with
                                instructions = fun _ -> instructions
                            })

                    let s = createdIn f askSettings
                    let answer = turn "answer" []
                    f.model.Reply(fun _ -> answer)
                    send f s.id "question"
                    do! settle f
                    let history = f.store.Path s.id
                    instructions <- "changed"
                    f.model.Fail(contextLimit false)

                    let usage =
                        {
                            input = 19L
                            output = 3L
                            cacheRead = 5L
                            cacheWrite = 2L
                        }

                    f.model.Reply(fun _ -> { invalid with usage = usage })
                    Expect.isOk (f.host.Compact s.id) "manual compaction starts"
                    do! settle f

                    let path = f.store.Path s.id
                    Expect.equal (List.take history.Length path) history "previous history stays active"

                    match List.skip history.Length path with
                    | [ { body = MessageBody.Notice reason } ] ->
                        Expect.stringStarts reason "Compaction failed: " "visible failure"
                    | other -> failtestf "Expected only a failure notice, got %O." other

                    Expect.equal f.model.Requests.Length 3 "one fallback"

                    Expect.equal
                        (f.store.Session s.id).Value.spent
                        (Usage.add answer.usage usage)
                        "invalid lean turn is charged once"

                    Expect.isEmpty (f.store.Tasks s.id) "no tool was dispatched"
                    f.model.Reply(fun _ -> answer)
                    send f s.id "continue"
                    do! settle f

                    Expect.equal
                        (List.last f.model.Requests).instructions
                        "frozen"
                        "failed compaction keeps the snapshot"
            }

        testCaseTask "reactive recovery uses the newly prepared messages after a pinned cutoff or proactive summary"
        <| fun () ->
            task {
                for proactive in [ false; true ] do
                    use f =
                        fixture (fun c ->
                            { c with
                                contextLimits = fun _ -> limits 1_000L 100L
                            })

                    let s =
                        createdIn
                            f
                            { askSettings with
                                tools = Set.singleton "probe"
                            }

                    let old, _, _ = seedCompaction f s.id (if proactive then 2_500 else 1_200)

                    if proactive then
                        f.model.Reply(fun _ -> turn "proactive summary" [])

                    f.model.Fail(contextLimit false)
                    f.model.Fail(contextLimit false)
                    f.model.Reply(fun _ -> turn "reactive summary" [])
                    f.model.Fail(contextLimit false)
                    send f s.id "pending input"
                    do! settle f

                    let requests = f.model.Requests

                    let failed, lean, reduced, retried =
                        match (if proactive then requests.Tail else requests) with
                        | [ failed; lean; reduced; retried ] -> failed, lean, reduced, retried
                        | rest -> failtestf "Expected four requests including one normal retry, got %d." rest.Length

                    if proactive then
                        Expect.isEmpty requests.Head.tools "proactive compaction stays lean"

                        Expect.hasLength
                            failed.messages
                            2
                            "only the proactive summary and pending input reach the normal step"

                        Expect.equal
                            failed.messages.Head.body
                            (summaryWithHistory
                                "proactive summary\n\nRecently referenced files:\n- second.fs\n- first.fs\n\nNewest completed exchange:\nUser: Inspect files\nAssistant: first observation\nAssistant: latest observation")
                            "freshly summarized history"
                    else
                        Expect.notEqual failed.messages[2] old "normal step used the new cutoff"

                    let prompt = List.last lean.messages

                    Expect.equal
                        lean.messages
                        (failed.messages @ [ prompt ])
                        "lean starts from exactly the rejected request"

                    let trimmed = Context.trimForCompaction failed.messages |> Option.get
                    Expect.equal reduced.messages (trimmed @ [ prompt ]) "reduction trims the prepared history"

                    for request in [ lean; reduced ] do
                        Expect.equal request.instructions Loop.compactionInstructions "lean summary instructions"
                        Expect.isEmpty request.tools "no tools during recovery"

                    Expect.equal retried.tools failed.tools "the single normal retry restores the offered tools"

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "The model request failed: window exceeded")
                        "a second normal failure ends recovery"
            }

        testCaseTask "reactive lean fallback can advance an older pinned cutoff before trimming"
        <| fun () ->
            task {
                use f =
                    fixture (fun c ->
                        { c with
                            contextLimits = fun _ -> limits 1_000L 100L
                        })

                let s = createdIn f { askSettings with tools = Set.empty }

                let old, recent, _ = seedCompaction f s.id 1_200
                f.model.Reply(fun _ -> turn "first answer" [])
                send f s.id "continue"
                do! settle f

                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Reply(fun _ -> turn "summary" [])
                f.model.Reply(fun _ -> turn "resumed" [])
                send f s.id "next"
                do! settle f

                match f.model.Requests with
                | [ first; failed; lean; reduced; _ ] ->
                    let prompt = List.last lean.messages
                    Expect.notEqual first.messages[2] old "the first turn pinned the old cutoff"
                    Expect.equal failed.messages[2] first.messages[2] "the failed turn still had the pinned view"
                    Expect.equal failed.messages[4] recent "the later result is still verbatim"
                    Expect.equal lean.messages (failed.messages @ [ prompt ]) "the initial lean attempt keeps that view"

                    Expect.equal
                        reduced.messages
                        (Context.applyMicrocompact
                            (Some
                                {
                                    cutoff = recent.id
                                    cleared = Set.singleton recent.id
                                })
                            failed.messages
                         @ [ prompt ])
                        "the reduction clears the later result in place and keeps the tool pairs"

                    Expect.notEqual reduced.messages[4] recent "the later result is now a placeholder"

                    Expect.isTrue
                        (f.host.ContextBreakdown(s.id).Value.anchoredToReported)
                        "the unpinned reactive retry establishes trust"
                | requests -> failtestf "Expected five requests, got %d." requests.Length
            }

        testCaseTask "a started normal context failure stops without summarizing"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f askSettings
                f.model.Fail(contextLimit true)
                send f s.id "question"
                do! settle f
                Expect.hasLength f.model.Requests 1 "only one normal request"

                Expect.equal
                    (List.last (f.Bodies s.id))
                    (MessageBody.Notice "The model request failed: window exceeded")
                    "the failure is reported"
            }

        testCaseTask "summary retries microcompact and trim while session history keeps original messages"
        <| fun () ->
            task {
                use f = fixture id
                let s = createdIn f askSettings
                let old, _, _ = seedCompaction f s.id 1_200

                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Fail(contextLimit false)
                f.model.Reply(fun _ -> turn "continuation" [])
                f.model.Reply(fun _ -> turn "resumed" [])
                send f s.id "pending input"
                do! settle f

                let original, summary, lighter, trimmed, resumed =
                    match f.model.Requests with
                    | [ original; summary; lighter; trimmed; resumed ] -> original, summary, lighter, trimmed, resumed
                    | requests -> failtestf "Expected five requests, got %d." requests.Length

                let prompt = List.last summary.messages
                Expect.equal summary.messages (original.messages @ [ prompt ]) "the initial summary sees the whole path"
                Expect.equal lighter.messages.Length summary.messages.Length "the first retry clears old result text"
                Expect.notEqual lighter.messages[2] old "the old result is microcompacted for the summary"

                Expect.equal
                    trimmed.messages
                    (List.skip 5 lighter.messages)
                    "the second retry drops half and skips the orphaned result, keeping the same prompt"

                expectNoArchive f s.id

                for request in [ summary; lighter; trimmed ] do
                    Expect.isEmpty request.tools "recovery never offers tools"

                    Expect.equal
                        request.instructions
                        Loop.compactionInstructions
                        "each summary uses the structured prompt"

                Expect.equal
                    (resumed.messages |> List.map _.body)
                    [
                        summaryWithHistory
                            "continuation\n\nRecently referenced files:\n- second.fs\n- first.fs\n\nNewest completed exchange:\nUser: Inspect files\nAssistant: first observation\nAssistant: latest observation"
                        MessageBody.Input(Source.User, [ Part.Text "pending input" ])
                    ]
                    "the summary keeps recent files from trimmed history and preserves pending input"

                Expect.equal
                    (List.last (f.Bodies s.id))
                    (MessageBody.Assistant(turn "resumed" []))
                    "the model resumes work"

                let reader =
                    createdIn
                        f
                        { askSettings with
                            workspace = Workspace.Dir("/reader", WorkspaceAccess.ReadWrite)
                        }

                let sql =
                    "SELECT m.id, m.body FROM messages_fts JOIN messages m ON m.seq = messages_fts.rowid WHERE messages_fts MATCH 'work' AND m.kind = 'result'"

                let! results = historyCalls f reader.id [ sqlCall sql ]
                let rows = results |> List.exactlyOne |> historyText |> historyRows
                Expect.equal (rows.GetArrayLength()) 1 "FTS finds the pre-summary result across Sessions"
                Expect.equal (rows[0].[0].GetString()) (messageText old.id) "stored message ID"
                Expect.equal (rows[0].[1].GetString() |> nonNull |> StoreJson.decodeBody) old.body "original content"
            }

        testCaseTask "summary retries stop after two attempts to reduce context and never retry a started request"
        <| fun () ->
            task {
                for started, expected in [ false, 4; true, 1 ] do
                    use f = fixture id
                    let s = createdIn f askSettings

                    for index in 1..8 do
                        f.store.Append(s.id, MessageBody.Notice(string index), DateTimeOffset.UnixEpoch)
                        |> ignore

                    for _ in 1..expected do
                        f.model.Fail(contextLimit started)

                    Expect.isOk (f.host.Compact s.id) "explicit compaction starts"
                    do! settle f

                    let lengths = f.model.Requests |> List.map (fun request -> request.messages.Length)

                    Expect.equal
                        lengths
                        (List.take expected [ 9; 9; 5; 3 ])
                        "only unstarted context failures shrink the path"

                    Expect.equal
                        (List.last (f.Bodies s.id))
                        (MessageBody.Notice "Compaction failed: window exceeded")
                        "the last failure is reported"
            }
    ]
