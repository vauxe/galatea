module Galatea.Agent.StoreTests

open System
open System.IO
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent

let private now = DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)

let private settings =
    { model = "m"
      effort = None
      directory = "/work"
      tools = Set.ofList [ "read"; "shell" ]
      mode = PermissionMode.Default }

let private withDirectory (body: string -> unit) =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-agent-" + Guid.NewGuid().ToString("N"))

    try
        body directory
    finally
        SqliteConnection.ClearAllPools()

        if Directory.Exists directory then
            Directory.Delete(directory, true)

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private call id =
    { id = id
      name = "shell"
      arguments = "{\"command\":\"make\"}" }

let private assistant calls =
    MessageBody.Assistant
        { model = "m"
          parts = [ Part.Text "working" ]
          calls = calls
          reasoning = Some "thinking"
          native = Some "opaque"
          usage =
            { Usage.zero with
                input = 10L
                output = 2L }
          stop =
            (if List.isEmpty calls then
                 StopReason.Natural
             else
                 StopReason.ToolUse) }

let private bodies (path: Message list) = path |> List.map _.body

let private created (store: Store) (settings, parent, title, now, id) =
    match store.CreateSession(settings, parent, title, now, ?id = id) with
    | Ok session -> session
    | Error message -> failtest message

let tests =
    testList
        "store"
        [ testList
              "integration"
              [ testCase "appended messages form the active path and round-trip every body"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, Some "title", now, None)

                        let all =
                            [ user "hello"
                              assistant [ call "c1" ]
                              MessageBody.Result("c1", TaskReply.Started(TaskId "t1", FileRef "tasks/t1.out"))
                              MessageBody.Input(Source.Task(TaskId "t1"), [ Part.Saved(FileRef "f", "preview") ])
                              MessageBody.Result("c2", TaskReply.Finished(Outcome.Denied "no"))
                              MessageBody.Notice "interrupted" ]

                        for body in all do
                            store.Append(session.id, body, now) |> ignore

                        Expect.equal (bodies (store.Path session.id)) all "path in order"
                        Expect.equal (store.Session session.id).Value.title (Some "title") "session stored")

                testCase "a repeated client message ID returns the original message"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let client = { id = "client-1"; digest = "d1" }
                        let first = store.Append(session.id, user "once", now, client)
                        let again = store.Append(session.id, user "once", now, client)
                        Expect.equal again.id first.id "same message"

                        match store.Received(session.id, "client-1") with
                        | Some(stored, digest) ->
                            Expect.equal stored.message.id first.id "received by identity"
                            Expect.equal digest (Some "d1") "digest recorded"
                        | None -> failtest "the request identity was not recorded"

                        Expect.isNone (store.Received(session.id, "other")) "unknown identity"
                        Expect.hasLength (store.Path session.id) 1 "stored once")

                testCase "queued input attaches after the head in arrival order"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        store.Append(session.id, user "first", now) |> ignore

                        store.Queue(session.id, user "queued 1", now, { id = "q1"; digest = "a" })
                        |> ignore

                        store.Queue(session.id, user "queued 2", now, { id = "q2"; digest = "b" })
                        |> ignore

                        store.Append(session.id, assistant [], now) |> ignore

                        Expect.isTrue (store.HasQueued session.id) "queued input waits"
                        Expect.hasLength (store.Path session.id) 2 "queued input is not in the path"

                        let attached = store.AttachQueued session.id
                        Expect.equal (bodies attached) [ user "queued 1"; user "queued 2" ] "arrival order"

                        Expect.equal
                            (bodies (store.Path session.id))
                            [ user "first"; assistant []; user "queued 1"; user "queued 2" ]
                            "attached after the head"

                        Expect.isFalse (store.HasQueued session.id) "nothing left")

                testCase "moving the head branches the tree without losing messages"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let first = store.Append(session.id, user "one", now)
                        store.Append(session.id, user "two", now) |> ignore
                        store.MoveHead(session.id, Some first.id)
                        store.Append(session.id, user "edited", now) |> ignore

                        Expect.equal (bodies (store.Path session.id)) [ user "one"; user "edited" ] "new branch"
                        Expect.equal (store.Messages session.id).Count 3 "old branch retained")

                testCase "a chosen Session ID is kept and the log carries sequences and queued flags"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, Some(SessionId "chosen"))
                        Expect.equal session.id (SessionId "chosen") "chosen ID"

                        Expect.isError
                            (store.CreateSession(settings, None, None, now, SessionId "../x"))
                            "an ID that is not a plain file name is refused"

                        Expect.isError
                            (store.CreateSession(settings, None, None, now, SessionId "chosen"))
                            "a used ID is refused"

                        let first = store.Append(session.id, user "one", now)
                        let queued = store.Queue(session.id, user "later", now)
                        let log = store.Log session.id

                        Expect.equal (log |> List.map _.message.id) [ first.id; queued.id ] "arrival order"
                        Expect.equal (log |> List.map _.queued) [ false; true ] "queued flag"
                        Expect.isTrue (log[0].sequence < log[1].sequence) "sequences increase"
                        store.AttachQueued session.id |> ignore

                        Expect.isFalse
                            (store.Log session.id |> List.exists _.queued)
                            "attached input keeps its sequence without the flag")

                testCase "two hosts share a store but only one owns a root at a time"
                <| fun () ->
                    withDirectory (fun directory ->
                        use hostA = Store.Open directory
                        use hostB = Store.Open directory
                        let root = created hostA (settings, None, None, now, None)
                        let other = created hostB (settings, None, None, now, None)

                        let owned = Ownership.TryClaim(hostA, root.id)
                        Expect.isSome owned "first host claims"
                        Expect.isNone (Ownership.TryClaim(hostB, root.id)) "second host is refused"

                        Expect.isSome
                            (Ownership.TryClaim(hostB, other.id)
                             |> Option.map (fun o -> (o :> IDisposable).Dispose()))
                            "other roots stay free"

                        hostA.Append(root.id, user "from A", now) |> ignore

                        Expect.equal
                            (bodies (hostB.Path root.id))
                            [ user "from A" ]
                            "other hosts read appended messages"

                        (owned.Value :> IDisposable).Dispose()
                        use taken = (Ownership.TryClaim(hostB, root.id)).Value
                        Expect.equal taken.Root root.id "released ownership can be claimed")

                testCase "recovery settles interrupted tasks without replaying them"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        store.Append(session.id, user "go", now) |> ignore

                        store.Append(session.id, assistant [ call "bg"; call "running"; call "waiting" ], now)
                        |> ignore

                        let background = store.CreateTask(session.id, call "bg", TaskState.Running)
                        store.SetTaskState(background.id, TaskState.Running, now) |> ignore

                        store.Append(
                            session.id,
                            MessageBody.Result("bg", TaskReply.Started(background.id, background.output)),
                            now
                        )
                        |> ignore

                        let running = store.CreateTask(session.id, call "running", TaskState.Running)
                        store.CreateTask(session.id, call "waiting", TaskState.Waiting) |> ignore

                        Recovery.recover store [ session ] now

                        let path = bodies (store.Path session.id)

                        Expect.contains
                            path
                            (MessageBody.Result(
                                "running",
                                TaskReply.Finished(Outcome.Unknown "The host stopped before this task finished.")
                            ))
                            "unpaired running call is unknown"

                        Expect.contains
                            path
                            (MessageBody.Result("waiting", TaskReply.Finished Outcome.Cancelled))
                            "unpaired waiting call is cancelled"

                        Expect.contains
                            path
                            (MessageBody.Input(
                                Source.Task background.id,
                                [ Part.Text "The host stopped before this task finished." ]
                            ))
                            "started background task notifies"

                        Expect.isTrue
                            (store.Tasks session.id
                             |> List.forall (fun task ->
                                 match task.state with
                                 | TaskState.Done _ -> true
                                 | _ -> false))
                            "every task is settled"

                        Expect.equal
                            (store.Task running.id).Value.state
                            (TaskState.Done(Outcome.Unknown "The host stopped before this task finished."))
                            "running task record")

                testCase "deleting a Session removes its descendants and files"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, None, now, None)
                        let child = created store (settings, Some root.id, None, now, None)
                        let keep = created store (settings, None, None, now, None)
                        Expect.equal child.root root.id "child shares the root"
                        store.Append(child.id, user "child", now) |> ignore
                        store.CreateTask(child.id, call "c", TaskState.Pending) |> ignore
                        let files = store.SessionDirectory child.id
                        Directory.CreateDirectory files |> ignore

                        store.Delete root.id

                        Expect.isNone (store.Session root.id) "root removed"
                        Expect.isNone (store.Session child.id) "child removed"
                        Expect.isFalse (Directory.Exists files) "files removed"
                        Expect.isSome (store.Session keep.id) "other Sessions remain")

                testCase "a store with another schema version is rejected unchanged"
                <| fun () ->
                    withDirectory (fun directory ->
                        (Store.Open directory :> IDisposable).Dispose()

                        do
                            let database = Path.Combine(directory, "agent.sqlite")
                            use connection = new SqliteConnection("Data Source=" + database + ";Pooling=False")

                            connection.Open()
                            use command = connection.CreateCommand()
                            command.CommandText <- "PRAGMA user_version = 99;"
                            command.ExecuteNonQuery() |> ignore

                        Expect.throwsT<InvalidDataException>
                            (fun () -> (Store.Open directory :> IDisposable).Dispose())
                            "rejected") ] ]
