module Galatea.Agent.StoreTests

open System
open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent

let private now = DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero)

let private settings =
    { providerProfile = None
      instructions = None
      model = "m"
      effort = None
      directory = "/work"
      tools = Set.ofList [ "read"; "shell" ]
      mode = PermissionMode.Ask }

let private temporaryDirectory () =
    Path.Combine(Path.GetTempPath(), "galatea-agent-" + Guid.NewGuid().ToString("N"))

let private cleanDirectory directory =
    SqliteConnection.ClearAllPools()

    if Directory.Exists directory then
        Directory.Delete(directory, true)

let private withDirectory (body: string -> unit) =
    let directory = temporaryDirectory ()

    try
        body directory
    finally
        cleanDirectory directory

let private invalidateBody directory (MessageId id) =
    let database = Path.Combine(directory, "agent.sqlite")
    use connection = new SqliteConnection($"Data Source=%s{database};Pooling=False")
    connection.Open()
    use command = connection.CreateCommand()
    command.CommandText <- "UPDATE messages SET body = 'invalid JSON' WHERE id = @id;"
    command.Parameters.AddWithValue("@id", id) |> ignore
    command.ExecuteNonQuery() |> ignore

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

let private issueTask (store: Store) session toolCall state =
    let turn = store.Append(session, assistant [ toolCall ], now).message.id
    store.CreateTask(session, toolCall, state, turn)

let private created (store: Store) (settings, parent, title, now, id) =
    match store.CreateSession(settings, parent, title, now, ?id = id) with
    | Ok session -> session
    | Error message -> failtest message

let private allMessages =
    { sessionFilter = fun _ -> true
      includeClosed = true
      rootsOnly = false
      kinds = None
      errorsOnly = false
      since = None
      until = None
      query = "" }

let runHotWalWriter directory =
    use store = Store.Open directory
    let session = SessionId "hot-wal"
    store.Append(session, user "only in WAL", now) |> ignore
    Environment.Exit 0
    0

let private storageRegressions =
    [ testCaseTask "backup includes a committed hot WAL after the writer exits"
      <| fun () ->
          task {
              let root = temporaryDirectory ()
              let directory = Path.Combine(root, "source")
              let backup = Path.Combine(root, "backup")
              let session = SessionId "hot-wal"

              try
                  do
                      use store = Store.Open directory
                      created store (settings, None, None, now, Some session) |> ignore

                  let start = ProcessStartInfo("dotnet", UseShellExecute = false)
                  start.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location)
                  start.ArgumentList.Add "--write-hot-wal"
                  start.ArgumentList.Add directory
                  use writer = new Process(StartInfo = start)
                  Expect.isTrue (writer.Start()) "the crash fixture starts"

                  try
                      do! writer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds 10.)
                  finally
                      if not writer.HasExited then
                          writer.Kill(entireProcessTree = true)

                  Expect.equal writer.ExitCode 0 "the subprocess committed before exiting without closing SQLite"
                  let db = Path.Combine(directory, "agent.sqlite")
                  Expect.isTrue (File.Exists(db + "-wal")) "the crashed writer left a WAL"

                  do
                      use immutable =
                          new SqliteConnection($"Data Source=file:%s{db}?immutable=1;Mode=ReadOnly;Pooling=False")

                      immutable.Open()
                      use command = immutable.CreateCommand()
                      command.CommandText <- "SELECT count(*) FROM messages;"
                      Expect.equal (command.ExecuteScalar() :?> int64) 0L "the base file lacks the WAL row"

                  File.Delete(db + "-shm")
                  Backup.create directory backup |> Result.defaultWith failtest
                  use saved = Store.Open backup
                  Expect.equal (bodies (saved.Path session)) [ user "only in WAL" ] "backup includes the WAL commit"
              finally
                  cleanDirectory root
          }

      testCase "rewind accepts only attached messages owned by the target Session"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let root = created store (settings, None, None, now, None)
              let other = created store (settings, None, None, now, None)
              let attached = store.Append(root.id, user "kept", now).message.id
              let foreign = store.Append(other.id, user "foreign", now).message.id

              let pending =
                  (store.Queue(root.id, user "queued", now) |> Result.defaultWith failtest).message.id

              let before = store.Log root.id

              let model _ =
                  failtest "invalid rewind cannot call the model"

              use host = new Host(store, HostConfig.defaults model [])

              for id in [ foreign; pending; MessageId "missing" ] do
                  Expect.isError (host.Rewind(root.id, Some id)) "Host rejects the invalid target"

                  Expect.throwsT<ArgumentException>
                      (fun () -> store.MoveHead(root.id, Some id, detachQueued = [ pending ]))
                      "Store independently rejects the invalid target"

              Expect.equal (store.Log root.id) before "invalid rewind did not detach queued input"
              Expect.equal (store.Session root.id |> Option.bind _.head) (Some attached) "the original head is intact")

      testCase "a rolled back deletion leaves the subtree files present"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let root = created store (settings, None, None, now, Some(SessionId "root"))
              let child = created store (settings, Some root.id, None, now, None)
              let leaf = created store (settings, Some child.id, None, now, None)

              for session in [ root; child; leaf ] do
                  let folder = store.SessionDirectory session.id
                  Directory.CreateDirectory folder |> ignore
                  File.WriteAllText(Path.Combine(folder, "keep.txt"), "keep")
                  store.Append(session.id, user "keep", now) |> ignore

              let db = Path.Combine(directory, "agent.sqlite")
              use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
              connection.Open()
              use command = connection.CreateCommand()

              command.CommandText <-
                  """CREATE TRIGGER refuse_delete BEFORE DELETE ON sessions
                     WHEN OLD.id = 'root' BEGIN SELECT RAISE(ABORT, 'refuse'); END;"""

              command.ExecuteNonQuery() |> ignore
              Expect.throwsT<SqliteException> (fun () -> store.Delete root.id |> ignore) "the final delete failed"

              for session in [ root; child; leaf ] do
                  Expect.isSome (store.Session session.id) "every row survived the rollback"
                  Expect.equal (bodies (store.Path session.id)) [ user "keep" ] "each transcript is intact"

                  Expect.isTrue
                      (File.Exists(Path.Combine(store.SessionDirectory session.id, "keep.txt")))
                      "each file survived the rollback"

              command.CommandText <- "DROP TRIGGER refuse_delete;"
              command.ExecuteNonQuery() |> ignore

              let deleted = store.DeleteRows root.id
              Expect.equal deleted [ root.id; child.id; leaf.id ] "descendant rows can be removed with foreign keys on"
              Expect.isNone (store.Session leaf.id) "the row deletion has committed"
              Expect.isTrue (Directory.Exists(store.SessionDirectory leaf.id)) "file cleanup is independent"

              Expect.isError
                  (store.CreateSession(settings, None, None, now, root.id))
                  "IDs remain reserved during cleanup"

              created store (settings, None, None, now, None) |> ignore
              store.DeleteDirectories deleted
              Expect.isFalse (Directory.Exists(store.SessionDirectory leaf.id)) "files are then removed")

      testCase "a failed root or child spend update rolls back both charges"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let root = created store (settings, None, None, now, None)
              let child = created store (settings, Some root.id, None, now, None)

              let db = Path.Combine(directory, "agent.sqlite")
              use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
              connection.Open()
              use command = connection.CreateCommand()

              command.CommandText <-
                  """CREATE TRIGGER refuse_second_charge BEFORE UPDATE OF spent ON sessions
                     WHEN EXISTS(SELECT 1 FROM sessions WHERE json_extract(spent, '$.input') <> 0)
                     BEGIN SELECT RAISE(ABORT, 'refuse'); END;"""

              command.ExecuteNonQuery() |> ignore

              let usage =
                  { Usage.zero with
                      input = 123L
                      output = 45L }

              let spent id = store.Session id |> Option.map _.spent
              Expect.throwsT<SqliteException> (fun () -> store.AddSpend(child.id, usage)) "the second update fails"
              Expect.equal (spent child.id, spent root.id) (Some Usage.zero, Some Usage.zero) "neither charge leaked"

              command.CommandText <- "DROP TRIGGER refuse_second_charge;"
              command.ExecuteNonQuery() |> ignore

              store.AddSpend(child.id, usage)
              Expect.equal (spent child.id, spent root.id) (Some usage, Some usage) "both charges commit"
              store.AddSpend(root.id, usage)
              Expect.equal (spent root.id) (Some(Usage.add usage usage)) "the root is charged once for its own usage")

      testCase "a fresh Session store has the schema v1 columns and indexes"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory

              let db = Path.Combine(directory, "agent.sqlite")
              use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
              connection.Open()
              use command = connection.CreateCommand()

              command.CommandText <- "PRAGMA user_version;"
              Expect.equal (command.ExecuteScalar() :?> int64) 1L "a fresh database has schema v1"

              let names sql =
                  command.CommandText <- sql
                  use reader = command.ExecuteReader()

                  [ while reader.Read() do
                        reader.GetString 0 ]

              Expect.equal
                  (names "SELECT name FROM pragma_table_info('sessions') ORDER BY cid;")
                  [ "id"
                    "parent_id"
                    "root_id"
                    "title"
                    "selector"
                    "head_id"
                    "settings"
                    "spent"
                    "budget"
                    "closed"
                    "created_at"
                    "needs_recovery"
                    "last_activity_at"
                    "workspace_write"
                    "first_user_id" ]
                  "Session columns"

              Expect.equal
                  (names "SELECT name FROM pragma_table_info('messages') ORDER BY cid;")
                  [ "seq"
                    "id"
                    "session_id"
                    "parent_id"
                    "client_id"
                    "client_digest"
                    "origin_id"
                    "queued"
                    "kind"
                    "has_error"
                    "body"
                    "created_at"
                    "first_user_id"
                    "last_background_id"
                    "background_task_id" ]
                  "message columns"

              Expect.equal
                  (names "SELECT name FROM pragma_table_info('tasks') ORDER BY cid;")
                  [ "id"
                    "session_id"
                    "turn_id"
                    "call_id"
                    "name"
                    "arguments"
                    "state"
                    "done"
                    "output"
                    "started_at"
                    "finished_at" ]
                  "task columns"

              command.CommandText <- """SELECT "notnull" FROM pragma_table_info('tasks') WHERE name = 'turn_id';"""
              Expect.equal (command.ExecuteScalar() :?> int64) 1L "a task requires an issuing turn"

              Expect.equal
                  (names "SELECT name FROM sqlite_schema WHERE type = 'index' AND sql IS NOT NULL ORDER BY name;")
                  [ "messages_queued_user"
                    "messages_session"
                    "messages_session_queued"
                    "messages_session_time"
                    "sessions_activity"
                    "sessions_open_roots"
                    "sessions_parent"
                    "sessions_recovery"
                    "tasks_session"
                    "tasks_unfinished" ]
                  "explicit indexes"

              Expect.equal
                  (names "SELECT name FROM pragma_table_info('messages_fts') ORDER BY cid;")
                  [ "body_text" ]
                  "full-text index columns") ]

