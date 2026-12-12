module Galatea.Agent.StoreGoldenTests

open Galatea.Core
open System
open System.IO
open System.IO.Compression
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Agent

let private now = DateTimeOffset.UnixEpoch
let private id = SessionId "golden"
let private group = GroupId "team"
let private post = "你好🌊"

let private extraDirs =
    [
        {
            path = "/extra/reference"
            access = WorkspaceAccess.ReadOnly
        }
        {
            path = "/extra/output"
            access = WorkspaceAccess.ReadWrite
        }
    ]

let private settings =
    {
        providerProfile = Some "local"
        instructions = None
        model = "demo"
        effort = Some "high"
        profile = None
        rawPrompt = false
        workspace = Workspace.Dir("/work", WorkspaceAccess.ReadOnly)
        extraDirs = extraDirs
        tools = Set.ofList [ "shell"; "read" ]
        mode = PermissionMode.Default
        escalation = EscalationPolicy.Ask
    }

let private parts =
    [
        Part.Text post
        Part.Image(FileRef "img.png", "image/png")
        Part.Saved(FileRef "log.txt", "tail")
        Part.Diff("+ok", None)
        Part.TodoList
            [
                {
                    title = "one"
                    status = TodoStatus.InProgress
                }
            ]
    ]

let private usage =
    {
        input = 17L
        output = 5L
        cacheRead = 3L
        cacheWrite = 2L
    }

let private call =
    {
        id = "c1"
        name = "shell"
        arguments = "{}"
    }

let private timeoutCall = { call with id = "c2" }
let private waitingCall = { call with id = "c3" }
let private timedOut = Outcome.Failed "timeout"

let private waiting =
    (TaskState.Active(ActiveTaskState.WaitingForPermission(Some "/work")))

let private input = MessageBody.Input(Source.User, parts)

let private assistant =
    MessageBody.Assistant
        {
            model = "demo"
            parts = []
            calls = [ call; timeoutCall; waitingCall ]
            reasoning = Some "why"
            native = None
            usage = usage
            stop = StopReason.ToolUse
        }

let private outcome = Outcome.Returned [ Part.Text "ok" ]
let private reply = MessageBody.Result("c1", TaskReply.Finished outcome)
let private facts = TaskFacts.Shell(Some 7, false)

let private postMessage (store: Store) =
    store.PostGroupMessage(group, post, GroupDispatch.NoteOnly, now, postId = "one")
    |> Result.defaultWith failtest
    |> snd

let private write directory =
    use store = Store.Open directory

    store.CreateSession(settings, SessionLineage.Root None, None, now, id = id)
    |> Result.defaultWith failtest
    |> ignore

    store.Append(id, input, now) |> ignore
    let turn = store.Append(id, assistant, now)

    let task =
        store.CreateTask(id, call, (TaskState.Active ActiveTaskState.Running), turn.message.id)

    store.SetTaskState(task.id, TaskState.Done outcome, now, facts = facts)
    |> ignore

    let timeout =
        store.CreateTask(id, timeoutCall, (TaskState.Active ActiveTaskState.Running), turn.message.id)

    store.SetTaskState(timeout.id, TaskState.Done timedOut, now, facts = TaskFacts.Shell(None, true))
    |> ignore

    store.CreateTask(id, waitingCall, waiting, turn.message.id) |> ignore
    store.Append(id, reply, now) |> ignore
    store.Append(id, MessageBody.Summary "seam", now) |> ignore
    store.Append(id, MessageBody.Notice "end", now) |> ignore
    store.AddSpend(id, usage)

    store.CreateGroup(group, "Team", [], now)
    |> Result.defaultWith failtest
    |> ignore

    Expect.equal (postMessage store) (GroupPostChange.Posted []) "initial receipt"

// Each test opens its own expanded copy. Store.Open can switch journal modes.
let private withFrozen version action =
    let directory = Directory.CreateTempSubdirectory("galatea-" + version + "-")

    try
        let path = Path.Combine(directory.FullName, "galatea.sqlite")

        do
            use compressed =
                File.OpenRead(Path.Combine(__SOURCE_DIRECTORY__, "Golden", version + ".sqlite.gz"))

            use input = new GZipStream(compressed, CompressionMode.Decompress)
            use output = File.Create path
            input.CopyTo output

        action directory.FullName
    finally
        directory.Delete true

let private withBaseline action = withFrozen "v10" action

let private rows directory sql =
    let connectionString = SqliteConnectionStringBuilder()
    connectionString.DataSource <- Path.Combine(directory, "galatea.sqlite")
    connectionString.Mode <- SqliteOpenMode.ReadOnly
    connectionString.Pooling <- false
    use connection = new SqliteConnection(connectionString.ToString())
    connection.Open()
    use query = connection.CreateCommand()
    query.CommandText <- sql
    use reader = query.ExecuteReader()

    [
        while reader.Read() do
            yield [ for index in 0 .. reader.FieldCount - 1 -> reader.GetString index ]
    ]

