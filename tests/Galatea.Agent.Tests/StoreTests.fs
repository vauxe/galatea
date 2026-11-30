module Galatea.Agent.StoreTests

open System
open System.Diagnostics
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent
open Galatea.TestSupport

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

let runHotWalWriter directory =
    use store = Store.Open directory
    let session = SessionId "hot-wal"
    store.Append(session, user "only in WAL", now) |> ignore
    Environment.Exit 0
    0

let private historyScan =
    "WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM r) SELECT max(x) FROM r"

let private startHistory (store: Store) session sql cancellation =
    Task.Factory.StartNew(
        (fun () -> store.QueryHistory(session, sql, 30000, cancellation)),
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default
    )

let private waitForHistoryReaders (store: Store) queued =
    task {
        let! ready =
            TestWait.Until((fun () -> store.ActiveHistoryQueries = 2 && store.QueuedHistoryReaders = queued), 1000)

        Expect.isTrue ready $"two SQLite history scans are active with %d{queued} readers queued"
    }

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

      testCase "a rolled back row deletion leaves closed rows available to retry after file cleanup"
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

                  Expect.isFalse (Directory.Exists(store.SessionDirectory session.id)) "directories were removed first"

              command.CommandText <- "DROP TRIGGER refuse_delete;"
              command.ExecuteNonQuery() |> ignore

              let deleted = store.Delete root.id
              Expect.equal deleted [ root.id; child.id; leaf.id ] "descendant rows can be removed with foreign keys on"
              Expect.isNone (store.Session leaf.id) "the row deletion has committed"

              Expect.isFalse
                  (Directory.Exists(store.SessionDirectory leaf.id))
                  "already absent directories are accepted")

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
              Expect.equal (command.ExecuteScalar() :?> int64) 2L "a fresh database has schema v2"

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
                    "background_task_id"
                    "last_todo_id" ]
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

