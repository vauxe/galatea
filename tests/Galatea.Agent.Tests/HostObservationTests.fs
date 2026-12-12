module internal Galatea.Agent.HostObservationTests

open Galatea.Core
open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.TestSupport
open HostTestSupport

let private withUnreadableBody (f: Fixture) (message: Message) action =
    let db = Path.Combine(f.directory, "galatea.sqlite")
    use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
    connection.Open()
    use command = connection.CreateCommand()
    let (MessageId id) = message.id
    command.CommandText <- "UPDATE messages SET body = @body WHERE id = @id;"
    command.Parameters.AddWithValue("@id", id) |> ignore
    let body = command.Parameters.AddWithValue("@body", "invalid JSON")
    Expect.equal (command.ExecuteNonQuery()) 1 "the observation fixture hides one message body"

    try
        action ()
    finally
        body.Value <- StoreJson.encodeBody message.body
        command.ExecuteNonQuery() |> ignore

let observationTests =
    testList
        "session observation/unit"
        [
            testCase "oversized first user parts are returned verbatim and read again on demand"
            <| fun () ->
                use f = fixture id
                let s = createdIn f askSettings
                let now = DateTimeOffset.UtcNow
                let parts = [ Part.Text(String('界', 600)); Part.Text(String('a', 600)) ]
                let input = f.store.Append(s.id, MessageBody.Input(Source.User, parts), now).message
                let tip = f.store.Append(s.id, MessageBody.Notice "head", now).message
                let expected = expectObservation f s.id "cold observation retains the exact summary"

                withUnreadableBody f tip (fun () ->
                    let observed = f.host.ObserveSession(s.id).Value
                    Expect.equal observed.summary.firstUserParts (Some parts) "the preview is returned verbatim"
                    Expect.equal observed.estimatedTokens expected "an uncached preview does not reload the path")

                withUnreadableBody f input (fun () ->
                    Expect.throws
                        (fun () -> f.host.ObserveSession(s.id) |> ignore)
                        "the oversized preview must be read from SQLite again")

                Expect.equal f.host.Runtime.CachedObservationCount 1 "the token costs stay cached"

            testCaseTask "a cold observation cannot repopulate the cache after a rewind or close"
            <| fun () ->
                task {
                    for close in [ false; true ] do
                        let rendering =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        use resume = new ManualResetEventSlim(false)

                        use f =
                            fixture (fun config ->
                                { config with
                                    instructions =
                                        fun _ ->
                                            rendering.TrySetResult() |> ignore
                                            Expect.isTrue (resume.Wait within) "the observation was released"
                                            "live prefix"
                                })

                        let s = createdIn f askSettings

                        let head =
                            f.store.Append(s.id, MessageBody.Notice "committed", DateTimeOffset.UtcNow).message.id

                        let observing =
                            dedicated (fun () -> f.host.ObserveSession(s.id, liveInstructions = true))

                        try
                            do! rendering.Task.WaitAsync within

                            let invalidate =
                                task {
                                    Expect.equal
                                        f.host.Runtime.CachedObservationCount
                                        0
                                        "the cold rebuild is still in flight"

                                    if close then
                                        f.host.Close s.id
                                    else
                                        let! rewound = f.host.Rewind(s.id, Some head)
                                        Expect.isOk rewound "rewind can clear the same head"
                                }

                            do! invalidate.WaitAsync within
                        finally
                            resume.Set()

                        let! observed = observing.WaitAsync within
                        Expect.equal observed.Value.summary.session.head (Some head) "the captured snapshot is returned"

                        Expect.equal
                            f.host.Runtime.CachedObservationCount
                            0
                            "invalidation prevents publishing the capture"

                        Expect.isSome (f.host.ObserveSession s.id) "a fresh observation can still run"

                        Expect.equal
                            f.host.Runtime.CachedObservationCount
                            (if close then 0 else 1)
                            "only an open Session caches"
                }

            testCase "same-head observation uses cached queued input for tokens and the preview"
            <| fun () ->
                use f = fixture id
                let s = createdIn f askSettings
                let now = DateTimeOffset.UtcNow
                let head = f.store.Append(s.id, MessageBody.Notice "committed", now).message
                let parts = [ Part.Text "queued input" ]

                let queued =
                    (f.store.Queue(s.id, MessageBody.Input(Source.User, parts), now)
                     |> Result.defaultWith failtest)
                        .message

                let expected =
                    expectObservation f s.id "the estimate matches the legacy active path"

                withUnreadableBody f head (fun () ->
                    withUnreadableBody f queued (fun () ->
                        let observed = f.host.ObserveSession(s.id).Value
                        Expect.equal observed.estimatedTokens expected "warm observation reuses both message costs"

                        Expect.equal
                            observed.summary.firstUserParts
                            (Some parts)
                            "warm observation reuses the queued preview"))

            testCase "same-head task observation and appends only decode new messages"
            <| fun () ->
                use f = fixture id
                let s = createdIn f askSettings
                let issued = call "inspect" "probe" "{}"
                let now = DateTimeOffset.UtcNow

                let input =
                    f.store.Append(s.id, MessageBody.Input(Source.User, [ Part.Text "preview" ]), now).message

                let prefix =
                    f.store.Append(s.id, MessageBody.Assistant(turn "working" [ issued ]), now).message

                let queuedBody =
                    MessageBody.Input(Source.System "fixture", [ Part.Text "queued input" ])

                let queued =
                    (f.store.Queue(s.id, queuedBody, now) |> Result.defaultWith failtest).message

                let before = expectObservation f s.id "initial observation includes queued input"
                let tools = f.host.NewRootTools(s.settings, Set.empty)

                let stop =
                    Host.BuiltInTools |> List.find (fun spec -> spec.name = BuiltInTool.TaskStop)

                let withStop =
                    before + Context.fixedTokens 0 (stop :: tools) - Context.fixedTokens 0 tools

                withUnreadableBody f input (fun () ->
                    withUnreadableBody f queued (fun () ->
                        let pending =
                            f.store.CreateTask(
                                s.id,
                                issued,
                                (TaskState.Active(ActiveTaskState.WaitingForPermission(Some "/work"))),
                                prefix.id
                            )

                        let sameHead = f.host.ObserveSession(s.id).Value
                        Expect.equal sameHead.summary.session.head (Some prefix.id) "the committed head stays put"

                        Expect.equal
                            sameHead.summary.firstUserParts
                            (Some [ Part.Text "preview" ])
                            "cached preview metadata is reused"

                        Expect.equal
                            (sameHead.summary.unfinishedTasks |> List.map TaskRecord.toTask)
                            [ pending ]
                            "unfinished tasks are refreshed"

                        Expect.equal sameHead.estimatedTokens withStop "only the task_stop schema adds tokens"

                        let notice = f.store.Append(s.id, MessageBody.Notice "new suffix", now).message
                        let advanced = f.host.ObserveSession(s.id).Value
                        Expect.equal advanced.summary.session.head (Some notice.id) "the new head is visible"

                        Expect.equal
                            advanced.estimatedTokens
                            (withStop + Context.messageTokens notice)
                            "only the appended suffix contributes a new cost"))

                expectObservation f s.id "the incremental result matches the full path"
                |> ignore

            testCaseTask "batch attachment, isolated receipts, summaries and disconnected branches match the full path"
            <| fun () ->
                task {
                    use f = fixture id
                    let s = createdIn f askSettings
                    let now = DateTimeOffset.UtcNow

                    let input text =
                        MessageBody.Input(Source.User, [ Part.Text text ])

                    let first = f.store.Append(s.id, input "original", now).message

                    let oldTip =
                        f.store.Append(s.id, MessageBody.Notice "the original branch", now).message

                    let baseline = expectObservation f s.id "cold start"

                    for text in [ "ordinary 1"; "ordinary 2" ] do
                        f.store.Queue(s.id, input text, now) |> Result.defaultWith failtest |> ignore

                    let withQueue = expectObservation f s.id "two ordinary queued inputs"
                    Expect.isGreaterThan withQueue baseline "queued=1 contributes context"
                    Expect.hasLength (f.store.AttachQueued s.id) 2 "ordinary attachment is a batch"
                    Expect.equal (expectObservation f s.id "ordinary batch attached") withQueue "inputs count once"

                    let attached =
                        f.store.Append(
                            s.id,
                            MessageBody.Input(
                                Source.Peer(PeerOrigin.Group(GroupId "group")),
                                [ Part.Text "group input" ]
                            ),
                            now
                        )

                    let withGroup = expectObservation f s.id "group receipt attached"

                    Expect.equal
                        withGroup
                        (withQueue + Context.messageTokens attached.message)
                        "group input counts once"

                    f.store.AppendSummary(s.id, Some attached.message.id, "condensed", [ attached.message ], now)
                    |> ignore

                    let compacted =
                        expectObservation f s.id "summary and trailing copy replace the cached prefix"

                    Expect.isLessThan compacted withGroup "Summary stops the token walk even after the cached head"

                    let! rewound = f.host.Rewind(s.id, Some first.id)
                    Expect.isOk rewound "rewind to the earlier input"
                    expectObservation f s.id "rewind clears the cached prefix" |> ignore
                    f.store.Append(s.id, input "branch input", now) |> ignore
                    expectObservation f s.id "append on the new branch" |> ignore
                    f.store.MoveHead(s.id, Some oldTip.id)

                    Expect.equal
                        (expectObservation f s.id "head changes to a disconnected branch")
                        baseline
                        "the abandoned suffix contributes no cost"
                }

            testCaseTask "observations retain a child preview through appends and rewinds"
            <| fun () ->
                task {
                    use f = fixture id
                    let root = createdIn f askSettings
                    let now = DateTimeOffset.UtcNow
                    let origin = f.store.Append(root.id, MessageBody.Notice "delegate", now).message.id

                    let child =
                        f.store.SeedAgentChild(
                            root.settings,
                            root.id,
                            origin,
                            "original request",
                            now,
                            SpawnContext.Fresh
                        )
                        |> Result.defaultWith failtest

                    let prompt = f.store.AttachQueued child.id |> List.exactlyOne
                    let expected = Some [ Part.Text "original request" ]

                    Expect.equal
                        (f.host.ObserveSession(child.id).Value.summary.firstUserParts)
                        expected
                        "a cold observation finds the original delegation"

                    f.store.QueueFromAgent(
                        TaskId(System.Guid.NewGuid().ToString("N")),
                        child.id,
                        origin,
                        root.id,
                        "follow-up request",
                        now
                    )
                    |> ignore

                    f.store.AttachQueued child.id |> ignore
                    let fullSummary = listedSession f.store child.id

                    Expect.equal
                        (f.host.ObserveSession(child.id).Value.summary)
                        fullSummary
                        "follow-up input retains the original delegation"

                    let! rewound = f.host.Rewind(child.id, Some prompt.message.id)
                    Expect.isOk rewound "rewind the child"

                    Expect.equal
                        (f.host.ObserveSession(child.id).Value.summary.firstUserParts)
                        expected
                        "a disconnected observation finds the child preview again"
                }

            testCaseTask "observations preserve prepared, live and frozen instruction lengths and provider anchors"
            <| fun () ->
                task {
                    let mutable prefix = String.replicate 500 "instruction "

                    let mutable tools =
                        ToolSnapshot.defaults
                            [ tool "probe" ToolEffect.ReadOnly TimeSpan.Zero (fun _ _ -> returned "") ]

                    use f =
                        fixture (fun c ->
                            { c with
                                instructions = fun _ -> prefix
                                toolSnapshot = fun () -> tools
                            })

                    // An empty fork is the client root path that caches a prepared instruction length.
                    let rootId = SessionId "prepared"

                    let s =
                        f.host.CreateRootFork(
                            { askSettings with
                                instructions = Some "session prefix"
                                tools = Set.singleton "probe"
                            },
                            rootId,
                            "prepared",
                            None,
                            Set.empty,
                            rootId,
                            [],
                            17
                        )
                        |> Result.defaultWith failtest

                    let prepared = expectObservation f s.id "prepared publication length"

                    Expect.isLessThan
                        prepared
                        (f.host.ObserveSession(s.id, liveInstructions = true).Value.estimatedTokens)
                        "live renders the prefix"

                    let replyWith input =
                        task {
                            f.model.Reply(fun _ ->
                                let answer = turn "answer" []

                                { answer with
                                    usage = { answer.usage with input = input }
                                })

                            send f s.id "question"
                            do! settle f
                            let request = (f.host.PreviewRequest s.id).Value
                            Expect.isTrue request.anchored "the provider count establishes an anchor"
                            let expected = Context.estimate request.session.head request.request

                            Expect.equal
                                (expectObservation f s.id "anchored observation")
                                expected
                                "reported input and fixed prefix use the maximum"
                        }

                    do! replyWith 1L
                    prefix <- "fresh prefix for the next binding"
                    let beforeReload = expectObservation f s.id "the prefix stays frozen"
                    let previous = List.exactlyOne tools.adapters

                    let replacement =
                        { previous with
                            spec =
                                { previous.spec with
                                    schema = String.replicate 40 " "
                                }
                        }

                    let drained, _ =
                        f.host.ReplaceToolSnapshot(
                            [ previous.spec ],
                            fun () -> tools <- ToolSnapshot.defaults [ replacement ]
                        )

                    do! drained

                    Expect.isFalse
                        (f.host.PreviewRequest s.id).Value.anchored
                        "changed schema invalidates reported usage"

                    Expect.isGreaterThan
                        (expectObservation f s.id "reloaded tools while the fixed prefix dominates")
                        beforeReload
                        "the fixed prefix includes the replacement schema"

                    do! replyWith 10_000L
                    let anchored = expectObservation f s.id "reported input dominates after reload"
                    Expect.isTrue (f.host.SyncTools(s.id, id)) "refresh the Session's effective binding"
                    let afterTools = expectObservation f s.id "tool sync invalidates the anchor"
                    Expect.isLessThan afterTools anchored "tool sync restores structural estimation"
                    Expect.isFalse (f.host.PreviewRequest s.id).Value.anchored "tool sync clears the anchor"

                    do! replyWith 10_000L

                    Expect.isOk
                        (f.host.Bind(
                            s.id,
                            fun current ->
                                Ok
                                    { current with
                                        workspace = Workspace.Dir("/other", WorkspaceAccess.ReadWrite)
                                    }
                        ))
                        "rebind workdir"

                    expectObservation f s.id "directory rebind invalidates the anchor and frozen prefix"
                    |> ignore

                    Expect.isFalse (f.host.PreviewRequest s.id).Value.anchored "directory rebind clears the anchor"
                }

            testCaseTask "the observation cache evicts idle entries and purges closed and deleted sessions"
            <| fun () ->
                task {
                    use f = fixture id

                    let settings = { askSettings with tools = Set.empty }

                    let create () =
                        let session = createdIn f settings

                        let head =
                            f.store
                                .Append(session.id, MessageBody.Notice "stored history", DateTimeOffset.UtcNow)
                                .message

                        expectObservation f session.id "warm cache entry" |> ignore
                        session.id, head

                    let cold, coldHead = create ()
                    let hot, hotHead = create ()

                    for _ in 1..254 do
                        create () |> ignore

                    expectObservation f hot "refresh the active entry" |> ignore
                    create () |> ignore
                    Expect.equal f.host.Runtime.CachedObservationCount 256 "the observation cache is bounded"

                    withUnreadableBody f coldHead (fun () ->
                        Expect.throws
                            (fun () -> f.host.ObserveSession(cold) |> ignore)
                            "the evicted Session reads its head")

                    withUnreadableBody f hotHead (fun () ->
                        Expect.isSome (f.host.ObserveSession hot) "a recently observed Session stays cached")

                    expectObservation f cold "the evicted entry rebuilds from SQLite" |> ignore
                    f.host.Close hot
                    Expect.equal f.host.Runtime.CachedObservationCount 255 "close drops the estimate"
                    expectObservation f hot "closed Sessions are still observable" |> ignore

                    Expect.equal
                        f.host.Runtime.CachedObservationCount
                        255
                        "closed observations never repopulate the cache"

                    let! deleted = f.host.Delete(hot, false)
                    Expect.equal deleted (Ok [ hot ]) "delete closes out the stored Session"
                    Expect.isNone (f.host.ObserveSession hot) "a deleted Session has no observation"

                    let! removed = f.host.Delete(cold, true)
                    Expect.equal removed (Ok [ cold ]) "force delete removes the open session"
                    Expect.isNone (f.host.ObserveSession cold) "deletion removes the stored Session"
                    Expect.equal f.host.Runtime.CachedObservationCount 254 "deletion purges its estimate"
                }
        ]