let tests =
    testList
        "SQLite v10 golden/integration"
        [
            for version in [ "v1"; "v2"; "v3"; "v4"; "v5"; "v6"; "v7"; "v8"; "v9" ] do
                testCase $"the frozen {version} database is rejected without modification"
                <| fun () ->
                    withFrozen version (fun directory ->
                        let path = Path.Combine(directory, "galatea.sqlite")
                        let before = File.ReadAllBytes path

                        for openDatabase in [ Store.Validate; fun path -> use store = Store.Open path in () ] do
                            try
                                openDatabase directory
                                failtest $"A {version} store must be refused."
                            with :? InvalidDataException as failure ->
                                Expect.stringContains
                                    failure.Message
                                    $"version {version[1..]} does not match this build ({StoreSchema.schemaVersion})"
                                    "schema version mismatch"

                        Expect.equal (File.ReadAllBytes path) before "the original SQLite bytes remain intact")

            testCase "deleting parents searches both foreign-key indexes on new and frozen stores"
            <| fun () ->
                withBaseline (fun baseline ->
                    for directory in [ baseline; Path.Combine(baseline, "fresh") ] do
                        use store = Store.Open directory

                        store.WriteTransaction(fun tx ->
                            for table, child, index in
                                [
                                    "messages", "tasks", "tasks_turn"
                                    "sessions", "worktrees", "worktrees_owner"
                                    "worktrees", "sessions", "sessions_worktree"
                                ] do
                                let plan =
                                    StoreSql.query
                                        tx
                                        $"EXPLAIN QUERY PLAN DELETE FROM {table} WHERE id='absent'"
                                        []
                                        (fun row -> row.GetString 3)

                                Expect.isTrue
                                    (plan
                                     |> List.exists (fun detail ->
                                         detail.Contains("SEARCH " + child) && detail.Contains(index)))
                                    (String.concat "\n" plan)

                                Expect.isFalse
                                    (plan |> List.exists (fun detail -> detail.Contains("SCAN " + child)))
                                    "no child table scan"

                            Ok())
                        |> Result.defaultWith failtest)

            testCase "open v10 history, extra directories, tasks and Unicode post receipt"
            <| fun () ->
                withBaseline (fun directory ->
                    Expect.equal
                        (rows directory "PRAGMA user_version")
                        [ [ string StoreSchema.schemaVersion ] ]
                        "frozen schema"

                    use store = Store.Open directory
                    let session = store.Session id |> Option.get
                    Expect.equal (session.settings, session.spent) (settings, usage) "session settings and counters"

                    Expect.equal
                        (session.settings.effectiveExtraDirs |> List.map _.access)
                        [ WorkspaceAccess.ReadOnly; WorkspaceAccess.ReadOnly ]
                        "the read-only primary workspace narrows access without changing stored grants"

                    Expect.equal
                        (store.Log id |> List.map _.message.body)
                        [
                            input
                            assistant
                            reply
                            MessageBody.Summary "seam"
                            MessageBody.Notice "end"
                        ]
                        "typed history"

                    let summary = listedSessions store true |> List.exactlyOne
                    Expect.equal summary.firstUserParts (Some parts) "typed preview from the first user message"
                    Expect.equal summary.session session "summarized session"
                    Expect.equal summary.lastActivityAt now "last activity"
                    Expect.isNone summary.todos "no attached todo result"

                    Expect.equal
                        (summary.unfinishedTasks |> List.map (fun t -> t.callId, t.state, t.facts))
                        [ waitingCall.id, ActiveTaskState.WaitingForPermission(Some "/work"), None ]
                        "only the permission request remains unfinished"

                    let tasks =
                        store.Tasks id |> List.sortBy _.callId |> List.map (fun t -> t.state, t.facts)

                    Expect.equal
                        tasks
                        [
                            TaskState.Done outcome, Some facts
                            TaskState.Done timedOut, Some(TaskFacts.Shell(None, true))
                            waiting, None
                        ]
                        "typed tasks"

                    Expect.equal
                        (postMessage store)
                        GroupPostChange.Replay
                        "recomputed digest accepts the frozen receipt")

            testCase "SQL extraction and escaped post digest"
            <| fun () ->
                withBaseline (fun directory ->
                    let field path kind =
                        rows directory $"SELECT json_extract(body,'{path}') FROM messages WHERE kind='{kind}'"

                    Expect.equal
                        (field "$.Input[1]" "user")
                        [
                            [
                                """[{"Text":["\u4F60\u597D\uD83C\uDF0A"]},{"Image":["img.png","image/png"]},{"Saved":["log.txt","tail"]},{"Diff":["\u002Bok",null]},{"TodoList":[[{"title":"one","status":"InProgress"}]]}]"""
                            ]
                        ]
                        "preview parts"

                    Expect.equal (field "$.Result[0]" "result") [ [ "c1" ] ] "result call ID"
                    Expect.equal (field "$.Assistant[0].model" "assistant") [ [ "demo" ] ] "model"

                    Expect.equal
                        (field "$.Assistant[0].usage" "assistant")
                        [ [ """{"input":17,"output":5,"cacheRead":3,"cacheWrite":2}""" ] ]
                        "usage"

                    Expect.equal
                        (rows directory "SELECT content,post_digest FROM group_messages")
                        [ [ post; "77AEE9EBC8C28AA96DEB7772AE1F24F36A45D5CE541F345E96B930D4D5A9525B" ] ]
                        "Unicode receipt")

            testCase "new writes match frozen v10 JSON and receipt bytes"
            <| fun () ->
                withBaseline (fun baseline ->
                    let newStore = Path.Combine(baseline, "new")
                    write newStore

                    for sql in
                        [
                            "SELECT settings,extra_dirs,spent FROM sessions"
                            "SELECT body, non_interactive FROM messages ORDER BY seq"
                            "SELECT state,coalesce(facts,'null') FROM tasks ORDER BY call_id"
                            "SELECT post_digest FROM group_messages"
                        ] do
                        Expect.equal (rows newStore sql) (rows baseline sql) sql)
        ]