let private admissionAndPagingTests =
    [ testCase "the ordinary client queue cap preserves receipts and exempts internal and isolated inputs"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let session = created store (settings, None, None, now, None)

              let enqueue id digest =
                  store.Queue(session.id, user id, now, { id = id; digest = digest })

              let first = enqueue "first" "same" |> Result.defaultWith failtest

              for i in 2..64 do
                  Expect.isOk (enqueue (string<int> i) "same") "each request through 64 is accepted"

              match enqueue "overflow" "same" with
              | Error reason -> Expect.stringContains reason "Too many queued inputs" "clear refusal"
              | Ok _ -> failtest "the 65th client input was accepted"

              Expect.equal (enqueue "first" "same") (Ok first) "redelivery gets the original receipt"

              Expect.equal
                  (enqueue "first" "different")
                  (Error "This request ID was already used for different content.")
                  "digest conflict wins"

              for source in [ Source.Task(TaskId "task"); Source.Agent(SessionId "child") ] do
                  Expect.isOk
                      (store.Queue(session.id, MessageBody.Input(source, [ Part.Text "report" ]), now))
                      "internal reports are exempt"

              store.QueueIsolated(session.id, [ Part.Text "isolated" ], now) |> ignore
              Expect.hasLength (store.AttachQueued session.id) 66 "ordinary input is attached independently"
              Expect.isOk (enqueue "overflow" "same") "attachment frees capacity")

      testCase "delegated child previews follow their prompt through queue, completion, rewind, and legacy storage"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let root = created store (settings, None, None, now, None)
              let rootInput = store.Append(root.id, user "root prompt", now)

              let delegateTo (parent: Session) origin prompt =
                  store.CreateAgentSession(settings, parent.id, origin, prompt, now, false)
                  |> Result.defaultWith failtest

              let preview (session: Session) =
                  store.ObserveSummaries()
                  |> List.find (fun summary -> summary.session.id = session.id)
                  |> _.firstUserParts

              let child = delegateTo root rootInput.message.id "delegated prompt"
              let expected = Some [ Part.Text "delegated prompt" ]
              Expect.equal (preview child) expected "queued delegation is visible"
              let prompt = store.AttachQueued child.id |> List.exactlyOne
              let reply = store.Append(child.id, assistant [], now)
              Expect.equal (preview child) expected "completion keeps the prompt"
              let grandchild = delegateTo child reply.message.id "grandchild prompt"

              store.Append(
                  child.id,
                  MessageBody.Input(Source.Agent grandchild.id, [ Part.Text "grandchild reply" ]),
                  now
              )
              |> ignore

              Expect.equal (preview child) expected "grandchild report cannot overwrite the preview"
              store.MoveHead(child.id, Some prompt.message.id)
              Expect.equal (preview child) expected "rewind restores the prompt preview"

              let db = Path.Combine(directory, "agent.sqlite")
              use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
              connection.Open()
              use command = connection.CreateCommand()

              command.CommandText <-
                  "UPDATE sessions SET first_user_id = NULL WHERE parent_id IS NOT NULL; UPDATE messages SET first_user_id = NULL WHERE kind = 'agent';"

              command.ExecuteNonQuery() |> ignore
              Expect.equal (preview child) expected "legacy attached delegation is discovered on its active branch"

              store.QueueFromAgent(child.id, rootInput.message.id, root.id, "follow-up", now)
              |> ignore

              store.AttachQueued child.id |> ignore
              Expect.equal (preview child) expected "a new follow-up cannot supersede a legacy prompt"
              Expect.equal (preview root) (Some [ Part.Text "root prompt" ]) "root preview is unchanged")

      testCase "conversation paging reads a bounded window and only page tasks"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let session = created store (settings, None, None, now, None)
              let old = issueTask store session.id (call "old") TaskState.Pending

              for _ in 1..1000 do
                  store.Append(session.id, user "older", now) |> ignore

              let recent = issueTask store session.id (call "recent") TaskState.Pending

              let queued =
                  store.Queue(session.id, user "queued", now) |> Result.defaultWith failtest

              store.QueueIsolated(session.id, [ Part.Text "isolated" ], now) |> ignore
              invalidateBody directory old.turn
              let db = Path.Combine(directory, "agent.sqlite")
              use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
              connection.Open()
              use command = connection.CreateCommand()
              command.CommandText <- "UPDATE tasks SET state = 'invalid JSON' WHERE id = @id;"
              let (TaskId oldId) = old.id
              command.Parameters.AddWithValue("@id", oldId) |> ignore
              command.ExecuteNonQuery() |> ignore

              let window, referenced =
                  store.ReadConversation(
                      session.id,
                      0L,
                      None,
                      None,
                      2,
                      None,
                      fun window tasks -> window, tasks (List.take 2 window.newestFirst)
                  )
                  |> Result.defaultWith failtest

              Expect.hasLength window.newestFirst 3 "page plus one lookahead"

              Expect.equal
                  (window.newestFirst |> List.take 2 |> List.map _.message.id)
                  [ queued.message.id; recent.turn ]
                  "queued is newest, isolated is absent"

              Expect.equal (referenced |> List.map _.id) [ recent.id ] "only the referenced task was decoded")

      testCase "hidden isolated inputs cannot advance the conversation snapshot"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let session = created store (settings, None, None, now, None)
              let first = store.Append(session.id, user "visible", now)

              let isolated = store.QueueIsolated(session.id, [ Part.Text "isolated" ], now)

              let read after =
                  store.ReadConversation(session.id, after, None, None, 1, None, fun window _ -> window)
                  |> Result.defaultWith failtest

              let page = read 0L
              Expect.equal page.watermark first.sequence "hidden input does not advance the snapshot"
              Expect.equal (page.newestFirst |> List.map _.message.id) [ first.message.id ] "only visible input"
              store.AttachQueued(session.id, isolated = isolated.message.id) |> ignore
              let incremental = read page.watermark

              Expect.equal
                  (incremental.newestFirst |> List.map _.message.id)
                  [ isolated.message.id ]
                  "attachment is delivered after the previous snapshot"

              store.MoveHead(session.id, Some first.message.id)
              Expect.equal (read 0L).watermark first.sequence "rewound arrivals do not advance the snapshot"
              store.MoveHead(session.id, None)
              Expect.equal (read 0L).watermark 0L "an empty branch has no visible arrival"

              let queued =
                  store.Queue(session.id, user "ordinary queue", now)
                  |> Result.defaultWith failtest

              Expect.equal (read 0L).watermark queued.sequence "ordinary queued input advances the snapshot"
              store.Append(session.id, user "abandoned", now) |> ignore
              store.MoveHead(session.id, None)
              Expect.equal (read 0L).watermark queued.sequence "fallback includes ordinary queued input")

      testCase "conversation paging crosses attached messages with out-of-order sequences"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let session = created store (settings, None, None, now, None)
              let baseMessage = store.Append(session.id, user "base", now)

              let queued =
                  store.Queue(session.id, user "queued early", now) |> Result.defaultWith failtest

              let streamed = store.Append(session.id, assistant [], now)
              store.AttachQueued session.id |> ignore

              let current =
                  store.Queue(session.id, user "queued late", now) |> Result.defaultWith failtest

              let read after position =
                  store.ReadConversation(session.id, after, position, None, 3, None, fun window _ -> window)
                  |> Result.defaultWith failtest

              let page = read 0L None

              Expect.equal
                  (page.newestFirst |> List.map _.message.id)
                  [ current.message.id
                    queued.message.id
                    streamed.message.id
                    baseMessage.message.id ]
                  "queued and attached segments keep their own order"

              let after = read queued.sequence None

              Expect.equal
                  (after.newestFirst |> List.map _.message.id)
                  [ current.message.id; streamed.message.id ]
                  "a nonmatching sequence does not stop attached traversal"

              let position =
                  { tip = page.tip
                    watermark = page.watermark
                    before =
                      { message = current.message.id
                        segment = ConversationSegment.Queued } }

              let older = read 0L (Some position)

              Expect.equal
                  (older.newestFirst |> List.map _.message.id)
                  [ queued.message.id; streamed.message.id; baseMessage.message.id ]
                  "queued boundary leads into the attached segment"

              store.AttachQueued session.id |> ignore

              Expect.isError
                  (store.ReadConversation(session.id, 0L, Some position, None, 3, None, fun window _ -> window))
                  "a queued boundary cannot continue after attachment") ]