let tests =
    testList
        "store"
        [ testList "regressions/integration" storageRegressions
          testList
              "integration"
              [ testCase "targeted record reads preserve visibility and load only the named call's outcome"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let opening = store.Append(session.id, user "unrelated", now)
                        let request = call "target"
                        let turn = store.Append(session.id, assistant [ request ], now)
                        let outcome = Outcome.Returned [ Part.Text "returned" ]

                        store.Append(session.id, MessageBody.Result(request.id, TaskReply.Finished outcome), now)
                        |> ignore

                        let queued =
                            store.Queue(session.id, user "draft", now) |> Result.defaultWith failwith

                        invalidateBody directory opening.message.id

                        Expect.equal
                            (store.ReadRecord(session.id, turn.message.id, callId = request.id))
                            (Some(turn, Some outcome))
                            "read only the requested record and its result"

                        Expect.equal
                            (store.ReadRecord(session.id, queued.message.id))
                            (Some(queued, None))
                            "queued draft"

                        store.MoveHead(session.id, Some opening.message.id) |> ignore
                        Expect.isNone (store.ReadRecord(session.id, turn.message.id)) "a rewound record is unavailable")

                testCaseTask "WAL readers hold a snapshot while the same Store commits writes"
                <| fun () ->
                    task {
                        let directory = temporaryDirectory ()
                        let timeout = TimeSpan.FromSeconds 5.

                        let reading =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let resume =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        try
                            use store = Store.Open directory
                            let session = created store (settings, None, None, now, None)
                            let first = store.Append(session.id, user "first", now).message

                            let reader =
                                Task.Run(fun () ->
                                    store.SearchMessages(
                                        allMessages,
                                        (fun message ->
                                            reading.TrySetResult() |> ignore
                                            resume.Task.WaitAsync(timeout + timeout).GetAwaiter().GetResult()
                                            Some message.id),
                                        10
                                    ))

                            try
                                do! reading.Task.WaitAsync timeout

                                let writer =
                                    Task.Run(fun () ->
                                        let next =
                                            store
                                                .Append(session.id, assistant [ call "next" ], now.AddSeconds 1.)
                                                .message

                                        let pending =
                                            store.CreateTask(session.id, call "next", TaskState.Pending, next.id)

                                        next, pending)

                                let! next, pending = writer.WaitAsync timeout
                                resume.SetResult()
                                let! held, more = reader.WaitAsync timeout

                                Expect.equal
                                    (held |> List.map (fun (_, _, id) -> id))
                                    [ first.id ]
                                    "the held snapshot is stable"

                                Expect.isFalse more "the held snapshot has only one message"

                                let summary = store.ObserveSummaries() |> List.exactlyOne
                                Expect.equal summary.session.head (Some next.id) "a new metadata read sees the append"
                                Expect.equal summary.unfinishedTasks [ pending ] "a new metadata read sees the task"

                                let hits, _ =
                                    store.SearchMessages(allMessages, (fun message -> Some message.id), 10)

                                Expect.equal
                                    (hits |> List.map (fun (_, _, id) -> id))
                                    [ next.id; first.id ]
                                    "a new search sees the append"
                            finally
                                resume.TrySetResult() |> ignore
                        finally
                            cleanDirectory directory
                    }

                testCase "only unfinished tasks in open Sessions keep the host busy"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory

                        let model _ : ModelAdapter = failtest "no model request is expected"
                        use host = new Host(store, HostConfig.defaults model [])
                        let root = host.CreateSession settings |> Result.defaultWith failtest
                        let child = created store (settings, Some root.id, None, now, None)
                        let closed = created store (settings, Some root.id, None, now, None)

                        let closedTurn =
                            store.Append(closed.id, assistant [ call "closed" ], now).message.id

                        store.CloseSessions [ closed.id ]

                        store.CreateTask(closed.id, call "closed", TaskState.Pending, closedTurn)
                        |> ignore

                        let doneState = TaskState.Done(Outcome.Returned [])
                        issueTask store root.id (call "done") doneState |> ignore

                        Expect.isFalse (store.HasUnfinishedTasks()) "closed and done tasks are ignored"
                        Expect.isFalse (host.Busy()) "the host ignores those tasks"

                        let task = issueTask store child.id (call "child") TaskState.Pending

                        for state in
                            [ TaskState.Pending
                              TaskState.Running
                              TaskState.WaitingForPermission child.settings.directory
                              TaskState.WaitingForAnswer ] do
                            store.SetTaskState(task.id, state, now) |> ignore
                            Expect.isTrue (store.HasUnfinishedTasks()) "the child has unfinished work"
                            Expect.isTrue (host.Busy()) ("the host is busy for " + string<TaskState> state)

                        store.SetTaskState(task.id, doneState, now) |> ignore
                        Expect.isFalse (store.HasUnfinishedTasks()) "settled tasks are ignored"
                        Expect.isFalse (host.Busy()) "the host is idle after settlement")

                testCase "appended messages form the active path and round-trip every body"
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

                        let first =
                            store.Queue(session.id, user "once", now, client) |> Result.defaultWith failtest

                        let again =
                            store.Queue(session.id, user "once", now, client) |> Result.defaultWith failtest

                        Expect.equal again first "same stored message and sequence"

                        match store.Received(session.id, "client-1") with
                        | Some(stored, digest) ->
                            Expect.equal stored first "received by identity"
                            Expect.equal digest (Some "d1") "digest recorded"
                        | None -> failtest "the request identity was not recorded"

                        Expect.isNone (store.Received(session.id, "other")) "unknown identity"
                        Expect.hasLength (store.AttachQueued session.id) 1 "admitted once"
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

                        Expect.equal
                            (bodies (List.map _.message attached))
                            [ user "queued 1"; user "queued 2" ]
                            "arrival order"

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
                        store.MoveHead(session.id, Some first.message.id)
                        store.Append(session.id, user "edited", now) |> ignore

                        Expect.equal (bodies (store.Path session.id)) [ user "one"; user "edited" ] "new branch"
                        Expect.equal (store.Messages session.id).Count 3 "old branch retained")

                testCase "branch membership follows the head through parents"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let other = created store (settings, None, None, now, None)
                        let first = store.Append(session.id, user "one", now).message.id
                        let abandoned = store.Append(session.id, user "two", now).message.id
                        store.MoveHead(session.id, Some first)
                        let head = store.Append(session.id, user "edited", now).message.id
                        let foreign = store.Append(other.id, user "elsewhere", now).message.id

                        let queued =
                            store.Queue(session.id, user "later", now) |> Result.defaultWith failtest

                        Expect.isTrue (store.IsOnBranch(session.id, head)) "the head is on the branch"
                        Expect.isTrue (store.IsOnBranch(session.id, first)) "the head's parent is on the branch"
                        Expect.isFalse (store.IsOnBranch(session.id, abandoned)) "the abandoned branch is excluded"
                        Expect.isFalse (store.IsOnBranch(session.id, foreign)) "another Session's message is excluded"
                        Expect.isFalse (store.IsOnBranch(session.id, queued.message.id)) "queued input is excluded"
                        store.MoveHead(session.id, None)
                        Expect.isFalse (store.IsOnBranch(session.id, first)) "an empty branch has no members")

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

                        let queued =
                            store.Queue(session.id, user "later", now) |> Result.defaultWith failtest

                        let log = store.Log session.id

                        Expect.equal log [ first; queued ] "insertions return the same sequences and flags as the log"
                        Expect.equal (log |> List.map _.queued) [ false; true ] "queued flag"
                        Expect.isTrue (log[0].sequence < log[1].sequence) "sequences increase"
                        let attached = store.AttachQueued session.id |> List.exactlyOne
                        Expect.equal attached.sequence queued.sequence "attaching input keeps its sequence"
                        Expect.equal attached.message.parent (Some first.message.id) "input follows the prior head"
                        Expect.isFalse attached.queued "attached input clears its flag"
                        Expect.equal (store.Log session.id) [ first; attached ] "the attached record matches the log")

                testCaseTask "observing a Session keeps the log and tasks consistent while queued input attaches"
                <| fun () ->
                    task {
                        let directory = temporaryDirectory ()

                        try
                            use writer = Store.Open directory
                            use reader = Store.Open directory
                            let session = created writer (settings, None, None, now, None)
                            let issued = writer.Append(session.id, assistant [ call "pending" ], now)

                            let record =
                                writer.CreateTask(session.id, call "pending", TaskState.Pending, issued.message.id)

                            let current = writer.Session session.id |> Option.get

                            let queued =
                                writer.Queue(session.id, user "first", now) |> Result.defaultWith failtest

                            Expect.isNone (reader.Observe(SessionId "missing")) "a missing Session has no snapshot"

                            Expect.equal
                                (reader.Observe session.id)
                                (Some(current, [ issued; queued ], [ record ]))
                                "the first input is visible before it attaches"

                            let start =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let writing =
                                task {
                                    do! start.Task
                                    writer.AttachQueued session.id |> ignore

                                    for _ in 2..64 do
                                        writer.Queue(session.id, user "next", now)
                                        |> Result.defaultWith failtest
                                        |> ignore

                                        writer.AttachQueued session.id |> ignore
                                }

                            let observe () =
                                let current, log, tasks = reader.Observe(session.id) |> Option.get

                                let head =
                                    log
                                    |> List.tryFindBack (fun stored -> not stored.queued)
                                    |> Option.map _.message.id

                                Expect.equal current.head head "the head is the latest attached input in this snapshot"
                                Expect.equal tasks [ record ] "the Session's task is visible throughout"
                                log

                            let reading =
                                task {
                                    start.SetResult()

                                    for _ in 1..256 do
                                        observe () |> ignore
                                }

                            let! _ = Task.WhenAll [| writing; reading |]
                            let log = observe ()
                            Expect.hasLength log 65 "the final snapshot includes the issuing turn and every input"
                            Expect.isFalse (List.exists _.queued log) "all inputs are attached"
                        finally
                            cleanDirectory directory
                    }

                testCase "read methods see committed data while another connection holds the writer lock"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, Some "committed", now, None)
                        let message = store.Append(root.id, assistant [ call "pending" ], now)
                        let client = { id = "receipt"; digest = "digest" }

                        let queued =
                            store.Queue(root.id, user "queued", now, client) |> Result.defaultWith failtest

                        let record =
                            store.CreateTask(root.id, call "pending", TaskState.Pending, message.message.id)

                        let database = Path.Combine(directory, "agent.sqlite")
                        use writer = new SqliteConnection($"Data Source=%s{database};Pooling=False")
                        writer.Open()
                        use transaction = writer.BeginTransaction(deferred = false)
                        use change = writer.CreateCommand()
                        change.Transaction <- transaction
                        change.CommandText <- "UPDATE sessions SET title = 'uncommitted';"
                        change.ExecuteNonQuery() |> ignore

                        Expect.equal ((store.Session root.id).Value.title) root.title "session sees committed title"

                        Expect.equal
                            (store.Sessions() |> List.map _.title)
                            [ root.title ]
                            "sessions see committed title"

                        Expect.isTrue (store.HasQueued root.id) "queued message is visible"

                        Expect.equal
                            (store.Messages root.id)
                            (Map.ofList [ message.message.id, message.message ])
                            "messages are visible"

                        Expect.equal (store.Path root.id) [ message.message ] "path is visible"
                        Expect.equal (store.LatestSequence root.id) queued.sequence "latest sequence is visible"
                        Expect.equal (store.Log root.id) [ message; queued ] "log is visible"
                        Expect.equal (store.Task record.id) (Some record) "task is visible"
                        Expect.equal (store.Tasks root.id) [ record ] "tasks are visible"

                        Expect.equal
                            (store.Received(root.id, client.id))
                            (Some(queued, Some client.digest))
                            "receipt is visible")

                testCase "recovery settles interrupted tasks without replaying them"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        store.Append(session.id, user "go", now) |> ignore

                        let issued =
                            store
                                .Append(session.id, assistant [ call "bg"; call "running"; call "waiting" ], now)
                                .message.id

                        let background = store.CreateTask(session.id, call "bg", TaskState.Running, issued)
                        store.SetTaskState(background.id, TaskState.Running, now) |> ignore

                        store.Append(
                            session.id,
                            MessageBody.Result("bg", TaskReply.Started(background.id, background.output)),
                            now
                        )
                        |> ignore

                        let running =
                            store.CreateTask(session.id, call "running", TaskState.Running, issued)

                        store.CreateTask(
                            session.id,
                            call "waiting",
                            TaskState.WaitingForPermission settings.directory,
                            issued
                        )
                        |> ignore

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

                testCase "recovery keeps completed outcomes and reports only missing background results"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)

                        let result =
                            Outcome.Returned [ Part.Text "done"; Part.Saved(FileRef "results/file", "preview") ]

                        let issued =
                            store.Append(session.id, assistant [ call "bg"; call "queued" ], now).message.id

                        let background =
                            store.CreateTask(session.id, call "bg", TaskState.Done result, issued)

                        let queued =
                            store.CreateTask(session.id, call "queued", TaskState.Done result, issued)

                        for task in [ background; queued ] do
                            store.Append(
                                session.id,
                                MessageBody.Result(task.callId, TaskReply.Started(task.id, task.output)),
                                now
                            )
                            |> ignore

                        store.Queue(
                            session.id,
                            MessageBody.Input(Source.Task queued.id, [ Part.Text "already queued" ]),
                            now
                        )
                        |> ignore

                        store.Append(session.id, MessageBody.Summary "past background handles", now)
                        |> ignore

                        let inlineTask = issueTask store session.id (call "latest") TaskState.Running
                        store.SetTaskState(inlineTask.id, TaskState.Done result, now) |> ignore

                        Recovery.recover store [ session ] now
                        let path = bodies (store.Path session.id)
                        Recovery.recover store [ session ] now
                        Expect.equal (bodies (store.Path session.id)) path "recovery is idempotent"

                        Expect.contains
                            path
                            (MessageBody.Result("latest", TaskReply.Finished result))
                            "real inline result"

                        Expect.contains
                            path
                            (MessageBody.Input(Source.Task background.id, Loop.describeOutcome background result))
                            "real background result including saved references"

                        Expect.isFalse
                            (path
                             |> List.exists (function
                                 | MessageBody.Input(Source.Task id, _) -> id = queued.id
                                 | _ -> false))
                            "the already queued notification is not duplicated"

                        Expect.equal
                            (store.Task inlineTask.id).Value.finishedAt
                            (Some now)
                            "finished timestamp is retained")

                testCase "compaction preserves the initiating turn of copied agent input"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let parent = created store (settings, None, None, now, None)
                        let origin = store.Append(parent.id, assistant [], now).message.id

                        let child =
                            store.CreateAgentSession(settings, parent.id, origin, "child work", now, false)
                            |> Result.defaultWith failtest

                        let input = store.AttachQueued child.id |> List.exactlyOne
                        store.AppendSummary(child.id, None, "summary", [ input.message ], now) |> ignore
                        let copied = store.Path child.id |> List.last

                        Expect.notEqual copied.id input.message.id "compaction creates a new message"

                        Expect.equal
                            copied.body
                            input.message.body
                            "The copied input retains the agent source and prompt."

                        Expect.contains
                            (store.AgentInputs child.id
                             |> List.map (fun (input, origin) -> input.message.id, origin))
                            (copied.id, Some origin)
                            "the copied input still names the parent turn")

                testCase "recovery preserves the right outcome when the provider reuses a call ID"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let reused = call "reused"
                        let previous = Outcome.Returned [ Part.Text "old result" ]
                        let current = Outcome.Returned [ Part.Text "new result" ]

                        let first = store.Append(session.id, assistant [ reused ], now).message.id

                        store.CreateTask(session.id, reused, TaskState.Done previous, turn = first)
                        |> ignore

                        store.Append(session.id, MessageBody.Result(reused.id, TaskReply.Finished previous), now)
                        |> ignore

                        store.Append(session.id, assistant [ reused ], now) |> ignore
                        Recovery.recover store [ session ] now

                        Expect.equal
                            (store.Path session.id |> List.last |> _.body)
                            (MessageBody.Result(reused.id, TaskReply.Finished Outcome.Cancelled))
                            "the second call never started"

                        let third = store.Append(session.id, assistant [ reused ], now).message.id

                        store.CreateTask(session.id, reused, TaskState.Done current, turn = third)
                        |> ignore

                        Recovery.recover store [ session ] now

                        Expect.equal
                            (store.Path session.id |> List.last |> _.body)
                            (MessageBody.Result(reused.id, TaskReply.Finished current))
                            "the third call finished before its result was paired")

                testCase "recovery rolls back task settlement and results when a notice fails to write"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let running = issueTask store session.id (call "running") TaskState.Running
                        let before = store.Path session.id

                        use db =
                            new SqliteConnection(
                                SqliteConnectionStringBuilder(
                                    DataSource = Path.Combine(directory, "agent.sqlite"),
                                    Pooling = false
                                )
                                    .ToString()
                            )

                        db.Open()
                        use command = db.CreateCommand()

                        command.CommandText <-
                            """CREATE TRIGGER refuse_notice BEFORE INSERT ON messages
                               WHEN instr(NEW.body, 'recovery notice') > 0
                               BEGIN SELECT RAISE(ABORT, 'recovery write refused'); END;"""

                        command.ExecuteNonQuery() |> ignore

                        let plan =
                            { settle = [ running.id, Outcome.Unknown Recovery.interrupted ]
                              results = [ "running", TaskReply.Finished(Outcome.Unknown Recovery.interrupted) ]
                              notices = [ running.id, [ Part.Text "recovery notice" ] ] }

                        Expect.throwsT<SqliteException>
                            (fun () -> Recovery.apply store session.id plan now)
                            "notice write fails"

                        Expect.equal (store.Task running.id).Value.state TaskState.Running "settlement rolled back"
                        Expect.equal (store.Path session.id) before "inserted result and head update rolled back"
                        Expect.hasLength (store.Log session.id) before.Length "no detached result remains"

                        command.CommandText <- "DROP TRIGGER refuse_notice;"
                        command.ExecuteNonQuery() |> ignore
                        Recovery.apply store session.id plan now
                        Expect.hasLength (store.Path session.id) (before.Length + 2) "retry commits both messages"

                        Expect.equal
                            (store.Task running.id).Value.state
                            (TaskState.Done(Outcome.Unknown Recovery.interrupted))
                            "retry settles task")

                testCase "recovery pairs a queued background report with its original handle"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)

                        let issued =
                            store.Append(session.id, assistant [ call "work"; call "prompt" ], now).message

                        let background =
                            store.CreateTask(session.id, call "work", TaskState.Done(Outcome.Returned []), issued.id)

                        let waiting =
                            store.CreateTask(session.id, call "prompt", TaskState.WaitingForAnswer, issued.id)

                        let report = MessageBody.Input(Source.Task background.id, [ Part.Text "completed" ])
                        store.Queue(session.id, report, now) |> Result.defaultWith failtest |> ignore

                        Recovery.recover store (store.RecoveryCandidates()) now
                        store.AttachQueued session.id |> ignore

                        Expect.equal
                            (store.Path session.id |> List.map _.body)
                            [ issued.body
                              MessageBody.Result("work", TaskReply.Started(background.id, background.output))
                              MessageBody.Result("prompt", TaskReply.Finished Outcome.Cancelled)
                              report ]
                            "the handle and its single report are preserved in order"

                        Expect.equal
                            (store.Task waiting.id).Value.state
                            (TaskState.Done Outcome.Cancelled)
                            "open prompt is cancelled")

                testCase "backup rejects overlapping paths and restores only into absent or empty targets"
                <| fun () ->
                    withDirectory (fun directory ->
                        let source = Path.Combine(directory, "source")

                        let original =
                            use store = Store.Open source
                            let session = created store (settings, None, None, now, None)
                            store.Append(session.id, user "retained", now) |> ignore
                            session.id

                        let nested = Path.Combine(source, "sessions", "backup")

                        for destination in [ source; nested; directory ] do
                            Expect.isError (Backup.create source destination) destination

                        Expect.isFalse (Directory.Exists nested) "overlap is refused before writing"

                        let alias = Path.Combine(directory, "alias")
                        Directory.CreateSymbolicLink(alias, Path.Combine(source, "sessions")) |> ignore
                        let destination = Path.Combine(alias, "backup")
                        Expect.isError (Backup.create source destination) "alias enters the source tree"
                        Expect.isFalse (Directory.Exists destination) "aliased overlap is refused before writing"

                        let backup = Path.Combine(directory, "backup;copy")
                        Expect.isOk (Backup.create source backup) "a sibling backup succeeds"

                        let occupied = Path.Combine(directory, "occupied")
                        Directory.CreateDirectory occupied |> ignore
                        let existing = Path.Combine(occupied, "user-file")
                        File.WriteAllText(existing, "keep")

                        for destination in [ backup; Path.Combine(backup, "restore"); directory; occupied; existing ] do
                            Expect.isError (Backup.restore backup destination) destination

                        Expect.equal (File.ReadAllText existing) "keep" "unrelated contents are intact"

                        Expect.isFalse
                            (File.Exists(Path.Combine(occupied, "store.lock")))
                            "refusal does not create a lock"

                        let fresh = Path.Combine(directory, "fresh")
                        let empty = Path.Combine(directory, "empty")
                        Directory.CreateDirectory empty |> ignore

                        for destination in [ fresh; empty ] do
                            Expect.isOk (Backup.restore backup destination) "restore succeeds"
                            use restored = Store.Open destination
                            Expect.equal (bodies (restored.Path original)) [ user "retained" ] "history was copied")

                testCase "deleting a Session removes its descendants and files"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, None, now, None)
                        let child = created store (settings, Some root.id, None, now, None)
                        let keep = created store (settings, None, None, now, None)
                        Expect.equal child.root root.id "child shares the root"
                        store.Append(child.id, user "child", now) |> ignore
                        issueTask store child.id (call "c") TaskState.Pending |> ignore
                        let files = store.SessionDirectory child.id
                        Directory.CreateDirectory files |> ignore

                        Expect.sequenceEqual (store.Delete root.id) [ root.id; child.id ] "deleted subtree IDs"

                        Expect.isNone (store.Session root.id) "root removed"
                        Expect.isNone (store.Session child.id) "child removed"
                        Expect.isFalse (Directory.Exists files) "files removed"
                        Expect.isSome (store.Session keep.id) "other Sessions remain")

                testCase "only flagged Sessions need recovery and cleanup verifies the active branch"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory

                        let create () =
                            created store (settings, None, None, now, None)

                        let clean, unfinished, unpaired, unreported =
                            create (), create (), create (), create ()

                        let candidates () =
                            store.RecoveryCandidates() |> List.map _.id |> Set.ofList

                        let unusedPlan _ _ =
                            failtest "clean or unfinished Sessions must skip the planner"

                        let cleanTurn = store.Append(clean.id, assistant [], now).message.id
                        store.TryMarkClean(clean.id, unusedPlan)
                        Expect.isEmpty (candidates ()) "a plain assistant turn is clean"

                        let pending = issueTask store unfinished.id (call "pending") TaskState.Pending
                        store.TryMarkClean(unfinished.id, unusedPlan)
                        let issued = store.Append(unpaired.id, assistant [ call "call" ], now).message
                        let finished = Outcome.Returned [ Part.Text "complete" ]

                        let task =
                            issueTask store unreported.id (call "background") (TaskState.Done finished)

                        store.Append(
                            unreported.id,
                            MessageBody.Result(task.callId, TaskReply.Started(task.id, task.output)),
                            now
                        )
                        |> ignore

                        store.TryMarkClean(unpaired.id, Recovery.plan)
                        store.TryMarkClean(unreported.id, Recovery.plan)

                        Expect.equal
                            (candidates ())
                            (Set.ofList [ unfinished.id; unpaired.id; unreported.id ])
                            "each cause independently marks its Session dirty"

                        store.Queue(unreported.id, MessageBody.Input(Source.Task task.id, []), now)
                        |> Result.defaultWith failtest
                        |> ignore

                        store.TryMarkClean(unreported.id, Recovery.plan)
                        Expect.isFalse ((candidates ()).Contains unreported.id) "a queued report is sufficient"

                        let recoveredAt = now.AddSeconds 1.
                        Recovery.recover store (store.RecoveryCandidates()) recoveredAt
                        Expect.equal (store.Task pending.id).Value.state (TaskState.Done Outcome.Cancelled) "settled"
                        Expect.isEmpty (candidates ()) "a restart has no remaining candidates"

                        let metadata =
                            store.ObserveSummaries() |> List.find (fun row -> row.session.id = unpaired.id)

                        Expect.equal metadata.lastActivityAt recoveredAt "recovery appends advance activity"
                        let abandoned = (store.Session unpaired.id).Value.head.Value
                        store.MoveHead(unpaired.id, Some issued.id)
                        invalidateBody directory abandoned
                        invalidateBody directory cleanTurn
                        Expect.equal (candidates ()) (Set.singleton unpaired.id) "rewind exposed an unpaired call"

                        store.TryMarkClean(unpaired.id, Recovery.plan)
                        Expect.equal (candidates ()) (Set.singleton unpaired.id) "the exposed call still needs pairing"

                        let model _ : ModelAdapter =
                            failtest "startup must not make a model request"

                        use _host = new Host(store, HostConfig.defaults model [])
                        Expect.isEmpty (candidates ()) "startup skipped the clean Session and abandoned message"

                        Expect.equal
                            (store.Path unpaired.id |> List.last |> _.parent)
                            (Some issued.id)
                            "repaired on the active branch")

                testCase "metadata lists preserve compaction and rewind previews and indexed activity"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, None, now, None)
                        let child = created store (settings, Some root.id, None, now, None)
                        let closed = created store (settings, Some child.id, None, now, None)
                        let other = created store (settings, None, None, now, None)
                        Expect.equal (store.DirectChildren root.id) [ child ] "only direct children"
                        Expect.equal (store.Descendants root.id |> Set.ofList) (Set.ofList [ child; closed ]) "subtree"
                        Expect.isEmpty (store.Descendants other.id) "unrelated root has no descendants"

                        let append (session: Session) seconds body =
                            store.Append(session.id, body, now.AddSeconds seconds).message

                        let rows includeClosed =
                            store.ObserveSummaries(includeClosed = includeClosed)

                        let row id =
                            rows true |> List.find (fun item -> item.session.id = id)

                        Expect.equal (row root.id).lastActivityAt now "creation stamps empty Sessions"
                        let first = append root 1. (user "original preview")
                        Expect.isTrue (store.HasObservedMessages root.id) "user input counts as observed"
                        let answer = append root 2. (assistant [ call "wait"; call "done" ])
                        Expect.isTrue (store.HasObservedMessages root.id) "assistant messages count"

                        let latest =
                            store.AppendSummary(root.id, Some answer.id, "summary", [], now.AddSeconds 3.)
                            |> List.exactlyOne

                        Expect.equal
                            (row root.id).firstUserParts
                            (Some [ Part.Text "original preview" ])
                            "compaction preview"

                        Expect.equal (row root.id).lastActivityAt latest.message.at "summary moves activity"

                        append root 4. (user "discarded") |> ignore
                        store.MoveHead(root.id, Some first.id)
                        Expect.equal (row root.id).lastActivityAt first.at "rewind restores activity to the head"

                        Expect.equal
                            (row root.id).firstUserParts
                            (Some [ Part.Text "original preview" ])
                            "rewound preview"

                        store.MoveHead(root.id, None)
                        Expect.isTrue (store.HasObservedMessages root.id) "rewound assistant messages still count"
                        Expect.equal (row root.id).lastActivityAt now "empty rewind restores creation time"
                        Expect.isNone (row root.id).firstUserParts "abandoned input cannot supply a preview"

                        store.Queue(root.id, user "queued preview", now.AddSeconds 5.)
                        |> Result.defaultWith failtest
                        |> ignore

                        let pending =
                            store.CreateTask(root.id, call "wait", TaskState.WaitingForAnswer, answer.id)

                        let doneState = TaskState.Done Outcome.Cancelled
                        store.CreateTask(root.id, call "done", doneState, answer.id) |> ignore
                        Expect.equal (row root.id).unfinishedTasks [ pending ] "only unfinished tasks"

                        Expect.equal
                            (row root.id).firstUserParts
                            (Some [ Part.Text "queued preview" ])
                            "queued preview"

                        store.SetTaskState(pending.id, doneState, now) |> ignore
                        Expect.isEmpty (row root.id).unfinishedTasks "settled tasks leave the unfinished list"

                        store.QueueFromAgent(child.id, answer.id, root.id, "work", now.AddSeconds 4.)
                        |> ignore

                        Expect.equal (row child.id).lastActivityAt (now.AddSeconds 4.) "agent input stamps activity"

                        append closed 6. (user "closed") |> ignore
                        let closedTurn = append closed 7. (assistant [])
                        store.CloseSessions [ closed.id ]
                        invalidateBody directory closedTurn.id

                        Expect.equal
                            (store.ObserveSummaries(includeClosed = false)
                             |> List.map (fun item -> item.session.id))
                            [ root.id; child.id; other.id ]
                            "closed transcripts are never decoded by an open-only snapshot"

                        Expect.equal
                            (rows true |> List.map (fun item -> item.session.id))
                            [ closed.id; root.id; child.id; other.id ]
                            "all rows follow activity, including closed Sessions"

                        Expect.equal
                            (rows false |> List.map (fun item -> item.session.id))
                            [ root.id; child.id; other.id ]
                            "closed Sessions are omitted")

                testCase "trigram search indexes literal visible bodies and applies storage filters"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, None, now, None)
                        let child = created store (settings, Some root.id, None, now, None)

                        let append (s: Session) seconds body =
                            store.Append(s.id, body, now.AddSeconds seconds).message

                        let input =
                            append
                                root
                                1.
                                (user "SocketException (13) \"quoted\" a-b:c* 跨会话检索 ok 查 😀x ꭰꭱꭲ alpha\000beta")

                        let result seconds outcome =
                            append root seconds (MessageBody.Result("call", TaskReply.Finished outcome))

                        let failed = result 2. (Outcome.Failed "SocketException (13)")
                        let denied = result 3. (Outcome.Denied "SocketException (13)")
                        let unknown = result 4. (Outcome.Unknown "SocketException (13)")
                        result 5. Outcome.Cancelled |> ignore
                        let peer = append child 6. (user "SocketException (13)")

                        let search filter =
                            store.SearchMessages(filter, SessionHistory.tryMatchMessage filter.query, 50)
                            |> fst
                            |> List.map (fun (_, message, _) -> message.id)

                        let filter =
                            { allMessages with
                                query = "socketexception (13)" }

                        Expect.equal
                            (search filter)
                            [ peer.id; unknown.id; denied.id; failed.id; input.id ]
                            "arrival order"

                        for literal in [ "\"quoted\""; "a-b:c*"; "跨会话检索"; "ok"; "查"; "😀x"; "ᎠᎡᎢ"; "a\000b"; "beta" ] do
                            Expect.equal (search { filter with query = literal }) [ input.id ] literal

                        Expect.equal
                            (search
                                { filter with
                                    kinds = Some [ MessageKind.User; MessageKind.Assistant ] })
                            [ peer.id; input.id ]
                            "kinds"

                        Expect.equal
                            (search { filter with errorsOnly = true })
                            [ unknown.id; denied.id; failed.id ]
                            "errors"

                        Expect.equal
                            (search { filter with rootsOnly = true })
                            [ unknown.id; denied.id; failed.id; input.id ]
                            "roots"

                        store.MoveHead(root.id, Some input.id)
                        Expect.equal (store.ActiveBranch root.id |> List.map _.id) [ input.id ] "rewound branch"

                        let range =
                            { filter with
                                since = Some(now.AddSeconds(2.).AddTicks(1L))
                                until = Some(now.AddSeconds 4.) }

                        Expect.equal (search range) [ unknown.id; denied.id ] "inclusive dates on abandoned branches"

                        let queued =
                            store.Queue(root.id, user "queued-marker", now) |> Result.defaultWith failtest

                        Expect.isEmpty (search { filter with query = "queued-marker" }) "queued index row is hidden"
                        store.AttachQueued root.id |> ignore

                        Expect.equal
                            (search { filter with query = "queued-marker" })
                            [ queued.message.id ]
                            "attached without reindexing"

                        use connection =
                            new SqliteConnection(
                                "Data Source=" + Path.Combine(directory, "agent.sqlite") + ";Pooling=False"
                            )

                        connection.Open()
                        use command = connection.CreateCommand()
                        let _, sql = MessageSearch.sql filter
                        command.CommandText <- "EXPLAIN QUERY PLAN " + sql
                        command.Parameters.AddWithValue("@sessions", "[]") |> ignore

                        command.Parameters.AddWithValue("@ftsQuery", "\"socketexception (13)\"")
                        |> ignore

                        let plan =
                            use reader = command.ExecuteReader()

                            [ while reader.Read() do
                                  reader.GetString 3 ]

                        Expect.isTrue
                            (plan
                             |> List.exists (fun line ->
                                 line.Contains("messages_fts VIRTUAL TABLE INDEX", StringComparison.Ordinal)))
                            (String.concat "\n" plan)

                        store.Delete root.id |> ignore
                        command.Parameters.Clear()
                        command.CommandText <- "SELECT count(*) FROM messages_fts;"
                        Expect.equal (command.ExecuteScalar() :?> int64) 0L "subtree deletion removed the index rows"
                        Expect.isEmpty (search filter) "deleted messages no longer match")

                testCase "the persisted user preview follows attached, rewound, forked, and compacted branches"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, None, now, None)
                        let child = created store (settings, Some root.id, None, now, None)
                        let fork = created store (settings, None, None, now, None)
                        let before = store.Append(root.id, MessageBody.Notice "before input", now)

                        let preview (session: Session) expected =
                            let summary =
                                store.ObserveSummaries() |> List.find (fun row -> row.session.id = session.id)

                            let active, _ = store.ObserveActive(session.id).Value
                            Expect.equal summary.firstUserParts expected "summary preview"
                            Expect.equal active.firstUserParts expected "active preview"

                        let first = Some [ Part.Text "first" ]
                        let queued = store.Queue(root.id, user "first", now) |> Result.defaultWith failtest
                        preview root first
                        store.AttachQueued root.id |> ignore
                        preview root first

                        let following = store.Append(root.id, user "new branch input", now)

                        store.AppendSummary(root.id, Some queued.message.id, "summary", [ following.message ], now)
                        |> ignore

                        preview root first

                        store.AppendBatch(fork.id, store.ActiveBranch root.id)
                        preview fork first

                        store.MoveHead(root.id, Some before.message.id)
                        preview root None
                        let second = Some [ Part.Text "second" ]

                        store.Queue(root.id, user "second", now)
                        |> Result.defaultWith failtest
                        |> ignore

                        store.AttachQueued root.id |> ignore
                        preview root second

                        store.UpdateSession(root.id, fun current -> { current with closed = true })
                        |> ignore

                        Expect.equal
                            (store.OpenRootSessions() |> List.map _.id)
                            [ fork.id ]
                            "open roots exclude closed roots and children"

                        preview child None

                        use reopened = Store.Open directory

                        Expect.equal
                            (reopened.ObserveActive(root.id).Value |> fst).firstUserParts
                            second
                            "preview persisted")

                testCase "short literal search filters the indexed body before JSON decoding"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let irrelevant = store.Append(session.id, user "unrelated content", now)
                        let matching = store.Append(session.id, user "性能 F# é", now)
                        invalidateBody directory irrelevant.message.id

                        for literal in [ "性"; "性能"; "f#"; "É" ] do
                            let hits, more =
                                store.SearchMessages(
                                    { allMessages with query = literal },
                                    SessionHistory.tryMatchMessage literal,
                                    10
                                )

                            Expect.equal
                                (hits |> List.map (fun (_, message, _) -> message.id))
                                [ matching.message.id ]
                                literal

                            Expect.isFalse more "one indexed candidate")

                testCase "clean marking agrees with full recovery across an older background handle and rewinds"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)

                        let task =
                            issueTask store session.id (call "background") (TaskState.Done Outcome.Cancelled)

                        let started =
                            store.Append(
                                session.id,
                                MessageBody.Result(task.callId, TaskReply.Started(task.id, task.output)),
                                now
                            )

                        let latest = store.Append(session.id, assistant [ call "latest" ], now)

                        let paired =
                            store.Append(
                                session.id,
                                MessageBody.Result("latest", TaskReply.Finished Outcome.Cancelled),
                                now
                            )

                        let compareWithRecovery () =
                            let active = store.ActiveBranch session.id
                            let reports = store.Log session.id |> List.filter _.queued |> List.map _.message
                            let full = Recovery.plan (store.Tasks session.id) (active @ reports)

                            let dirty =
                                not (full.settle.IsEmpty && full.results.IsEmpty && full.notices.IsEmpty)

                            store.TryMarkClean(session.id, Recovery.plan)

                            Expect.equal
                                (store.RecoveryCandidates()
                                 |> List.exists (fun current -> current.id = session.id))
                                dirty
                                "recovery flag matches full plan"

                        compareWithRecovery ()

                        store.Queue(session.id, MessageBody.Input(Source.Task task.id, []), now)
                        |> Result.defaultWith failtest
                        |> ignore

                        compareWithRecovery ()
                        store.AttachQueued session.id |> ignore
                        store.MoveHead(session.id, Some paired.message.id)
                        compareWithRecovery ()
                        store.MoveHead(session.id, Some latest.message.id)
                        compareWithRecovery ()
                        store.MoveHead(session.id, Some started.message.id)
                        compareWithRecovery ()
                        store.MoveHead(session.id, None)
                        compareWithRecovery ())

                testCase "selectors persist in SQLite across opens"
                <| fun () ->
                    withDirectory (fun directory ->
                        let session =
                            use store = Store.Open directory

                            use host =
                                new Host(store, HostConfig.defaults (fun _ -> failtest "unexpected model call") [])

                            host.CreateSession(settings, selector = "my-selector")
                            |> Result.defaultWith failtest

                        use store = Store.Open directory

                        Expect.equal
                            (store.Session session.id |> Option.bind _.selector)
                            (Some "my-selector")
                            "reopened selector"

                        Expect.isFalse
                            (File.Exists(Path.Combine(store.SessionDirectory session.id, "selector")))
                            "no selector sidecar")

                testCase "default and explicit child workspace authority persist across opens"
                <| fun () ->
                    withDirectory (fun directory ->
                        let parent, readOnly =
                            use store = Store.Open directory

                            let parent =
                                store.CreateSession(settings, None, None, now) |> Result.defaultWith failtest

                            let child =
                                store.CreateSession(settings, Some parent.id, None, now)
                                |> Result.defaultWith failtest

                            parent, child

                        let writable =
                            use store = Store.Open directory
                            Expect.isFalse readOnly.workspaceWrite "workspace authority defaults to read-only"

                            Expect.equal
                                (store.Session readOnly.id)
                                (Some readOnly)
                                "read-only mode survives reopening"

                            let origin = store.Append(parent.id, MessageBody.Notice "spawn", now).message.id

                            store.CreateAgentSession(
                                { settings with
                                    directory = Path.Combine(settings.directory, "child") },
                                parent.id,
                                origin,
                                "work",
                                now,
                                true
                            )
                            |> Result.defaultWith failtest

                        use store = Store.Open directory
                        Expect.isTrue writable.workspaceWrite "workspace authority was granted"
                        Expect.equal (store.Session writable.id) (Some writable) "mode and binding survive reopening")

                testCase "a version 3 store is refused without changing its database"
                <| fun () ->
                    withDirectory (fun directory ->
                        Directory.CreateDirectory directory |> ignore
                        let database = Path.Combine(directory, "agent.sqlite")

                        do
                            use connection = new SqliteConnection("Data Source=" + database + ";Pooling=False")

                            connection.Open()
                            use command = connection.CreateCommand()

                            command.CommandText <-
                                """
                                PRAGMA user_version = 3;
                                CREATE TABLE preserved(value TEXT);
                                INSERT INTO preserved VALUES ('keep');
                                """

                            command.ExecuteNonQuery() |> ignore

                        let before = File.ReadAllBytes database

                        try
                            use _store = Store.Open directory
                            failtest "a version 3 store must be refused"
                        with :? InvalidDataException as error ->
                            Expect.stringContains
                                error.Message
                                "version 3 does not match this build (1)"
                                "version refusal"

                        Expect.equal
                            (File.ReadAllBytes database)
                            before
                            "the database and its journal mode are unchanged") ] ]