let private todoTests =
    [ testCase "v1 SQLite migrates without changing existing messages, settings or branch state"
      <| fun () ->
          withDirectory (fun directory ->
              Directory.CreateDirectory directory |> ignore
              let db = Path.Combine(directory, "agent.sqlite")
              let session = SessionId "legacy"

              do
                  use connection = new SqliteConnection($"Data Source=%s{db};Pooling=False")
                  connection.Open()
                  use command = connection.CreateCommand()

                  let schema =
                      StoreSchema.schema.Replace("last_todo_id TEXT DEFAULT NULL,", "", StringComparison.Ordinal)

                  command.CommandText <-
                      schema
                      + """PRAGMA user_version = 1;
                           INSERT INTO sessions(id, root_id, head_id, settings, spent, created_at, last_activity_at, first_user_id)
                           VALUES ('legacy', 'legacy', 'first', @settings, @spent, 0, 0, 'first');
                           INSERT INTO messages(id, session_id, kind, body, created_at, first_user_id)
                           VALUES ('first', 'legacy', 'user', @body, 0, 'first');
                           INSERT INTO messages_fts(rowid, body_text) VALUES (1, 'old input');"""

                  command.Parameters.AddWithValue("@settings", Json.write settings) |> ignore
                  command.Parameters.AddWithValue("@spent", Json.write Usage.zero) |> ignore

                  command.Parameters.AddWithValue("@body", Json.write (user "old input"))
                  |> ignore

                  command.ExecuteNonQuery() |> ignore

              let items =
                  [ { title = "New checklist"
                      status = TodoStatus.Pending } ]

              do
                  use store = Store.Open directory
                  let active, path = store.ObserveActive(session).Value
                  Expect.equal (bodies path) [ user "old input" ] "v1 message survives"
                  Expect.equal active.session.settings settings "v1 tool selection survives"
                  Expect.isNone active.todos "v1 rows have no checklist"

                  store.Append(
                      session,
                      MessageBody.Result("new", TaskReply.Finished(Outcome.Returned [ Part.TodoList items ])),
                      now
                  )
                  |> ignore

              use reopened = Store.Open directory
              Expect.equal (reopened.ObserveActive(session).Value |> fst).todos (Some items) "v2 writes survive reopen")

      testCase "todo state follows rewind, fork, queued attachment and Summary copies"
      <| fun () ->
          withDirectory (fun directory ->
              use store = Store.Open directory
              let session = created store (settings, None, None, now, None)
              let first = store.Append(session.id, user "start", now).message.id

              let a =
                  [ { title = "A"
                      status = TodoStatus.Done } ]

              let b =
                  [ { title = "B"
                      status = TodoStatus.InProgress } ]

              let write call items =
                  store
                      .Append(
                          session.id,
                          MessageBody.Result(call, TaskReply.Finished(Outcome.Returned [ Part.TodoList items ])),
                          now
                      )
                      .message.id

              let updateA = write "a" a
              let updateB = write "b" b
              let clear = write "clear" []

              for point, expected in [ first, None; updateA, Some a; updateB, Some b; clear, Some [] ] do
                  store.MoveHead(session.id, Some point)

                  Expect.equal
                      (store.ObserveActive(session.id).Value |> fst).todos
                      expected
                      "rewind follows the selected branch"

                  let copy = created store (settings, None, None, now, None)
                  store.AppendBatch(copy.id, store.ActiveBranch session.id)

                  let copyRow =
                      store.ObserveSummaries() |> List.find (fun row -> row.session.id = copy.id)

                  Expect.equal copyRow.todos expected "fork rebuilds the checklist pointer in its own history"

              store.MoveHead(session.id, Some updateB)

              store.Queue(session.id, user "queued", now)
              |> Result.defaultWith failtest
              |> ignore

              let trailing = store.AttachQueued session.id |> List.map _.message

              Expect.equal
                  (store.ObserveActive(session.id).Value |> fst).todos
                  (Some b)
                  "attaching queued input inherits B"

              let summary =
                  store.AppendSummary(session.id, Some updateB, "summary", trailing, now)

              Expect.hasLength summary 2 "Summary and copied input commit together"

              for copy in summary do
                  Expect.equal (store.TodosAt(Some copy.message.id)) (Some b) "both messages inherit the same state"

              let sql =
                  "SELECT COUNT(*) FROM messages tip JOIN messages result ON result.id = tip.last_todo_id WHERE tip.session_id <> result.session_id"

              let database = Path.Combine(directory, "agent.sqlite")
              use connection = new SqliteConnection($"Data Source=%s{database};Pooling=False")
              connection.Open()
              use query = connection.CreateCommand()
              query.CommandText <- sql
              Expect.equal (query.ExecuteScalar() :?> int64) 0L "fork pointers stay inside their own Sessions")

      testCase "restart cancels an unpaired todo and does not restore an abandoned result"
      <| fun () ->
          withDirectory (fun directory ->
              let previous =
                  [ { title = "A"
                      status = TodoStatus.Pending } ]

              let abandoned =
                  [ { title = "B"
                      status = TodoStatus.Done } ]

              let request =
                  { id = "todo-b"
                    name = "todo"
                    arguments = """{"items":[{"title":"B","status":"done"}]}""" }

              let session, pending =
                  use store = Store.Open directory
                  let session = created store (settings, None, None, now, None)
                  store.Append(session.id, user "start", now) |> ignore

                  store.Append(
                      session.id,
                      MessageBody.Result("todo-a", TaskReply.Finished(Outcome.Returned [ Part.TodoList previous ])),
                      now
                  )
                  |> ignore

                  let turn = store.Append(session.id, assistant [ request ], now).message.id
                  let pending = store.CreateTask(session.id, request, TaskState.Pending, turn)
                  let outcome = Outcome.Returned [ Part.TodoList abandoned ]

                  store.AppendTurnResults(
                      session.id,
                      [ request.id, TaskReply.Finished outcome ],
                      now,
                      completed = [ pending.id, outcome ]
                  )
                  |> ignore

                  store.MoveHead(session.id, Some turn)
                  session.id, pending.id

              use reopened = Store.Open directory

              let config =
                  HostConfig.defaults (fun _ -> failtest "recovery must not call the model") []

              use _host = new Host(reopened, config)

              Expect.equal
                  (reopened.Task pending).Value.state
                  (TaskState.Done Outcome.Cancelled)
                  "the unpaired task is cancelled"

              Expect.equal
                  (reopened.ObserveActive(session).Value |> fst).todos
                  (Some previous)
                  "the abandoned result stays off branch"

              Expect.equal
                  (List.last (reopened.Path session)).body
                  (MessageBody.Result(request.id, TaskReply.Finished Outcome.Cancelled))
                  "the interrupted call is paired with cancellation") ]

let tests =
    testList
        "store"
        [ testList "admission and pagination/integration" admissionAndPagingTests
          testList "regressions/integration" storageRegressions
          testList "todo/integration" todoTests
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

                testCase "historical call results cannot leak from a reused call ID in a later turn"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let request = call "reused"
                        let first = store.Append(session.id, assistant [ request ], now)

                        let pending =
                            store.CreateTask(session.id, request, TaskState.Running, first.message.id)

                        store.Append(
                            session.id,
                            MessageBody.Result(request.id, TaskReply.Started(pending.id, pending.output)),
                            now
                        )
                        |> ignore

                        let second = store.Append(session.id, assistant [ request ], now)
                        let returned = Outcome.Returned [ Part.Text "later answer" ]

                        store.Append(session.id, MessageBody.Result(request.id, TaskReply.Finished returned), now)
                        |> ignore

                        Expect.equal
                            (store.ReadRecord(session.id, first.message.id, callId = request.id))
                            (Some(first, None))
                            "unfinished original remains unfinished"

                        Expect.equal
                            (store.ReadRecord(session.id, second.message.id, callId = request.id))
                            (Some(second, Some returned))
                            "later call owns its answer"

                        store.SetTaskState(
                            pending.id,
                            TaskState.Done(Outcome.Returned [ Part.Text "original answer" ]),
                            now
                        )
                        |> ignore

                        Expect.equal
                            (store.ReadRecord(session.id, first.message.id, callId = request.id)
                             |> Option.bind snd)
                            (Some(Outcome.Returned [ Part.Text "original answer" ]))
                            "background completion follows explicit task identity")

                testCase "history SQL queries real rows, typed values and the trigram index"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let root = created store (settings, None, None, now, Some(SessionId "root"))
                        let child = created store (settings, Some root.id, None, now, None)

                        let append session text =
                            store.Append(session, user text, now).sequence

                        let both = append root.id "timeout retry"
                        let one = append child.id "retry only"
                        let unicode = append root.id "性能 F# é ꭰ"
                        let pending = issueTask store root.id (call "work") TaskState.Pending

                        let query sql =
                            let json =
                                store.QueryHistory(root, sql, 30000, CancellationToken.None)
                                |> Result.defaultWith failtest
                                |> Json.read<JsonElement>

                            json.GetProperty("rows").GetRawText()

                        Expect.equal
                            (query
                                "SELECT $session_id, $workdir, json_extract(settings,'$.model'), json_extract(spent,'$.input'), NULL, 1.25, -9223372036854775808 FROM sessions WHERE id=$session_id")
                            """[["root","/work","m",0,null,1.25,-9223372036854775808]]"""
                            "bindings and JSON types"

                        Expect.equal
                            (query
                                "SELECT seq FROM messages WHERE session_id=$session_id AND kind='user' ORDER BY seq DESC LIMIT 1")
                            $"[[%d{unicode}]]"
                            "recent messages"

                        for sql, expected in
                            [ "SELECT COUNT(*) FROM MESSAGES", "[[4]]"
                              "SELECT 1 FROM MAIN.SeSsIoNs", "[[1],[1]]"
                              "WITH cte AS (SELECT 1 FROM SESSIONS) SELECT * FROM cte", "[[1],[1]]" ] do
                            Expect.equal (query sql) expected sql

                        Expect.isNonEmpty (query "PRAGMA MAIN.DATA_VERSION") "case-insensitive read-only pragma"

                        let fts expression =
                            query
                                $"SELECT m.seq FROM messages_fts JOIN messages m ON m.seq=messages_fts.rowid WHERE messages_fts MATCH '%s{expression}' ORDER BY m.seq"

                        Expect.equal (fts "\"timeout\" OR \"retry\"") $"[[%d{both}],[%d{one}]]" "cross-session FTS OR"
                        Expect.equal (fts "timeout AND retry") $"[[%d{both}]]" "FTS AND"

                        Expect.equal
                            (query
                                "SELECT count(bm) FROM (SELECT bm25(messages_fts) AS bm FROM messages_fts WHERE messages_fts MATCH 'retry' LIMIT 2)")
                            "[[2]]"
                            "FTS scoring"

                        let marked =
                            query
                                "SELECT highlight(messages_fts,0,'[',']'), snippet(messages_fts,0,'[',']','...',8) FROM messages_fts WHERE messages_fts MATCH 'timeout'"

                        Expect.stringContains marked "[timeout]" "FTS highlighting and snippets"

                        Expect.equal
                            (query
                                """SELECT settings ->> 'model', (spent -> 'input') + 1 FROM sessions WHERE id = $session_id""")
                            """[["m",1]]"""
                            "JSON operators"

                        for literal in [ "性"; "f#"; "É"; "Ꭰ" ] do
                            Expect.equal
                                (query $"SELECT rowid FROM messages_fts WHERE contains_ci(body_text,'%s{literal}')")
                                $"[[%d{unicode}]]"
                                literal

                        Expect.equal
                            (query
                                "SELECT 'file-12' REGEXP '^file-[0-9]+$', 'no' REGEXP '^file', contains_ci(NULL,'x'), regexp('x',NULL)")
                            "[[1,0,null,null]]"
                            "regex and SQL nulls"

                        Expect.equal
                            (query "SELECT session_id, count(*) FROM tasks WHERE done=0 GROUP BY session_id")
                            """[["root",1]]"""
                            "per-session task counts"

                        let (TaskId taskId) = pending.id
                        Expect.equal (query "SELECT id FROM tasks") $"[[\"%s{taskId}\"]]" "task ID"
                        Expect.equal (query "SELECT 42; -- SELECT 2\n /* SELECT 3 */") "[[42]]" "trailing comments"

                        Expect.equal
                            (query "SELECT 'x' || CAST(X'00' AS TEXT) || 'y'")
                            """[["x\u0000y"]]"""
                            "embedded NUL in stored text"

                        Expect.equal
                            (query
                                "WITH t(s) AS (SELECT 'x' || CAST(X'00' AS TEXT) || 'y') SELECT contains_ci(s,'Y'), s REGEXP 'y$' FROM t")
                            "[[1,1]]"
                            "both predicates search past an embedded NUL"

                        store.Delete root.id |> ignore

                        Expect.equal
                            (query "SELECT count(*) FROM messages_fts")
                            "[[0]]"
                            "subtree deletion removes FTS rows")

                testCase "history SQL pages and searches a stored message larger than one MiB"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let content = String('a', 1_048_576) + "Needle"
                        store.Append(session.id, user content, now) |> ignore

                        let sql =
                            """SELECT substr(body_text, 1, 50), length(body_text),
                                      substr(json_extract(body, '$.Input[1][0].Text[0]'), -6),
                                      contains_ci(body_text, 'needle'), body_text REGEXP 'Needle$'
                               FROM messages JOIN messages_fts ON messages_fts.rowid = messages.seq"""

                        let result =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)
                            |> Result.defaultWith failtest
                            |> Json.read<JsonElement>

                        Expect.equal
                            (result.GetProperty("rows").GetRawText())
                            ($"""[["{content.Substring(0, 50)}",{content.Length},"Needle",1,1]]""")
                            "both the stored JSON and the trigram content remain queryable"

                        Expect.isFalse (result.GetProperty("truncated").GetBoolean()) "complete page")

                testCase "history SQL budgets readable Unicode columns and cells"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        let text = String.replicate 6000 "中文"
                        store.Append(session.id, user text, now) |> ignore

                        let sql =
                            """SELECT body_text AS "文字😀", '😀\uD83D\uDE00' AS sample FROM messages_fts"""

                        let result =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)
                            |> Result.defaultWith failtest

                        Expect.stringContains result "\"文字😀\"" "readable column name"
                        Expect.stringContains result text "12,000 readable Chinese characters fit inline"
                        let data = Json.read<JsonElement> result
                        let row = data.GetProperty("rows").[0]
                        Expect.equal (row.[1].GetString()) @"😀\uD83D\uDE00" "literal escapes survive"
                        Expect.isFalse (data.GetProperty("truncated").GetBoolean()) "complete row")

                testCase "history SQL allows safe JSON table reads, scalar functions and windows"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)
                        store.Append(session.id, user "hello", now) |> ignore

                        let rows sql =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)
                            |> Result.defaultWith failtest
                            |> Json.read<JsonElement>
                            |> fun value -> value.GetProperty("rows")

                        Expect.equal
                            ((rows "SELECT count(*) FROM json_each('[1,2]')").GetRawText())
                            "[[2]]"
                            "a table-only read"

                        let expanded =
                            rows
                                "SELECT j.key FROM messages m CROSS JOIN json_each(m.body) j WHERE m.session_id = $session_id AND json_valid(m.body)"

                        Expect.equal (expanded[0].[0].GetString()) "Input" "the JSON row joins the stored record"

                        let values =
                            rows
                                """SELECT avg(value), date('2024-01-02'), time('03:04:05'), julianday('2000-01-01'), json_group_array(value), json_group_object(key, value), json_array(3), json_object('x', 4), glob('h*','hello'), hex(X'AB'), char(65) FROM json_each('[1,2]')"""

                        Expect.equal
                            (values.ToString())
                            """[[1.5,"2024-01-02","03:04:05",2451544.5,"[1,2]","{\"0\":1,\"1\":2}","[3]","{\"x\":4}",1,"AB","A"]]"""
                            "scalar functions run inside the same authorizer"

                        let nested =
                            rows
                                """SELECT fullkey, octet_length(atom), format('%s:%02d', type, octet_length(atom))
                                   FROM json_tree('{"items":["é","猫"]}') WHERE type = 'text' ORDER BY fullkey"""

                        Expect.equal
                            (nested.GetRawText())
                            """[["$.items[0]",2,"text:02"],["$.items[1]",3,"text:03"]]"""
                            "JSON descendants and UTF-8 lengths are readable"

                        let windows =
                            rows
                                """WITH samples(n) AS (VALUES (1), (1), (3))
                                   SELECT row_number() OVER w, rank() OVER w, dense_rank() OVER w,
                                          lag(n) OVER w, lead(n) OVER w, first_value(n) OVER w, last_value(n) OVER w
                                   FROM samples
                                   WINDOW w AS (ORDER BY n ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING)
                                   ORDER BY 1"""

                        Expect.equal
                            (windows.GetRawText())
                            "[[1,1,1,null,1,1,3],[2,1,1,1,3,1,3],[3,3,2,1,null,1,3]]"
                            "window functions run inside the same authorizer")

                testCase "history SQL refuses unauthorized statements, parameters, values and functions"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)

                        let query sql =
                            store.QueryHistory(session, sql, 30000, CancellationToken.None)

                        for sql in
                            [ "UPDATE sessions SET closed=1"
                              "INSERT INTO sessions DEFAULT VALUES"
                              "DELETE FROM messages"
                              "CREATE TEMP VIEW v AS SELECT 1"
                              "DROP TABLE tasks"
                              "ATTACH ':memory:' AS other"
                              "BEGIN"
                              "COMMIT"
                              "VACUUM"
                              "PRAGMA user_version"
                              "PRAGMA query_only=OFF"
                              "PRAGMA main.data_version=1"
                              "EXPLAIN SELECT 1"
                              "EXPLAIN QUERY PLAN SELECT * FROM sessions"
                              "SELECT name FROM sqlite_master"
                              "SELECT count(*) FROM sqlite_schema"
                              "SELECT * FROM sqlite_sequence"
                              "SELECT name FROM temp.sqlite_master"
                              "SELECT sqlite_version()"
                              "SELECT load_extension('unused')"
                              "SELECT zeroblob(8)"
                              "SELECT randomblob(1)"
                              "SELECT fts5_source_id()"
                              "SELECT 1; /* comment */ SELECT 2"
                              "SELECT 1; -- line\n SELECT 2"
                              "-- only a comment"
                              " ; "
                              "SELECT ?"
                              "SELECT ?1"
                              "SELECT $other"
                              "SELECT :session_id"
                              "SELECT @workdir"
                              "SELECT $session_id, ?"
                              "SELECT X'1234'"
                              "SELECT 1e999"
                              "SELECT 'x' REGEXP '['"
                              "SELECT 'x' REGEXP '(?=x)'"
                              "SELECT regexp(printf('%0513d',1),'x')"
                              "SELECT 'x' LIKE printf('%0257d',1)"
                              "SELECT printf('%033554433d',1)"
                              "WITH t(n) AS (VALUES(1),(2)) SELECT group_concat(printf('%016777216d', n)) FROM t"
                              "SELECT " + String.concat "," (List.replicate 65 "1")
                              String.concat " UNION ALL " (List.replicate 17 "SELECT 1")
                              "SELECT " + String.concat "+" (List.replicate 65 "1") ] do
                            Expect.isError (query sql) sql

                        Expect.isFalse (store.Session(session.id).Value.closed) "the stored Session remains open"
                        Expect.isOk (query "SELECT 1") "new connection after refusals")

                testCase "history SQL bounds complete rows, encoded cells, column names and lookahead"
                <| fun () ->
                    withDirectory (fun directory ->
                        use store = Store.Open directory
                        let session = created store (settings, None, None, now, None)

                        let query limit sql =
                            store.QueryHistory(session, sql, limit, CancellationToken.None)

                        let read limit sql =
                            let text = query limit sql |> Result.defaultWith failtest
                            Expect.isLessThanOrEqual text.Length limit "entire encoded envelope"
                            Json.read<JsonElement> text

                        let verify limit sql count truncated =
                            let result = read limit sql

                            Expect.equal
                                (result.GetProperty("rows").GetArrayLength(),
                                 result.GetProperty("truncated").GetBoolean())
                                (count, truncated)
                                sql

                        let series n =
                            $"WITH RECURSIVE r(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM r WHERE x<%d{n}) SELECT x FROM r"

                        verify 30000 (series 200) 200 false
                        verify 30000 (series 201) 200 true
                        let sql = "SELECT '😀' AS value UNION ALL SELECT '界'"
                        let full = (read 30000 sql).GetRawText()
                        verify full.Length sql 2 false
                        verify (full.Length - 1) sql 1 true
                        verify 100 "SELECT 1 AS value UNION ALL SELECT printf('%01000000d',1)" 1 true
                        verify 100 "SELECT printf('%01000000d',1) AS value" 0 true
                        verify 100 "SELECT 1 AS value WHERE 0" 0 false
                        Expect.isError (query 1 "SELECT 1") "empty envelope too big"
                        Expect.isError (query 60 ("SELECT 1 AS " + String('a', 100))) "columns exceed budget")

                testCaseTask "history SQL queues readers, interrupts scans and permits WAL commits"
                <| fun () ->
                    task {
                        let directory = temporaryDirectory ()

                        try
                            use store = Store.Open directory
                            let session = created store (settings, None, None, now, None)
                            use first = new CancellationTokenSource()
                            let interrupted = Error "History query interrupted."

                            Expect.equal
                                (store.QueryHistory(session, "SELECT 1", 30000, CancellationToken(true)))
                                interrupted
                                "already cancelled before admission"

                            let cancelled = startHistory store session historyScan first.Token
                            let timed = startHistory store session historyScan CancellationToken.None
                            do! waitForHistoryReaders store 0

                            let count = "SELECT count(*) FROM messages"
                            let queued = startHistory store session count CancellationToken.None
                            do! waitForHistoryReaders store 1
                            Expect.isFalse queued.IsCompleted "a third reader waits for a permit"
                            store.Append(session.id, user "concurrent", now) |> ignore
                            Expect.isFalse timed.IsCompleted "WAL writer committed during the scan"

                            use waiting = new CancellationTokenSource()
                            let cancelledWait = startHistory store session count waiting.Token
                            do! waitForHistoryReaders store 2
                            waiting.Cancel()
                            let! result = cancelledWait.WaitAsync(TimeSpan.FromSeconds 1.)
                            Expect.equal result interrupted "caller cancellation while both permits are held"

                            first.Cancel()
                            let! result = cancelled.WaitAsync(TimeSpan.FromSeconds 1.)
                            Expect.equal result interrupted "caller cancellation while executing"
                            let! result = queued.WaitAsync(TimeSpan.FromSeconds 1.)

                            Expect.equal
                                result
                                (Ok """{"columns":["count(*)"],"rows":[[1]],"truncated":false}""")
                                "the queued query reads the new commit"

                            let! result = timed.WaitAsync(TimeSpan.FromSeconds 3.)
                            Expect.equal result interrupted "two-second deadline for an unbounded scan"
                        finally
                            cleanDirectory directory
                    }

                testCaseTask "queued history scans share one deadline for admission and execution"
                <| fun () ->
                    task {
                        let directory = temporaryDirectory ()

                        try
                            use store = Store.Open directory
                            let session = created store (settings, None, None, now, None)

                            let scans =
                                [| for _ in 1..2 -> startHistory store session historyScan CancellationToken.None |]

                            do! waitForHistoryReaders store 0

                            let scans =
                                Array.append scans [| startHistory store session historyScan CancellationToken.None |]

                            do! waitForHistoryReaders store 1
                            let! results = Task.WhenAll(scans).WaitAsync(TimeSpan.FromSeconds 3.5)

                            Expect.all
                                results
                                ((=) (Error "History query interrupted."))
                                "waiting does not restart the deadline"
                        finally
                            cleanDirectory directory
                    }

                testCaseTask "disposing the store interrupts active and queued history readers"
                <| fun () ->
                    task {
                        let directory = temporaryDirectory ()

                        try
                            use store = Store.Open directory
                            let session = created store (settings, None, None, now, None)

                            let active =
                                [| for _ in 1..2 -> startHistory store session historyScan CancellationToken.None |]

                            do! waitForHistoryReaders store 0

                            let queued =
                                [| for _ in 1..2 -> startHistory store session historyScan CancellationToken.None |]

                            do! waitForHistoryReaders store 2
                            let readers = Array.append active queued

                            Expect.isTrue
                                (readers |> Array.forall (fun reader -> not reader.IsCompleted))
                                "all calls in flight"

                            (store :> IDisposable).Dispose()

                            use exclusive =
                                File.Open(
                                    Path.Combine(directory, "store.lock"),
                                    FileMode.Open,
                                    FileAccess.ReadWrite,
                                    FileShare.None
                                )

                            Expect.isTrue exclusive.CanRead "exclusive maintenance can acquire store.lock"
                            let! results = Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds 1.)

                            Expect.all
                                results
                                ((=) (Error "History query interrupted."))
                                "shutdown drained every reader"

                            Expect.equal
                                (store.QueryHistory(session, "SELECT 1", 30000, CancellationToken.None))
                                (Error "Store is closed.")
                                "calls after disposal are refused"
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

                        Expect.equal
                            ((store.Log session.id
                              |> List.filter (fun stored -> not stored.queued)
                              |> List.map (fun stored -> stored.message.id, stored.message)
                              |> Map.ofList))
                                .Count
                            3
                            "old branch retained")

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
                            ((store.Log root.id
                              |> List.filter (fun stored -> not stored.queued)
                              |> List.map (fun stored -> stored.message.id, stored.message)
                              |> Map.ofList))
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
                                "version 3 does not match this build (2)"
                                "version refusal"

                        Expect.equal
                            (File.ReadAllBytes database)
                            before
                            "the database and its journal mode are unchanged") ] ]
