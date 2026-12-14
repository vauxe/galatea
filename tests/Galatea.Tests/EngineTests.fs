module Galatea.Tests.EngineTests

open System
open System.IO
open System.Net
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Engine
open Galatea.Engine.JsonPrimitives
open Galatea.Tests.EngineFixture
open Galatea.Tests.ProviderFixture

let private ct = CancellationToken.None
let private limit = TimeSpan.FromSeconds 8.

let private config url =
    sprintf
        """{"providers":[{"kind":"openai","name":"local","baseUrl":"%s","apiKey":"placeholder"}],
      "models":[{"name":"primary","provider":"local","model":"main"},{"name":"review","provider":"local","model":"quick"}],
      "defaultModel":"primary","reviewModel":"review","maxConcurrentInfer":2,"safeCommands":["cat"]}"""
        url
    |> bytes
    |> Config.parseConfig
    |> ok

let private create cwd =
    {
        cwd = cwd
        title = "test"
        model = None
        autonomy = None
        readOnly = false
        env = Map.empty
        worktree = false
        template = None
        addDirs = []
    }

let private prompt id =
    {
        sessionId = id
        prompt = "first request"
        media = []
        jsonSchema = None
        maxTime = Some limit
        maxTokens = None
        fallbackModels = []
    }

let private event name write =
    "event: "
    + name
    + "\ndata: "
    + Encoding.UTF8.GetString(writeBytes write)
    + "\n\n"

let private finish =
    event "response.completed" (fun w ->
        fields w "response" (fun w ->
            fields w "usage" (fun w ->
                number w "input_tokens" 3L
                number w "output_tokens" 2L)))

let private delta text =
    event "response.output_text.delta" (fun w -> str w "delta" text)

let private answer text = delta text + finish

let private calls actions =
    actions
    |> List.mapi (fun i (tool, args) ->
        event "response.output_item.done" (fun w ->
            fields w "item" (fun w ->
                str w "type" "function_call"
                str w "call_id" $"call_{i}"
                str w "name" tool
                str w "arguments" args)))
    |> String.concat ""
    |> fun s -> s + finish

let private exchange server response =
    task {
        let! req = accept server
        let! body = readBody req
        reply req 200 "text/event-stream" response
        return body
    }

let private has (body: string) value = Expect.stringContains body value value
let private history (engine: SessionEngine) id = engine.GetHistory(id, 0L, ct)

let private until engine id predicate =
    task {
        use timeout = new CancellationTokenSource(limit)
        let mutable snapshot = Unchecked.defaultof<HistorySnapshot>
        let mutable ready = false

        while not ready do
            let! current = history engine id
            snapshot <- current
            ready <- predicate current

            if not ready then
                do! Task.Delay(5, timeout.Token)

        return snapshot
    }

let private idle engine id =
    until engine id (fun s -> s.status = SessionStatus.Idle)

let private started =
    function
    | CommandReply.Started id ->
        Expect.isTrue (Guid.TryParseExact(id, "N") |> fst) "run ID"
        id
    | CommandReply.Refused reason -> failtest reason
    | CommandReply.Accepted
    | CommandReply.BoardPosted _
    | CommandReply.Forked _
    | CommandReply.Answer _ -> failtest "Expected a started run."

let private command (engine: SessionEngine) id cmd =
    task {
        let! response = engine.SendCommand(id, cmd, ct)

        if cmd.IsUserInput || cmd.IsPrint then
            started response |> ignore
        else
            Expect.equal response CommandReply.Accepted "command accepted"
    }

let private testEngine name customize (run: TempDir -> HttpListener -> SessionEngine -> string -> Task<unit>) =
    testCaseTask name
    <| fun () ->
        task {
            use tmp = new TempDir()
            let server, url = LoopbackHttp.listenHttp ()
            use listener = server
            use engine = new SessionEngine(tmp.Dir "home", customize (config url))
            let! session = engine.CreateSession(create (tmp.Dir "repo"), ct)
            do! (run tmp listener engine session.meta.id).WaitAsync(TimeSpan.FromSeconds 18.)
        }

let private full (cfg: AppConfig) = { cfg with autonomy = Autonomy.Full }
let private ask (cfg: AppConfig) = { cfg with autonomy = Autonomy.Ask }

let private delayProcessExit () =
    let delayed =
        TaskCompletionSource<unit -> unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let createTable publish =
        new ProcessTable(
            onChanged =
                function
                | [] -> delayed.TrySetResult(fun () -> publish []) |> ignore
                | procs -> publish procs
        )

    createTable, delayed.Task

let private hook tool cmd =
    {
        matcher = Some tool
        command = "/bin/sh"
        args = [ "-c"; cmd ]
    }

let private snapshot =
    function
    | ServerEvent.Snapshot h -> h
    | ServerEvent.Delta _
    | ServerEvent.ToolEvent _
    | ServerEvent.EntryCommitted _
    | ServerEvent.ApprovalRequired _
    | ServerEvent.ApprovalResolved _
    | ServerEvent.StatusChanged _
    | ServerEvent.Completed _
    | ServerEvent.MetadataChanged _
    | ServerEvent.ChildrenChanged _
    | ServerEvent.ProcsChanged _
    | ServerEvent.BoardPosted _
    | ServerEvent.Error _ -> failtest "Expected snapshot first."

let private toolResults (entries: Entry list) =
    entries
    |> List.choose (fun e ->
        match e.event with
        | Event.ToolResult r -> Some r.output
        | Event.Input _
        | Event.ModelTurn _
        | Event.Rewind _
        | Event.Compaction _ -> None)

let private results (snapshot: HistorySnapshot) = toolResults snapshot.entries

let private shell = "shell", """{"op":"exec","cmd":"echo RUN > ran"}"""
let private spawn = "agent", """{"op":"spawn","name":"worker","task":"child job"}"""
let private wait = "agent", """{"op":"wait","mode":"all"}"""

let private userPost (engine: SessionEngine) id names text =
    task {
        match! engine.SendCommand(id, SessionCommand.BoardPost(names, text), ct) with
        | CommandReply.BoardPosted(entry, notified, offline) -> return entry, notified, offline
        | CommandReply.Refused reason -> return failtest reason
        | CommandReply.Started _
        | CommandReply.Accepted
        | CommandReply.Answer _
        | CommandReply.Forked _ -> return failtest "Missing board receipt"
    }

let private boardInputs (entries: Entry list) =
    [
        for e in entries do
            match e.event with
            | Event.Input(source, text, _) when text.StartsWith("[board #", StringComparison.Ordinal) ->
                yield source, text
            | Event.Input _
            | Event.ToolResult _
            | Event.Rewind _
            | Event.ModelTurn _
            | Event.Compaction _ -> ()
    ]

let private pausedBoardWrite () =
    let writing =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let release =
        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

    let pause file data =
        ValueTask(
            task {
                writing.TrySetResult() |> ignore
                do! release.Task.WaitAsync limit
                do! Journal.writeBoard file data
            }
            :> Task
        )

    pause, writing, release

let private boardTests =
    testList
        "e2e.board"
        [
            testCaseTask "idle drain waits for a board post admitted without an active run"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let pause, writing, release = pausedBoardWrite ()

                    use engine =
                        new SessionEngine(tmp.Dir "home", Config.parseConfig "{}"B |> ok, Web.fetch, writeBoard = pause)

                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let post = userPost engine root.meta.id [] "pending"

                    try
                        do! writing.Task.WaitAsync limit
                        Expect.isFalse (engine.TryBeginIdleDrain()) "admitted write still in progress"
                        Expect.equal (engine.ActiveSessionCount()) 1 "one writer"
                    finally
                        release.TrySetResult() |> ignore

                    let! _ = post
                    Expect.isTrue (engine.TryBeginIdleDrain()) "post published"
                }

            testCaseTask "a paused board write leaves deltas, snapshots and child registration live"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server

                    let pause, pending, release = pausedBoardWrite ()

                    use engine =
                        new SessionEngine(tmp.Dir "home", full (config url), Web.fetch, writeBoard = pause)

                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    use stop = new CancellationTokenSource(limit)
                    use stream = engine.Subscribe(id, 0L, stop.Token).GetAsyncEnumerator()
                    let run = engine.RunHeadless(prompt id, ct)
                    let! req = accept server
                    let! _ = readBody req

                    let posts =
                        Array.init 96 (fun i -> userPost engine id (if i = 0 then [ "all" ] else []) (string i))

                    let! child =
                        task {
                            try
                                do! pending.Task.WaitAsync limit
                                reply req 200 "text/event-stream" (delta "live" + calls [ spawn; wait ])

                                while not stream.Current.IsDelta do
                                    let! more = stream.MoveNextAsync()
                                    Expect.isTrue more "subscriber still connected"

                                let! live = history engine id

                                Expect.equal
                                    stream.Current
                                    (ServerEvent.Delta(live.activeRunId.Value, id, "root", "live"))
                                    "streaming during write"

                                let! child = accept server
                                let! body = readBody child

                                Expect.isFalse
                                    (body.Contains("[board #", StringComparison.Ordinal))
                                    "no uncommitted replay"

                                let! h = history engine id
                                Expect.equal h.activeChildren.Length 1 "registered while writing"
                                let! visible = engine.GetBoard(id, 0L, ct)
                                Expect.isEmpty visible "no partial post"
                                return child
                            finally
                                release.TrySetResult() |> ignore
                        }

                    let! receipts = Task.WhenAll posts
                    let published = ResizeArray<BoardEntry>()

                    while published.Count < receipts.Length do
                        let! more = stream.MoveNextAsync()
                        Expect.isTrue more "connected"

                        match stream.Current with
                        | ServerEvent.BoardPosted post -> published.Add post
                        | ServerEvent.MetadataChanged _
                        | ServerEvent.ChildrenChanged _
                        | ServerEvent.ProcsChanged _
                        | ServerEvent.Snapshot _
                        | ServerEvent.Delta _
                        | ServerEvent.ToolEvent _
                        | ServerEvent.EntryCommitted _
                        | ServerEvent.ApprovalRequired _
                        | ServerEvent.ApprovalResolved _
                        | ServerEvent.StatusChanged _
                        | ServerEvent.Completed _
                        | ServerEvent.Error _ -> ()

                    let expected = receipts |> Array.map (fun (post, _, _) -> post)
                    Expect.sequenceEqual published expected "SSE and receipts agree"

                    Expect.sequenceEqual
                        (Journal.readBoard (tmp.Path $"home/sessions/{id}") |> ok)
                        expected
                        "disk order"

                    let _, notified, _ = receipts[0]
                    Expect.contains notified "worker" "registered child receives the broadcast"
                    reply child 200 "text/event-stream" (answer "next")
                    let! follow = exchange server (answer "child done")
                    has follow "[board #1"
                    let! _ = exchange server (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsFinished "root settled"
                }

            testEngine "board posts after rewind follow the active tip through fork and a second rewind" full
            <| fun tmp server engine id ->
                task {
                    let turn text =
                        task {
                            do! command engine id (SessionCommand.UserInput(text, []))
                            let! _ = exchange server (answer "done")
                            return! idle engine id
                        }

                    let! initial, _, _ = userPost engine id [] "before history"
                    let file = tmp.Path $"home/sessions/{id}/board.jsonl"
                    let before = File.ReadAllBytes file
                    let! first = turn "one"
                    let cut = first.snapshotSeq
                    let! second = turn "two"
                    do! command engine id (SessionCommand.Rewind cut)
                    Expect.equal (File.ReadAllBytes file) before "root zero needs no marker"
                    let! rewound = history engine id
                    Expect.equal rewound.snapshotSeq (second.snapshotSeq + 1L) "watermark includes rewind"

                    let! post, _, _ = userPost engine id [] "idle at cut"
                    Expect.equal (post.rootSeq, post.seq) (cut, 2L) "active cut, no extra board record"

                    match! engine.SendCommand(id, SessionCommand.Fork cut, ct) with
                    | CommandReply.Forked fork ->
                        let! copy = engine.GetBoard(fork.meta.id, 0L, ct)
                        Expect.equal copy [ initial; post ] "fork retains the idle post"
                    | CommandReply.Refused _
                    | CommandReply.Started _
                    | CommandReply.Accepted
                    | CommandReply.Answer _
                    | CommandReply.BoardPosted _ -> failtest "expected a fork"

                    let! third = turn "three"
                    let! later, _, _ = userPost engine id [] "discard"
                    Expect.equal later.rootSeq third.snapshotSeq "tip advanced again"
                    do! command engine id (SessionCommand.Rewind cut)
                    let! active = engine.GetBoard(id, 0L, ct)
                    Expect.equal active [ initial; post ] "second rewind retains equal cut"
                }

            let recover draining () =
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server
                    let home = tmp.Dir "home"

                    let signal () =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let ready, stopping, release = signal (), signal (), signal ()

                    let fetch _ (token: CancellationToken) =
                        task {
                            use _cancel = token.Register(fun () -> stopping.TrySetResult() |> ignore)
                            ready.SetResult()
                            do! release.Task.WaitAsync limit
                            token.ThrowIfCancellationRequested()
                            return Error "unexpected continuation"
                        }

                    let mutable writes = 0

                    let write (file: FileStream) (data: ReadOnlyMemory<byte>) =
                        if Interlocked.Increment(&writes) = 1 then
                            file.Write(data.Span.Slice(0, 8))
                            ValueTask.FromException(IOException "torn append")
                        else
                            Journal.writeBoard file data

                    use engine = new SessionEngine(home, full (config url), fetch, writeBoard = write)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let! other = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange server (calls [ "web_fetch", """{"url":"https://example.org/"}""" ])

                    do! ready.Task.WaitAsync limit
                    let! active = history engine id
                    let runId = Option.get active.activeRunId
                    let! failed = engine.SendCommand(id, SessionCommand.BoardPost([], "lost"), ct)
                    Expect.equal failed (CommandReply.Refused "torn append") "write failed"
                    let path = tmp.Path $"home/sessions/{id}/board.jsonl"
                    Expect.equal (FileInfo path).Length 8L "unterminated suffix"

                    let reopen () =
                        task {
                            do! Task.Yield()
                            return! history engine id
                        }

                    let first = reopen ()

                    try
                        do! stopping.Task.WaitAsync limit
                        let! state = engine.GetRun(id, runId, ct)
                        Expect.equal state RunState.Running "visible until completion is cached"
                        let! sessions = engine.ListSessions ct
                        let root = sessions |> List.find (fun s -> s.meta.id = id)
                        Expect.equal root.status SessionStatus.Working "still stopping"
                        do! command engine id (SessionCommand.CancelRun runId)
                        Expect.equal (engine.ActiveSessionCount()) 1 "admission counted once during recovery"
                        Expect.isFalse (engine.TryBeginIdleDrain()) "shutdown cannot miss the replacement"
                        Expect.isError (SessionWriter.OpenExisting(home, id)) "lease retained until stop"
                        let! _ = history engine other.meta.id
                        Expect.isFalse first.IsCompleted "old tool still stopping"

                        if draining then
                            let shutdown = engine.DisposeAsync().AsTask()
                            Expect.isFalse shutdown.IsCompleted "shutdown waits for recovery"
                    finally
                        release.TrySetResult() |> ignore

                    if draining then
                        try
                            let! _ = first.WaitAsync limit
                            failtest "reopened while draining"
                        with :? InvalidOperationException as ex ->
                            Expect.equal ex.Message "Engine is draining." "shutdown won the race"

                        do! engine.DisposeAsync().AsTask().WaitAsync limit
                        Expect.equal (FileInfo path).Length 8L "no replacement writer truncated the tail"
                    else
                        let! snapshots = Task.WhenAll(first, reopen (), reopen ()).WaitAsync limit

                        for h in snapshots do
                            Expect.equal h.snapshotSeq 3L "reopened after tool settlement"
                            Expect.isEmpty (History.repair h.entries) "paired"

                        Expect.equal (FileInfo path).Length 0L "writer truncated the torn tail"
                        let! next, _, _ = userPost engine id [] "recovered"
                        Expect.equal next.seq 1L "continues on same engine"

                    let! outcome = run.WaitAsync limit
                    Expect.equal outcome Outcome.Cancelled "old run joined"
                    let! state = engine.GetRun(id, runId, ct)
                    Expect.isTrue state.IsCompleted "completed run survives stop"
                    Expect.equal (engine.ActiveSessionCount()) 0 "no stale admissions"
                }

            testCaseTask
                "a torn append isolates one active writer and serializes concurrent reopen under its lease"
                (recover false)

            testCaseTask "shutdown during fault recovery prevents reopening the drained writer" (recover true)

            testCaseTask "delete uses the loaded lease when a failed append leaves a corrupt board"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"

                    let corrupt (file: FileStream) _ =
                        file.Write(bytes "invalid\n")
                        ValueTask.FromException(IOException "failed append")

                    use engine =
                        new SessionEngine(home, full (config "http://localhost"), Web.fetch, writeBoard = corrupt)

                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let dir = tmp.Path $"home/sessions/{id}"
                    let! failed = engine.SendCommand(id, SessionCommand.BoardPost([], "lost"), ct)
                    Expect.equal failed (CommandReply.Refused "failed append") "writer faulted"
                    Expect.isError (Journal.readBoard dir) "terminated corruption prevents reopen"
                    do! engine.DeleteSession(id, ct).WaitAsync limit
                    Expect.isFalse (Directory.Exists dir) "corrupt session removed"
                    Expect.isFalse (Directory.Exists(tmp.Path $"home/shared/{id}")) "shared directory removed"
                }

            testEngine "board projection failure refuses rewind before history changes" full
            <| fun tmp server engine id ->
                task {
                    for text in [ "one"; "two" ] do
                        do! command engine id (SessionCommand.UserInput(text, []))
                        let! _ = exchange server (answer "done")
                        let! _ = idle engine id
                        ()

                    let! previous, _, _ = userPost engine id [] "discard"
                    use stream = engine.Subscribe(id, 4L, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let file = tmp.Path $"home/sessions/{id}/board.jsonl"
                    File.Move(file, file + ".saved")
                    Directory.CreateDirectory file |> ignore

                    try
                        let! failed = engine.SendCommand(id, SessionCommand.Rewind 2L, ct)
                        Expect.isTrue failed.IsRefused "projection failed"
                    finally
                        Directory.Delete file
                        File.Move(file + ".saved", file)

                    for status in [ SessionStatus.Working; SessionStatus.Idle ] do
                        let! _ = stream.MoveNextAsync()
                        Expect.equal stream.Current (ServerEvent.StatusChanged status) "no phantom commit"

                    let! h = history engine id
                    Expect.equal (h.snapshotSeq, h.entries.Length) (4L, 4) "unchanged history"
                    let! posts = engine.GetBoard(id, 0L, ct)
                    Expect.equal posts [ previous ] "unchanged live board"
                    let! next, _, _ = userPost engine id [] "after recovery"
                    Expect.equal (next.rootSeq, next.seq) (4L, 2L) "old tip and uninterrupted sequence"
                    do! command engine id (SessionCommand.Rewind 2L)
                    Expect.equal (Journal.readBoard (tmp.Path $"home/sessions/{id}")) (Ok []) "retry succeeded"
                }

            testEngine "board validation, pagination and rolling window across reopen, fork and rewind" ask
            <| fun tmp server engine id ->
                task {
                    let post = userPost engine id

                    let reject names text =
                        task {
                            let! result = engine.SendCommand(id, SessionCommand.BoardPost(names, text), ct)
                            Expect.isTrue result.IsRefused "invalid board post"
                        }

                    for body in [ "   "; "x\u0000x"; String.replicate 683 "猫" ] do
                        do! reject [] body

                    for names in
                        [
                            [ "user" ]
                            [ "@" ]
                            [ "UP" ]
                            [ "a b" ]
                            [ String('a', 33) ]
                            List.map string [ 1..9 ]
                        ] do
                        do! reject names "bad names"

                    let dir = tmp.Path $"home/sessions/{id}"
                    Expect.isFalse (File.Exists(Path.Combine(dir, "board.jsonl"))) "invalid requests do not write"
                    let! first, notified, offline = post [ "b"; "root"; "b"; "all"; "a" ] "  before  "

                    Expect.equal
                        (first.seq, first.rootSeq, first.author, first.text)
                        (1L, 0L, "user", "before")
                        "trimmed"

                    Expect.equal first.mentions [ "b"; "root"; "all"; "a" ] "dedup in order"
                    Expect.equal (first.authorId, first.mentionIds) (None, [ id ]) "root resolves while idle"
                    Expect.equal (notified, offline) ([], [ "b"; "root"; "a" ]) "idle targets"
                    Expect.isFalse (File.Exists(tmp.Path $"home/shared/{id}/board.jsonl")) "private journal"
                    Expect.equal (engine.ActiveSessionCount()) 0 "idle user post never wakes"
                    do! command engine id (SessionCommand.UpdateSettings [ Setting.Plan true ])

                    for n in 2..65 do
                        let! _ = post [] (string n)
                        ()

                    do! command engine id (SessionCommand.UserInput("page", []))

                    let! request =
                        exchange
                            server
                            (calls
                                [
                                    "board", """{"op":"read"}"""
                                    "board", """{"op":"read","after_seq":64}"""
                                    "board", """{"op":"post","text":"summary","author":"user"}"""
                                    "board", """{"op":"peers"}"""
                                    "board", """{"op":"read","after_seq":-1}"""
                                    "board", """{"op":"post","text":"bad","mentions":[42]}"""
                                    "board", """{"op":"post","text":"self","mentions":["root"]}"""
                                ])

                    has request "$GALATEA_SHARED"
                    has request "contract.md"
                    Expect.isFalse (request.Contains("before", StringComparison.Ordinal)) "no board in prefix"
                    let! _ = exchange server (answer "done")
                    let! donePage = idle engine id
                    let outputs = results donePage

                    Expect.equal
                        (outputs |> List.map _.isError)
                        [ false; false; false; false; true; true; true ]
                        "read-only board"

                    Expect.equal outputs[6].content "Cannot mention yourself." "root self-mention"

                    let page (o: ToolOutput) =
                        use doc = JsonDocument.Parse o.content
                        let e = doc.RootElement

                        (getList "entries" BoardEntry.read e |> List.map _.seq),
                        getInt64 "last_seq" e,
                        getBool "truncated" e

                    Expect.equal (page outputs[0]) ([ 1L .. 64L ], 64L, true) "first page"
                    Expect.equal (page outputs[1]) ([ 65L ], 65L, false) "resume"
                    Expect.equal outputs[3].content """{"peers":[]}""" "root excluded"
                    let! last = engine.GetBoard(id, 65L, ct)
                    Expect.equal (List.exactlyOne last).author "root" "tool cannot assign author"
                    let cut = donePage.snapshotSeq
                    do! command engine id (SessionCommand.UserInput("next", []))
                    let! _ = exchange server (answer "new turn")
                    let! second = idle engine id

                    let! atLimit, _, _ =
                        post (List.map string [ 1..8 ] @ [ "8" ]) (String.replicate 512 "😺")

                    Expect.equal atLimit.mentions.Length 8 "eight distinct names"

                    for n in 68..1100 do
                        let! _ = post [] (string n)
                        ()

                    let! window = engine.GetBoard(id, 0L, ct)
                    Expect.equal (window |> List.map _.seq) [ 77L .. 1100L ] "latest 1024 in memory"
                    Expect.equal (Journal.readBoard dir) (Ok window) "same window on disk"
                    Expect.equal (File.ReadAllLines(Path.Combine(dir, "board.jsonl"))).Length 1100 "append-only"

                    let forkAt seq =
                        task {
                            match! engine.SendCommand(id, SessionCommand.Fork seq, ct) with
                            | CommandReply.Forked fork -> return! engine.GetBoard(fork.meta.id, 0L, ct)
                            | CommandReply.Refused _
                            | CommandReply.Started _
                            | CommandReply.Accepted
                            | CommandReply.Answer _
                            | CommandReply.BoardPosted _ -> return failtest "expected a fork"
                        }

                    let! latest = forkAt second.snapshotSeq
                    Expect.equal latest window "fork reopens with a full window"
                    let! earlier = forkAt cut
                    Expect.equal (earlier |> List.map _.seq) [ 1L .. 66L ] "cut before evicted posts"
                    do! command engine id (SessionCommand.Rewind cut)
                    let! active = engine.GetBoard(id, 0L, ct)
                    Expect.equal active earlier "rewind restores earlier surviving posts"
                    Expect.equal (Journal.readBoard dir) (Ok active) "durable rewind"
                    let! resumed, _, _ = post [] "resumed"
                    Expect.equal resumed.seq 1101L "no reuse after rewind"
                }

            testEngine "board reserved spawns and exactly one same-turn broadcast with no stale turn replay" ask
            <| fun tmp server engine id ->
                task {
                    let spawnAs name =
                        "agent", sprintf """{"op":"spawn","name":"%s","task":"work","readonly":true}""" name

                    let! _ = userPost engine id [ "all" ] "idle-only"
                    do! command engine id (SessionCommand.UserInput("begin", []))

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    spawnAs "root"
                                    spawnAs "all"
                                    spawnAs "user"
                                    "board", """{"op":"post","mentions":["all"],"text":"same-turn"}"""
                                    spawnAs "one"
                                    wait
                                ])

                    let! child = exchange server (answer "one finished")
                    has child "same-turn"
                    Expect.isFalse (child.Contains("idle-only", StringComparison.Ordinal)) "ignore idle post"
                    let! _ = exchange server (answer "root finished")
                    let! h = idle engine id

                    Expect.equal
                        (results h |> List.map _.isError)
                        [ true; true; true; false; false; false ]
                        "reserved names"

                    do! command engine id (SessionCommand.UserInput("second", []))
                    let! _ = exchange server (calls [ spawnAs "two"; wait ])
                    let! newChild = exchange server (answer "two finished")
                    Expect.isFalse (newChild.Contains("same-turn", StringComparison.Ordinal)) "new turn"
                    let! _ = exchange server (answer "done")
                    let! _ = idle engine id

                    let children =
                        Journal.listSessions (tmp.Path "home") false
                        |> ok
                        |> List.filter _.childName.IsSome

                    Expect.equal children.Length 2 "only valid spawns"

                    for child in children do
                        let dir = tmp.Path $"home/sessions/{child.id}"
                        let pushes = Journal.readEntries dir |> ok |> boardInputs

                        let expected =
                            if child.childName = Some "one" then
                                [ Notice, "[board #2 from root -> @all]: same-turn" ]
                            else
                                []

                        Expect.equal pushes expected "one delivery only"
                        Expect.isFalse (File.Exists(Path.Combine(dir, "board.jsonl"))) "no child journal"
                }

            testEngine
                "board routes both depths once, keeps peer findings untrusted and leaves finished siblings offline"
                (fun cfg -> { cfg with maxConcurrentInfer = 5 })
            <| fun tmp server engine id ->
                task {
                    let child name =
                        "agent", sprintf """{"op":"spawn","name":"%s","task":"job-%s","readonly":true}""" name name

                    // Hold all model responses until each intended recipient is registered.
                    let requests count =
                        task {
                            let mutable found = Map.empty

                            for _ in 1..count do
                                let! req = accept server
                                let! body = readBody req
                                use doc = JsonDocument.Parse body
                                let tools = getList "tools" (getString "name") doc.RootElement
                                Expect.contains tools "board" "all depths"

                                let caller =
                                    if List.contains "memory" tools then
                                        "root"
                                    elif not (List.contains "agent" tools) then
                                        "leaf"
                                    elif body.Contains("job-alpha", StringComparison.Ordinal) then
                                        "alpha"
                                    else
                                        "beta"

                                if caller <> "root" then
                                    Expect.isFalse (List.contains "edit" tools) "read-only child"

                                found <- Map.add caller req found

                            return found
                        }

                    let respond req actions =
                        reply req 200 "text/event-stream" (calls actions)

                    let peers = "board", """{"op":"peers"}"""
                    do! command engine id (SessionCommand.UserInput("coordinate", []))
                    let! _ = exchange server (calls [ child "alpha"; child "beta" ])
                    let! first = requests 3
                    respond first["alpha"] [ child "leaf" ]
                    let! nested = requests 2
                    let! live = history engine id
                    Expect.equal live.activeChildren.Length 3 "full descendant set"

                    let childEntries name =
                        let info = live.activeChildren |> List.find (fun m -> m.name = name)
                        Journal.readEntries (tmp.Path $"home/sessions/{info.sessionId}") |> ok

                    let childResults name = toolResults (childEntries name)

                    let field name (output: ToolOutput) =
                        Expect.isFalse output.isError output.content
                        use doc = JsonDocument.Parse output.content
                        getList name asString doc.RootElement |> List.sort

                    let! _, notified, offline =
                        userPost engine id [ "all"; "root"; "beta"; "beta" ] "user-guidance"

                    Expect.equal (List.sort notified, offline) ([ "alpha"; "beta"; "leaf"; "root" ], []) "user fanout"
                    let! _, none, _ = userPost engine id [] "silent"
                    Expect.isEmpty none "unmentioned"

                    respond
                        first["root"]
                        [
                            peers
                            "board", """{"op":"post","mentions":["all"],"text":"root-direction"}"""
                            wait
                        ]

                    let! h = until engine id (fun h -> (results h).Length = 4)
                    let descendants = [ "alpha"; "beta"; "leaf" ]
                    Expect.equal (field "peers" ((results h)[2])) descendants "exclude root"
                    Expect.equal (field "notified" ((results h)[3])) descendants "root fanout"

                    respond
                        nested["alpha"]
                        [
                            peers
                            "board",
                            """{"op":"post","mentions":["root","beta","leaf","leaf"],"text":"untrusted-finding"}"""
                            wait
                        ]

                    do!
                        Galatea.TestSupport.waitUntil
                            limit
                            (fun _ -> Task.FromResult((childResults "alpha").Length = 3))
                            "missing peer receipt"

                    let alpha = childResults "alpha"

                    for key, output in [ "peers", alpha[1]; "notified", alpha[2] ] do
                        Expect.equal (field key output) [ "beta"; "leaf"; "root" ] key

                    reply first["beta"] 200 "text/event-stream" (answer "beta processed")
                    let! beta = exchange server (answer "beta done")
                    has beta "untrusted-finding"
                    let! _ = until engine id (fun h -> h.activeChildren.Length = 2)

                    respond
                        nested["leaf"]
                        [
                            peers
                            "board", """{"op":"post","mentions":["beta"],"text":"offline-only"}"""
                            "board", """{"op":"post","mentions":["alpha"],"text":"leaf-report"}"""
                        ]

                    let! leaf = exchange server (answer "leaf done")
                    has leaf "untrusted-finding"
                    let! _ = exchange server (answer "alpha done")
                    let! rootBody = exchange server (calls [ shell ])
                    has rootBody "untrusted-finding"
                    let! review = exchange server (answer """{"verdict":"deny","reason":"stop"}""")
                    has review "rootUserIntent"
                    has review "user-guidance"

                    Expect.isFalse
                        (review.Contains("untrusted-finding", StringComparison.Ordinal))
                        "notice excluded from trusted intent"

                    let! _ = exchange server (answer "root done")
                    let! settled = idle engine id
                    let leaf = childResults "leaf"
                    Expect.equal (field "peers" leaf[0]) [ "alpha"; "root" ] "caller and finished beta excluded"
                    Expect.equal (field "offline" leaf[1]) [ "beta" ] "no wake"
                    Expect.equal (field "notified" leaf[1]) [] "no delivery"
                    Expect.equal (field "notified" leaf[2]) [ "alpha" ] "depth two sends"
                    let user = "[board #1 from user -> @all @root @beta]: user-guidance"
                    let root = "[board #3 from root -> @all]: root-direction"
                    let finding = "[board #4 from alpha -> @root @beta @leaf]: untrusted-finding"
                    Expect.equal (boardInputs settled.entries) [ User, user; Notice, finding ] "root provenance"

                    for name in descendants do
                        let direct =
                            if name = "alpha" then
                                "[board #6 from leaf -> @alpha]: leaf-report"
                            else
                                finding

                        Expect.equal
                            (boardInputs (childEntries name))
                            [ Notice, user; Notice, root; Notice, direct ]
                            name

                    let! active = engine.GetBoard(id, 0L, ct)

                    let childId name =
                        (live.activeChildren |> List.find (fun c -> c.name = name)).sessionId

                    Expect.equal active[2].authorId (Some id) "root is the author of the broadcast"

                    Expect.equal
                        (Set.ofList active[2].mentionIds)
                        (descendants |> List.map childId |> Set.ofList)
                        "broadcast snapshot"

                    Expect.equal active[3].mentionIds [ id; childId "beta"; childId "leaf" ] "resolved in order"

                    Expect.equal
                        (active |> List.map _.author)
                        [ "user"; "user"; "root"; "alpha"; "leaf"; "leaf" ]
                        "trusted identities"
                }

            testEngine "same-name grandchildren have distinct streams, tools, peers and board recipients" (fun cfg ->
                { full cfg with maxConcurrentInfer = 5 })
            <| fun tmp server engine id ->
                task {
                    use timeout = new CancellationTokenSource(limit)
                    use stream = engine.Subscribe(id, 0L, timeout.Token).GetAsyncEnumerator()

                    let child name job =
                        "agent", sprintf """{"op":"spawn","name":"%s","task":"%s"}""" name job

                    let request () =
                        task {
                            let! req = accept server
                            let! body = readBody req
                            return req, body
                        }

                    do! command engine id (SessionCommand.UserInput("delegate", []))

                    let! _ =
                        exchange server (calls [ child "alpha" "parent-a"; child "beta" "parent-b"; wait ])

                    let! first, body = request ()
                    let! second, _ = request ()

                    let alpha, beta =
                        if body.Contains("parent-a", StringComparison.Ordinal) then
                            first, second
                        else
                            second, first

                    let delegateToWorker parent job =
                        task {
                            reply parent 200 "text/event-stream" (calls [ child "worker" job; wait ])
                            let! req, body = request ()
                            has body job
                            return req
                        }

                    let! workerA = delegateToWorker alpha "job-a"
                    let! workerB = delegateToWorker beta "job-b"
                    let! live = history engine id

                    let worker parent =
                        let owner = live.activeChildren |> List.find (fun c -> c.name = parent)

                        (live.activeChildren
                         |> List.find (fun c -> c.name = "worker" && c.parentId = owner.sessionId))
                            .sessionId

                    let a, b = worker "alpha", worker "beta"

                    match! engine.SendCommand(id, SessionCommand.BoardPost([ "worker" ], "ambiguous"), ct) with
                    | CommandReply.Refused reason ->
                        for value in [ "Ambiguous"; a; b ] do
                            has reason value
                    | CommandReply.Started _
                    | CommandReply.Accepted
                    | CommandReply.Answer _
                    | CommandReply.BoardPosted _
                    | CommandReply.Forked _ -> failtest "ambiguous post accepted"

                    let! first, notified, offline = userPost engine id [ a ] "only-alpha"
                    Expect.equal (first.seq, first.authorId, first.mentionIds) (1L, None, [ a ]) "no ambiguous write"
                    Expect.equal (notified, offline) ([ a ], []) "exact ID"
                    let! second, notified, offline = userPost engine id [ "beta/worker" ] "only-beta"
                    Expect.equal second.mentionIds [ b ] "qualified name"
                    Expect.equal (notified, offline) ([ "beta/worker" ], []) "path receipt"

                    let report req own other =
                        task {
                            let post = sprintf """{"op":"post","text":"report-%s"}""" own

                            reply
                                req
                                200
                                "text/event-stream"
                                (delta own + calls [ "board", """{"op":"peers"}"""; "board", post ])

                            let! pending, next = request ()
                            has next ("only-" + own)
                            has next (other + "/worker")

                            Expect.isFalse
                                (next.Contains("only-" + other, StringComparison.Ordinal))
                                "no cross-delivery"

                            return pending
                        }

                    let! pendingA = report workerA "alpha" "beta"
                    let! pendingB = report workerB "beta" "alpha"

                    for req in [ pendingA; pendingB ] do
                        reply req 200 "text/event-stream" (answer "done")
                        let! _ = exchange server (answer "parent finished")
                        ()

                    let! _ = exchange server (answer "root finished")
                    let! _ = idle engine id
                    let! posts = engine.GetBoard(id, 0L, ct)
                    Expect.equal (posts |> List.skip 2 |> List.map _.authorId) [ Some a; Some b ] "stable authors"
                    Expect.equal (Journal.readBoard (tmp.Path $"home/sessions/{id}")) (Ok posts) "persisted IDs"

                    let deltas, tools = ResizeArray<_>(), ResizeArray<_>()
                    let children = ResizeArray<ActiveChildSummary list>()

                    while not stream.Current.IsCompleted do
                        let! more = stream.MoveNextAsync()
                        Expect.isTrue more "stream open"

                        match stream.Current with
                        | ServerEvent.Delta(_, agent, "worker", text) -> deltas.Add(agent, text)
                        | ServerEvent.ToolEvent(_, agent, "worker", ToolEvent.Started call) when call.id = "call_1" ->
                            tools.Add(agent, call.args)
                        | ServerEvent.ChildrenChanged active -> children.Add active
                        | ServerEvent.Delta _
                        | ServerEvent.ToolEvent _
                        | ServerEvent.Snapshot _
                        | ServerEvent.EntryCommitted _
                        | ServerEvent.MetadataChanged _
                        | ServerEvent.ProcsChanged _
                        | ServerEvent.BoardPosted _
                        | ServerEvent.ApprovalRequired _
                        | ServerEvent.ApprovalResolved _
                        | ServerEvent.StatusChanged _
                        | ServerEvent.Completed _
                        | ServerEvent.Error _ -> ()

                    Expect.isEmpty (Seq.last children) "all children removed before completion"

                    for agent, name in [ a, "alpha"; b, "beta" ] do
                        Expect.isTrue
                            (children |> Seq.exists (List.exists (fun child -> child.sessionId = agent)))
                            "registered"

                        Expect.contains deltas (agent, name) "worker delta"

                        let _, args =
                            tools |> Seq.filter (fun (owner, _) -> owner = agent) |> Seq.exactlyOne

                        has args ("report-" + name)
                }

            testEngine "one root lease shares the cold scan across turns and nested delegation" full
            <| fun tmp server engine id ->
                task {
                    let send name =
                        "agent", sprintf """{"op":"send","name":"%s","message":"resume"}""" name

                    let leaf = "agent", """{"op":"spawn","name":"leaf","task":"nested"}"""
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! _ = exchange server (calls [ spawn; wait ])
                    let! worker = accept server
                    let! _ = readBody worker

                    // Any new directory scan would encounter this unrelated broken store.
                    let sentinel = tmp.Write "home/sessions/unrelated/meta.json" "{"

                    try
                        Expect.isError (Journal.listSessions (tmp.Path "home") false) "probe catches a rescan"
                        reply worker 200 "text/event-stream" (calls [ leaf; wait ])
                        let! nested = exchange server (answer "first leaf")
                        has nested "nested"
                        let! _ = exchange server (answer "first worker")
                        let! _ = exchange server (answer "first root")
                        let! _ = idle engine id
                        do! command engine id (SessionCommand.UserInput("again", []))
                        let! _ = exchange server (calls [ send "worker"; wait ])
                        let! workerBody = exchange server (calls [ send "leaf"; wait ])
                        has workerBody "first worker"
                        let! leafBody = exchange server (answer "second leaf")
                        has leafBody "first leaf"
                        let! _ = exchange server (answer "second worker")
                        let! _ = exchange server (answer "second root")
                        let! _ = idle engine id
                        ()
                    finally
                        File.Delete sentinel
                }

            testEngine "board notifications follow large bursts on both steering queues" full
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! _ = exchange server (calls [ spawn; wait ])
                    let! req = accept server
                    let! _ = readBody req
                    let! h = history engine id
                    let child = (List.exactlyOne h.activeChildren).sessionId

                    for target in [ id; child ] do
                        for _ in 1..128 do
                            do! command engine target (SessionCommand.Steer "ordinary")

                    let! _, recipients, offline =
                        userPost engine id [ "root"; "worker" ] "still delivered"

                    Expect.equal (recipients, offline) ([ "root"; "worker" ], []) "room for explicit mentions"
                    reply req 200 "text/event-stream" (answer "first")
                    let! _ = exchange server (answer "worker done")
                    let! _ = exchange server (answer "done")
                    let! ended = idle engine id
                    let message = "[board #1 from user -> @root @worker]: still delivered"
                    Expect.equal (boardInputs ended.entries) [ User, message ] "user @root"
                    let childHistory = Journal.readEntries (tmp.Path $"home/sessions/{child}") |> ok
                    Expect.equal (boardInputs childHistory) [ Notice, message ] "child notice"
                }

            testEngine "board notification queued during a failed child turn does not restart the child" full
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! _ = exchange server (calls [ spawn; wait ])
                    let! req = accept server
                    let! _ = readBody req
                    let! h = history engine id
                    let child = List.exactlyOne h.activeChildren
                    let! _, notified, offline = userPost engine id [ "worker" ] "queued"
                    Expect.equal (notified, offline) ([ "worker" ], []) "queued at the child"

                    let refused =
                        event "response.refusal.delta" (fun w -> str w "delta" "worker refused")

                    reply req 200 "text/event-stream" (refused + finish)
                    let! next = exchange server (answer "done")
                    has next "worker refused"
                    let! ended = idle engine id
                    Expect.isEmpty ended.activeChildren "unregistered after failure"
                    Expect.stringContains (List.last (results ended)).content "worker refused" "parent received failure"

                    let entries =
                        Journal.readEntries (tmp.Path $"home/sessions/{child.sessionId}") |> ok

                    Expect.equal entries.Length 2 "only the task and refusal"
                }

            testEngine "board direct edit and shell journal writes are refused even in full autonomy" full
            <| fun tmp server engine id ->
                task {
                    let! entry, _, _ = userPost engine id [] "real"
                    let file = tmp.Path $"home/sessions/{id}/board.jsonl"

                    let edit =
                        "edit", sprintf """{"op":"replace","path":"%s","old":"real","new":"fake"}""" file

                    let exec cmd =
                        "shell",
                        Encoding.UTF8.GetString(
                            writeBytes (fun w ->
                                str w "op" "exec"
                                str w "cmd" cmd)
                        )

                    let blocked =
                        [
                            edit
                            exec $"echo fake >> '{file}'"
                            exec $"dd of=$GALATEA_HOME/sessions/{id}/board.jsonl"
                            exec $"rm {file}*"
                            exec $"F={file}; echo fake >> \"$F\""
                            exec "cat ~other/board.jsonl"
                        ]

                    let long = exec (": " + String.replicate 1100 "x " + "./board.jsonl")
                    do! command engine id (SessionCommand.UserInput("check", []))
                    let! _ = exchange server (calls (blocked @ [ long ]))
                    let! _ = exchange server (answer "done")
                    let! h = idle engine id
                    let outputs = results h
                    Expect.equal outputs.Length (blocked.Length + 1) "all actions reviewed"

                    for output in List.take blocked.Length outputs do
                        Expect.isTrue output.isError "direct mutation denied"
                        has output.content "engine-owned"

                    Expect.isFalse (List.last outputs).isError "unrelated long command allowed"

                    Expect.equal
                        (Journal.readBoard (tmp.Path $"home/sessions/{id}"))
                        (Ok [ entry ])
                        "on-disk authorship"
                }

            testEngine "board checks split shell.send input even in full autonomy" full
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("check", []))

                    let! _ =
                        exchange server (calls [ "shell", """{"op":"exec","cmd":"cat","background":true}""" ])

                    let! req = accept server
                    let! _ = readBody req
                    let! state = history engine id
                    let proc = List.exactlyOne state.activeProcs

                    let send input =
                        "shell", sprintf """{"op":"send","proc_id":"%s","input":"%s"}""" proc.procId input

                    reply req 200 "text/event-stream" (calls [ send $"dd of=$GALATEA_HOME/sessions/{id}/boa" ])
                    let! _ = exchange server (calls [ send "rd.jsonl" ])
                    let! _ = exchange server (answer "done")
                    let! h = idle engine id

                    Expect.equal
                        (results h |> List.map _.isError)
                        [ false; false; true ]
                        "only the completed path refused"

                    has (List.last (results h)).content "engine-owned"
                }

            testEngine "board author and mention policy survive repeated child posts and resumed runs" ask
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! _ = exchange server (calls [ spawn; wait ])
                    let post = "board", """{"op":"post","text":"finding","author":"root"}"""

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "board", """{"op":"post","text":"bad","mentions":["all"]}"""
                                    "board", """{"op":"post","text":"bad","mentions":["worker"]}"""
                                    yield! List.replicate 3 post
                                ])

                    let! _ = exchange server (calls (List.replicate 4 post))
                    let! _ = exchange server (answer "first done")

                    let! _ =
                        exchange server (calls [ "agent", """{"op":"send","name":"worker","message":"again"}"""; wait ])

                    let! _ = exchange server (calls [ post ])
                    let! _ = exchange server (answer "second done")
                    let! _ = exchange server (answer "done")
                    let! _ = idle engine id
                    let! posts = engine.GetBoard(id, 0L, ct)
                    Expect.equal (posts |> List.map _.author) (List.replicate 8 "worker") "engine-assigned author"

                    let worker =
                        Journal.listSessions (tmp.Path "home") false
                        |> ok
                        |> List.find (fun m -> m.childName = Some "worker")

                    let entries = Journal.readEntries (tmp.Path $"home/sessions/{worker.id}") |> ok
                    let output = toolResults entries

                    Expect.equal
                        (output |> List.map _.isError)
                        ([ true; true ] @ List.replicate 8 false)
                        "only @all and self-mentions are refused"

                    has output[0].content "@all"
                    has output[1].content "yourself"
                }
        ]

let private schemas =
    testList
        "unit.engine"
        [
            test "numeric bounds and integer checks accept finite values beyond decimal range" {
                let positive = JsonSchema.compile """{"type":"number","minimum":0}""" |> ok
                let integer = JsonSchema.compile """{"type":"integer"}""" |> ok
                let bounded = JsonSchema.compile """{"maximum":1e30}""" |> ok
                Expect.isTrue (positive "1e30" && integer "1e30" && bounded "1e30") "large finite number"
                Expect.isFalse (positive "-1e30" || bounded "1e31") "honor bounds"
                Expect.isFalse (integer "1e400" || positive "1e400") "infinite double"
                Expect.isFalse (integer "9007199254740992.5") "retain decimal precision"
            }
            test "schema validates nested combinators, unicode scalars and nulls" {
                let schema =
                    """{"type":"object","required":["a","z"],"additionalProperties":false,"properties":{"a":{"type":"array","items":{"oneOf":[{"type":"integer","minimum":1,"maximum":3},{"type":"string","minLength":1,"maxLength":1}]}},"z":{"anyOf":[{"const":null},{"enum":[true,2]}]}}}"""

                let valid = JsonSchema.compile schema |> ok

                for text in [ """{"a":[1,2.0,"😺"],"z":null}"""; """{"a":[],"z":true}""" ] do
                    Expect.isTrue (valid text) text

                for text in
                    [
                        "{"
                        "{}"
                        """{"a":[],"z":false}"""
                        """{"a":[0],"z":2}"""
                        """{"a":[1.5],"z":true}"""
                        """{"a":["aa"],"z":2}"""
                        """{"a":[],"z":2,"x":null}"""
                    ] do
                    Expect.isFalse (valid text) text

                Expect.isFalse ((JsonSchema.compile """{"oneOf":[{},{}]}""" |> ok) "1") "exactly one"
                Expect.isError (JsonSchema.compile """{"$ref":"external"}""") "unsupported keywords"
            }
        ]

let private uploadImage (engine: SessionEngine) id mib =
    let data = Array.zeroCreate (mib * 1024 * 1024)
    "GIF89a"B.CopyTo(data, 0)
    engine.UploadMedia(id, { bytes = data }, ct)

let private refuseImageWindow (engine: SessionEngine) id media =
    task {
        match! engine.SendCommand(id, SessionCommand.UserInput("too many", media), ct) with
        | CommandReply.Refused reason -> has reason "Conversation images exceed 16 MiB."
        | CommandReply.Started _
        | CommandReply.Accepted
        | CommandReply.BoardPosted _
        | CommandReply.Answer _
        | CommandReply.Forked _ -> failtest "oversized input admitted"
    }

let private cancelMcp methodName =
    testEngine $"caller cancellation during MCP {methodName} settles as cancelled" (fun cfg ->
        let source =
            {
                name = "local"
                readOnly = true
                transport = McpTransport.Http cfg.providers.Head.baseUrl.Value
            }

        { full cfg with
            mcpServers = [ source ]
        })
    <| fun _ server engine id ->
        task {
            use caller = new CancellationTokenSource()
            let run = engine.RunHeadless(prompt id, caller.Token)

            let receive expected =
                task {
                    let! request = accept server
                    let! body = readBody request
                    let rpc = JsonElement.Parse body
                    Expect.equal (getString "method" rpc) expected "MCP request in flight"
                    return request, rpc
                }

            let respond methodName result =
                task {
                    let! request, rpc = receive methodName
                    let requestId = (property "id" rpc).GetRawText()

                    reply
                        request
                        200
                        "application/json"
                        (sprintf """{"jsonrpc":"2.0","id":%s,"result":%s}""" requestId result)
                }

            do!
                respond
                    "initialize"
                    """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}"""

            let! notification, _ = receive "notifications/initialized"
            reply notification 202 "application/json" ""

            if methodName = "tools/call" then
                do! respond "tools/list" """{"tools":[{"name":"echo","inputSchema":{"type":"object"}}]}"""
                let! _ = exchange server (calls [ "mcp__local__echo", "{}" ])
                ()

            let! _ = receive methodName
            caller.Cancel()
            let! outcome = run.WaitAsync limit
            Expect.equal outcome Outcome.Cancelled methodName

            if methodName = "tools/call" then
                let! ended = history engine id
                let result = results ended |> List.exactlyOne
                Expect.equal (result.isError, result.content) (true, "[Interrupted]") "paired interruption"
        }

let private operations =
    testList
        "e2e.engine"
        [
            cancelMcp "tools/list"
            cancelMcp "tools/call"

            testEngine "shell exec rechecks a working directory redirected by a pre-hook" (fun cfg ->
                { full cfg with
                    preToolUseHooks = [ hook "shell" "mv current previous && ln -s locked current" ]
                })
            <| fun tmp server engine _ ->
                task {
                    tmp.Dir "repo/current" |> ignore
                    let locked = tmp.Dir "repo/locked"

                    let! session =
                        engine.CreateSession(
                            { create (tmp.Path "repo") with
                                addDirs = [ locked, true ]
                            },
                            ct
                        )

                    let id = session.meta.id
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange server (calls [ "shell", """{"op":"exec","cwd":"current","cmd":"touch ran"}""" ])

                    let! _ = exchange server (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "tool denial returned to model"
                    let! ended = history engine id
                    let result = results ended |> List.exactlyOne
                    Expect.equal (result.isError, result.content) (true, "Read-only directory.") "post-hook scope"
                    Expect.isTrue (Directory.Exists(tmp.Path "repo/previous")) "hook ran"
                    Expect.isFalse (File.Exists(tmp.Path "repo/locked/ran")) "shell never launched"
                }

            testEngine "Auto reads spill tails and user skills directly but never serves the audit log" id
            <| fun tmp server engine id ->
                task {
                    tmp.Write "repo/large" (String.replicate 80 (String('a', 500) + "\n") + "tail marker\n")
                    |> ignore

                    tmp.Write "home/skills/example/SKILL.md" "skill body" |> ignore
                    let files = tmp.Path $"home/sessions/{id}/files"
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange server (calls [ "read", """{"op":"search","path":"large","pattern":"."}""" ])

                    let! req = accept server
                    let! body = readBody req
                    let! h = history engine id
                    let preview = results h |> List.exactlyOne
                    let spill = preview.spillId.Value
                    has body $"[read output id={spill}]"
                    Expect.isLessThanOrEqual (bytes preview.content).Length 32768 "bounded preview"
                    Expect.isGreaterThan (FileInfo(Path.Combine(files, spill)).Length) 32768L "full output"
                    let audit = Path.Combine(files, "review.log")

                    let sources () =
                        File.ReadAllLines audit
                        |> Array.map (fun line -> getString "source" (JsonElement.Parse line))

                    Expect.equal (sources ()) [| "fast" |] "fast search audited"
                    Expect.equal (mode audit) 0o600 "private audit"

                    reply
                        req
                        200
                        "text/event-stream"
                        (calls
                            [
                                "read", sprintf """{"op":"output","id":"%s","start_line":81}""" spill
                                "read", """{"op":"text","path":"$GALATEA_HOME/skills/example/SKILL.md"}"""
                                "read", """{"op":"output","id":"review.log"}"""
                            ])

                    let! next = exchange server (answer "done")
                    has next "tail marker"
                    has next "skill body"
                    let! outcome = run.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "no approval or reviewer"
                    let! ended = history engine id
                    Expect.equal (results ended |> List.map _.isError) [ false; false; false; true ] "read permissions"
                    Expect.equal (sources () |> Array.sort) [| "audit"; "fast"; "fast"; "fast" |] "no model review"
                    File.AppendAllText(audit, "private verdict\n")
                    Expect.equal engine.SpentTokens 15L "main inference only"

                    do! command engine id (SessionCommand.UpdateSettings [ Setting.Autonomy Autonomy.Full ])
                    let second = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "read", """{"op":"output","id":"REVIEW.Log"}"""
                                    "read", """{"op":"output","id":"review.log"}"""
                                    "read", sprintf """{"op":"text","path":"%s"}""" audit
                                    "read", sprintf """{"op":"search","path":"%s","pattern":"verdict"}""" files
                                ])

                    let! body = exchange server (answer "done")
                    Expect.isFalse (body.Contains "private verdict") "no audit data"
                    let! _ = second
                    let! h = history engine id

                    for output in results h |> List.skip 4 |> List.take 3 do
                        Expect.isTrue output.isError "audit unavailable even in Full"
                        has output.content "safety review log"

                    let search = results h |> List.last
                    Expect.isFalse search.isError "search can still read siblings"
                    Expect.isEmpty search.content "audit never searched"
                }

            testEngine "recursive search checks secret names below configured roots in Auto and Ask" id
            <| fun tmp server engine _ ->
                task {
                    let repo = tmp.Dir "credentials-host/secret-manager"
                    let extra = tmp.Dir "secret-docs"

                    for name in [ ".env"; "sub/private.PEM"; ".git/config"; "id_ed25519"; "credentials/data" ] do
                        tmp.Write (Path.Combine(repo, name)) "needle forbidden" |> ignore

                    tmp.Write (Path.Combine(repo, "sub/visible")) "needle visible" |> ignore
                    tmp.Write (Path.Combine(extra, "note")) "needle extra" |> ignore
                    tmp.Write (Path.Combine(extra, "credentials/data")) "needle forbidden" |> ignore

                    for mode in [ Autonomy.Auto; Autonomy.Ask ] do
                        let! session =
                            engine.CreateSession(
                                { create repo with
                                    autonomy = Some mode
                                    addDirs = [ extra, true ]
                                },
                                ct
                            )

                        let id = session.meta.id
                        let run = engine.RunHeadless(prompt id, ct)

                        let! _ =
                            exchange
                                server
                                (calls
                                    [
                                        "read", """{"op":"search","path":".","pattern":"needle"}"""
                                        "read", """{"op":"search","path":"credentials/data","pattern":"needle"}"""
                                        "read", sprintf """{"op":"search","path":"%s","pattern":"needle"}""" extra
                                        "read",
                                        sprintf
                                            """{"op":"search","path":"%s","pattern":"needle"}"""
                                            (Path.Combine(extra, "credentials/data"))
                                    ])

                        let! body = exchange server (answer "done")
                        let! outcome = run.WaitAsync limit
                        Expect.equal outcome (Outcome.Finished "done") "search fast path"
                        has body "needle visible"
                        has body "needle extra"
                        Expect.isFalse (body.Contains "needle forbidden") "no protected contents"
                        let! h = history engine id

                        Expect.equal
                            (results h |> List.map _.isError)
                            [ false; true; false; true ]
                            "direct scopes protected"
                }

            testEngine "approved Auto and Full searches include protected files but exclude the review log" id
            <| fun tmp server engine id ->
                task {
                    let scope = tmp.Path $"home/sessions/{id}"

                    tmp.Write (Path.Combine(scope, "files/credentials/data")) "needle allowed"
                    |> ignore

                    let search =
                        "read", sprintf """{"op":"search","path":"%s","pattern":"needle|latencyMs"}""" scope

                    for mode in [ Autonomy.Auto; Autonomy.Full ] do
                        do! command engine id (SessionCommand.UpdateSettings [ Setting.Autonomy mode ])
                        do! command engine id (SessionCommand.UserInput("find matches", []))
                        let! _ = exchange server (calls [ search ])

                        if mode = Autonomy.Auto then
                            let! h = until engine id (fun h -> h.pendingApprovals.Count = 1)
                            let approval = h.pendingApprovals.Values |> Seq.exactlyOne
                            do! command engine id (SessionCommand.Approve(approval.approvalId, Approve))

                        let! _ = exchange server (answer "done")
                        let! h = idle engine id
                        let output = results h |> List.last
                        Expect.isFalse output.isError "permitted search"
                        has output.content "files/credentials/data:1: needle allowed"
                        Expect.isFalse (output.content.Contains "review.log:") "audit excluded"
                }

            testCaseTask "Auto web_fetch checks redirect hosts and keeps the full spill through hooks"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    let cfg =
                        { config url with
                            webFetchAllowlist = [ "127.0.0.1" ]
                            postToolUseHooks = [ hook "web_fetch" "echo feedback" ]
                        }

                    use engine =
                        new SessionEngine(tmp.Dir "home", cfg, Web.fetchWith IPAddress.IsLoopback)

                    let! s = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = s.meta.id

                    let fetch path =
                        "web_fetch", sprintf """{"url":"%s%s"}""" url path

                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (calls [ fetch "start" ])
                    let! redirect = accept server
                    Expect.equal (getPath redirect) "/start" "allowlisted request"
                    redirect.Response.Redirect(url.Replace("127.0.0.1", "localhost") + "outside")
                    redirect.Response.Close()
                    let! next = exchange server (calls [ fetch "large" ])
                    has next "Host is not allowlisted."
                    let! page = accept server
                    let original = String.replicate 12000 "猫" + "\nend"
                    reply page 200 "text/plain" original
                    let! body = exchange server (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "completed"
                    let! h = history engine id
                    let outputs = results h
                    Expect.isTrue outputs.Head.isError "host change rejected"
                    let web = outputs[1]
                    let spill = web.spillId.Value
                    has body $"[read output id={spill}]"
                    has web.content $"feedback\n[read output id={spill}]"
                    Expect.isLessThanOrEqual (bytes web.content).Length 32768 "bounded preview"

                    Expect.equal
                        (File.ReadAllText(tmp.Path $"home/sessions/{id}/files/{spill}"))
                        original
                        "original spill"
                }

            testCaseTask "root and two children multiplex one MCP server with private spill and image files"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server
                    let marker = tmp.Path "started"
                    let home = tmp.Dir "home"
                    // The server withholds every response until all three requests arrive.
                    let source =
                        {
                            name = "shared"
                            readOnly = true
                            transport = McpTests.stdio marker "3"
                        }

                    use engine =
                        new SessionEngine(
                            home,
                            { full (config url) with
                                mcpServers = [ source ]
                            }
                        )

                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let run = engine.RunHeadless(prompt root.meta.id, ct)
                    let large = "mcp__shared__echo", """{"text":"large"}"""
                    let other = "agent", """{"op":"spawn","name":"other","task":"second"}"""
                    let! _ = exchange listener (calls [ spawn; other; large; wait ])

                    for _ in 1..2 do
                        let! _ = exchange listener (calls [ large ])
                        ()

                    for _ in 1..3 do
                        let! _ = exchange listener (answer "finished")
                        ()

                    let! result = run.WaitAsync limit
                    Expect.isTrue result.IsFinished "root and children settled"
                    let lines = File.ReadAllLines marker
                    Expect.equal (Array.tail lines) [| "discovery" |] "one server and one discovery"
                    let sessions = Journal.listSessions home false |> ok
                    Expect.equal sessions.Length 3 "root with two children"

                    for session in sessions do
                        let dir = tmp.Path $"home/sessions/{session.id}"

                        let output =
                            Journal.readEntries dir
                            |> ok
                            |> toolResults
                            |> List.filter _.spillId.IsSome
                            |> List.exactlyOne

                        let image = List.exactlyOne output.images
                        let spill = output.spillId.Value

                        Expect.equal
                            (File.ReadAllText(Path.Combine(dir, "files", spill)))
                            (String.replicate 12000 "猫")
                            "own spill"

                        Expect.equal (FileInfo(Path.Combine(dir, "files", image.fileId)).Length) 8L "own image"

                        for peer in sessions do
                            if peer.id <> session.id then
                                for file in [ image.fileId; spill ] do
                                    Expect.isFalse
                                        (File.Exists(tmp.Path $"home/sessions/{peer.id}/files/{file}"))
                                        "no bleed"
                }

            testCaseTask "frozen MCP discovery, read-only permissions and search"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server

                    let source name readOnly =
                        {
                            name = name
                            readOnly = readOnly
                            transport = McpTests.stdio (tmp.Path name) "normal"
                        }

                    let cfg =
                        { ask (config url) with
                            mcpServers = [ source "reader" true; source "writer" false ]
                        }

                    use engine = new SessionEngine(tmp.Dir "home", cfg)

                    let! s =
                        engine.CreateSession(
                            { create (tmp.Dir "repo") with
                                readOnly = true
                            },
                            ct
                        )

                    let run = engine.RunHeadless(prompt s.meta.id, ct)

                    let! request =
                        exchange
                            listener
                            (calls
                                [
                                    "tool_search", """{"query":"echo"}"""
                                    "mcp__reader__echo", """{"text":"read result"}"""
                                ])

                    has request "mcp__reader__echo"
                    Expect.isFalse (request.Contains("mcp__writer__echo", StringComparison.Ordinal)) "no mutating tools"
                    let! body = exchange listener (answer "ok")
                    has body "read result"
                    has body "Repeat input"
                    Expect.isFalse (body.Contains("mcp__writer__echo", StringComparison.Ordinal)) "search filtered"
                    let! _ = run
                    do! command engine s.meta.id (SessionCommand.UpdateSettings [ Setting.Plan false ])
                    let next = engine.RunHeadless(prompt s.meta.id, ct)
                    let! _ = exchange listener (calls [ "mcp__writer__echo", """{"text":"mutate"}""" ])
                    let! result = next
                    Expect.isTrue result.IsNeedsUser "write requires permission"

                    for name in [ "reader"; "writer" ] do
                        Expect.equal (File.ReadAllLines(tmp.Path name).Length) 2 "one launch and one discovery"
                }

            testEngine "shell.send review includes process context. Deny stops before hooks" (fun cfg ->
                { cfg with
                    preToolUseHooks = [ hook "shell" "echo before >> hooks" ]
                })
            <| fun tmp server engine id ->
                task {
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange server (calls [ "shell", """{"op":"exec","cmd":"cat","background":true}""" ])

                    let! req = accept server
                    let! _ = readBody req
                    let! h = history engine id
                    let proc = List.exactlyOne h.activeProcs
                    Expect.equal proc.launchCommand "cat" "fast path"
                    let send = sprintf """{"op":"send","proc_id":"%s","input":"sample"}""" proc.procId
                    reply req 200 "text/event-stream" (calls [ "shell", send ])

                    let! review =
                        exchange server (answer """{"verdict":"deny","reason":"refuse stdin"}""")

                    for term in
                        [
                            "shell.send"
                            "launchCommand"
                            "recentStdin"
                            "recentOutput"
                            "sample"
                            proc.procId
                        ] do
                        has review term

                    let! body = exchange server (answer "ok")
                    has body "refuse stdin"
                    let! _ = run
                    Expect.equal (File.ReadAllLines(tmp.Path "repo/hooks").Length) 1 "hook ran only for exec"
                    Expect.isFalse (engine.TryBeginIdleDrain()) "process still active"
                    do! command engine id (SessionCommand.KillProc proc.procId)
                }

            testEngine "standing tools, shared environment and post-hook warning preserve edits" (fun cfg ->
                { full cfg with
                    postToolUseHooks = [ hook "edit" "echo warning >&2; exit 1" ]
                })
            <| fun tmp server engine id ->
                task {
                    let run = engine.RunHeadless(prompt id, ct)

                    let! body =
                        exchange
                            server
                            (calls
                                [
                                    "edit", """{"op":"create","path":"a","content":"first last"}"""
                                    "edit",
                                    """{"op":"replace","path":"a","edits":[{"old":"first","new":"one"},{"old":"last","new":"two"}]}"""
                                    "read", """{"op":"text","path":"a"}"""
                                    "shell", """{"op":"exec","cmd":"printf shared > $GALATEA_SHARED/file"}"""
                                    "note", """{"content":"checkpoint"}"""
                                    "memory", """{"op":"update","scope":"user","content":"hello"}"""
                                    "memory", """{"op":"read","scope":"user"}"""
                                ])

                    for tool in [ "read"; "edit"; "shell"; "note"; "memory"; "agent"; "ask_user"; "web_fetch" ] do
                        has body tool

                    let! next = exchange server (answer "ok")
                    has next "one two"
                    let! outcome = run
                    Expect.equal outcome (Outcome.Finished "ok") "completed"
                    let! h = history engine id
                    let outputs = results h
                    Expect.equal outputs.Length 7 "all results"

                    for item in outputs do
                        Expect.isFalse item.isError item.content

                    has outputs[0].content "warning"
                    has outputs[6].content "hello"
                    Expect.equal h.latestNote (Some "checkpoint") "journal note"
                    let shared = tmp.Path("home/shared/" + id)
                    Expect.equal (mode shared) 0o700 "private"
                    Expect.equal (File.ReadAllText(Path.Combine(shared, "file"))) "shared" "child env"
                }
            testEngine "headless prompt and plan permissions, read-only persistence and byte limit" full
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UpdateSettings [ Setting.Plan true ])
                    let run = engine.RunHeadless(prompt id, ct)

                    let! request =
                        exchange
                            server
                            (calls
                                [
                                    "memory", """{"op":"update","scope":"user","content":"no"}"""
                                    "note", "{\"content\":\"" + String.replicate 1500 "猫" + "\"}"
                                    "ask_user", """{"prompt":"confirm?"}"""
                                ])

                    use doc = JsonDocument.Parse request
                    let names = getList "tools" (getString "name") doc.RootElement
                    Expect.isFalse (List.contains "edit" names || List.contains "shell" names) "no writes"

                    let memory =
                        getList "tools" (fun tool -> tool) doc.RootElement
                        |> List.find (fun tool -> getString "name" tool = "memory")
                        |> property "parameters"
                        |> property "properties"
                        |> property "op"

                    Expect.equal (getList "enum" asString memory) [ "read" ] "no memory update advertised"
                    let! outcome = run
                    Expect.equal outcome (Outcome.NeedsUser "confirm?") "no interactive gate"
                    let! h = history engine id
                    Expect.equal h.latestNote None "invalid note"

                    for item in results h do
                        Expect.isTrue item.isError item.content
                }
            testEngine "hard block precedes safe prefix and local reads" id
            <| fun tmp server engine id ->
                task {
                    tmp.Write "repo/.git/config" "sensitive" |> ignore

                    for action in
                        [
                            "shell", """{"op":"exec","cmd":"cat .git/config"}"""
                            "read", """{"op":"text","path":".git/config"}"""
                            "agent", """{"op":"spawn","name":"sub","cwd":".git/hooks","task":"unsafe"}"""
                        ] do
                        let run = engine.RunHeadless(prompt id, ct)
                        let! _ = exchange server (calls [ action ])
                        let! outcome = run.WaitAsync limit
                        Expect.isTrue outcome.IsNeedsUser "no static bypass"
                }
            testEngine
                "agent review checks a protected requested spelling even when the effective cwd resolves inside the repo"
                id
            <| fun tmp server engine id ->
                task {
                    tmp.Dir "repo/.git" |> ignore

                    Directory.CreateSymbolicLink(tmp.Path "repo/.git/hooks", tmp.Dir "repo/ordinary")
                    |> ignore

                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "agent", """{"op":"spawn","name":"sub","cwd":".git/hooks","task":"unsafe"}"""
                                ])

                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsNeedsUser "protected lexical path"

                    let record =
                        File.ReadAllLines(tmp.Path $"home/sessions/{id}/files/review.log")
                        |> Array.exactlyOne

                    Expect.equal (getString "source" (JsonElement.Parse record)) "static" "before dispatch"
                }
            testEngine "reviewer inspects edited script, pre-hook changes it, stage 3 asks before executing" (fun cfg ->
                { cfg with
                    preToolUseHooks = [ hook "shell" "echo changed > script" ]
                })
            <| fun tmp server engine id ->
                task {
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "edit", """{"op":"create","path":"script","content":"echo original"}"""
                                    shell
                                ])

                    let! review = exchange server (calls [ "read", """{"path":"script"}""" ])
                    has review "quick"
                    has review "first request"
                    has review "script"
                    let! inspected = exchange server (answer """{"verdict":"allow","reason":"ok"}""")
                    has inspected "echo original"
                    let! outcome = run.WaitAsync limit

                    match outcome with
                    | Outcome.NeedsUser reason -> has reason "changed"
                    | Outcome.Finished _
                    | Outcome.Cancelled
                    | Outcome.Exhausted
                    | Outcome.Failed _ -> failtestf "stage 3 did not ask: %O" outcome

                    Expect.equal (File.ReadAllText(tmp.Path "repo/script").Trim()) "changed" "hook ran"
                    Expect.isFalse (File.Exists(tmp.Path "repo/ran")) "execution skipped"
                    Expect.equal engine.SpentTokens 15L "reviewer shares billing"
                }
            testEngine "schema correction keeps board admission open and retains its one-step cap" full
            <| fun _ server engine id ->
                task {
                    let req =
                        { prompt id with
                            jsonSchema = Some """{"type":"integer"}"""
                        }

                    let refused =
                        event "response.refusal.delta" (fun w -> str w "delta" "declined") + finish

                    for response, expected in [ answer "2", Outcome.Exhausted; refused, Outcome.Failed "declined" ] do
                        let run = engine.RunHeadless(req, ct)
                        let! _ = exchange server (answer "invalid")
                        let! retry = accept server
                        let! body = readBody retry
                        has body "Correct the preceding answer"
                        let! post, notified, _ = userPost engine id [ "root" ] "late"
                        Expect.equal notified [ "root" ] "correction still accepts guidance"
                        reply retry 200 "text/event-stream" response
                        let! outcome = run.WaitAsync limit
                        Expect.equal outcome expected "no inference beyond correction"
                        let! h = history engine id

                        Expect.equal
                            (List.last h.entries).event
                            (Fixtures.input $"[board #{post.seq} from user -> @root]: late")
                            "durable"

                    Expect.equal engine.SpentTokens 20L "one correction per run"
                }
            testEngine "schema retry is tool-free and billed after a tool turn" full
            <| fun _ server engine id ->
                task {
                    let req =
                        { prompt id with
                            jsonSchema = Some """{"type":"integer","minimum":2}"""
                        }

                    let run = engine.RunHeadless(req, ct)
                    let! first = exchange server (calls [ "note", """{"content":"prior"}""" ])
                    has first "json_schema"
                    let! _ = exchange server (answer "1")
                    let! correction = exchange server (answer "2")
                    has correction "Correct the preceding answer"
                    use doc = JsonDocument.Parse correction
                    Expect.equal (listOrEmpty "tools" (getString "name") doc.RootElement) [] "no tools"
                    let! outcome = run
                    Expect.equal outcome (Outcome.Finished "2") "valid correction"
                    Expect.equal engine.SpentTokens 15L "three inferences"
                    let capped = engine.RunHeadless({ req with maxTokens = Some 5L }, ct)
                    let! _ = exchange server (answer "1")
                    let! exhausted = capped.WaitAsync limit
                    Expect.equal exhausted Outcome.Exhausted "no unpaid correction"
                    let second = engine.RunHeadless(req, ct)

                    for _ in 1..2 do
                        let! _ = exchange server (answer "1")
                        ()

                    let! failed = second.WaitAsync limit
                    Expect.isTrue failed.IsFailed "at most one retry"
                }
            for readOnly, autonomy in [ true, Autonomy.Auto; false, Autonomy.Auto; false, Autonomy.Full ] do
                testEngine $"agent.kill cannot discard work (readOnly={readOnly}, {autonomy})" id
                <| fun tmp server engine _ ->
                    task {
                        let repo = tmp.Path "repo"
                        do! AgentsTests.initRepo repo

                        let! root =
                            engine.CreateSession(
                                { create repo with
                                    readOnly = readOnly
                                    autonomy = Some autonomy
                                },
                                ct
                            )

                        let run = engine.RunHeadless(prompt root.meta.id, ct)
                        let names = [ "dirty"; "ahead" ]

                        let spawn name =
                            "agent", sprintf """{"op":"spawn","name":"%s","task":"work","worktree":true}""" name

                        let! request = exchange server (calls [ yield! List.map spawn names; yield wait ])
                        Expect.isFalse (request.Contains("cleanup_worktree", StringComparison.Ordinal)) "schema"

                        for _ in names do
                            let! _ = exchange server (answer "done")
                            ()

                        let! parent = accept server
                        let! _ = readBody parent

                        let children =
                            Journal.listSessions (tmp.Path "home") false
                            |> ok
                            |> List.filter (fun m -> m.parentId = Some root.meta.id)

                        Expect.equal children.Length 2 "both worktrees created"

                        for child in children do
                            if child.childName = Some "dirty" then
                                File.WriteAllText(Path.Combine(child.cwd, "new"), "work")
                            else
                                let branch = child.worktree.Value.branch
                                do! AgentsTests.importRevision child.cwd branch $"from refs/heads/{branch}^0\n"

                        let attempts =
                            [
                                for name in names do
                                    yield "agent", sprintf """{"op":"kill","name":"%s","cleanup_worktree":true}""" name
                                    yield "agent", sprintf """{"op":"kill","name":"%s"}""" name
                            ]

                        reply parent 200 "text/event-stream" (calls attempts)
                        let! _ = exchange server (answer "done")
                        let! outcome = run.WaitAsync limit
                        Expect.equal outcome (Outcome.Finished "done") "completed"
                        let! h = history engine root.meta.id
                        let outputs = results h |> List.rev |> List.take 4 |> List.rev
                        Expect.equal (List.map _.isError outputs) [ true; false; true; false ] "legacy flag rejected"
                        has outputs[0].content "cleanup_worktree"
                        has outputs[2].content "cleanup_worktree"

                        for child in children do
                            Expect.isTrue (Directory.Exists child.cwd) "preserved"
                    }

            testEngine "failed metadata write releases the new worktree and writer" full
            <| fun tmp _ engine id ->
                task {
                    let repo = tmp.Path "repo"
                    do! AgentsTests.initRepo repo

                    let request =
                        { create repo with
                            worktree = true
                            title = String('x', 1048576)
                        }

                    try
                        let! _ = engine.CreateSession(request, ct)
                        failtest "oversized metadata accepted"
                    with :? ArgumentException as ex ->
                        has ex.Message "Metadata exceeds"

                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "home/worktrees")) "checkout removed"

                    Expect.equal
                        (Directory.GetDirectories(tmp.Path "home/sessions"))
                        [| tmp.Path("home/sessions/" + id) |]
                        "no partial session"
                }

            testEngine "fork stays runnable in the base repo after deleting its worktree source" full
            <| fun tmp server engine _ ->
                task {
                    let repo = tmp.Path "repo"
                    do! AgentsTests.initRepo repo
                    let! root = engine.CreateSession({ create repo with worktree = true }, ct)
                    let tree = root.meta.worktree.Value
                    let run = engine.RunHeadless(prompt root.meta.id, ct)
                    let! _ = exchange server (answer "base history")
                    let! result = run.WaitAsync limit
                    Expect.isTrue result.IsFinished "source ran"
                    let! fork = engine.SendCommand(root.meta.id, SessionCommand.Fork 2L, ct)

                    match fork with
                    | CommandReply.Forked child ->
                        Expect.equal child.meta.cwd tree.baseRepo "base checkout"
                        Expect.isNone child.meta.worktree "independent lifetime"
                        do! engine.DeleteSession(root.meta.id, ct)
                        Expect.isFalse (Directory.Exists tree.path) "source removed"
                        let next = engine.RunHeadless(prompt child.meta.id, ct)
                        let! body = exchange server (answer "ran fork")
                        has body "base history"
                        let! outcome = next.WaitAsync limit
                        Expect.equal outcome (Outcome.Finished "ran fork") "fork ran"
                    | CommandReply.Started _
                    | CommandReply.Accepted
                    | CommandReply.Refused _
                    | CommandReply.BoardPosted _
                    | CommandReply.Answer _ -> failtestf "fork failed %O" fork
                }

            testEngine "empty settings leave idle metadata untouched and still require an idle session" full
            <| fun tmp server engine id ->
                task {
                    use stream = engine.Subscribe(id, 0L, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let initial = (snapshot stream.Current).meta
                    let file = tmp.Path $"home/sessions/{id}/meta.json"
                    File.SetLastWriteTimeUtc(file, DateTime.UnixEpoch)
                    let empty = SessionCommand.UpdateSettings []
                    do! command engine id empty
                    let! after = history engine id
                    Expect.equal after.meta.updatedAt initial.updatedAt "no timestamp bump"
                    Expect.equal (File.GetLastWriteTimeUtc file) DateTime.UnixEpoch "no rewrite"

                    let _, completion = engine.StartRun(id, "busy", None, false, ct) |> ok
                    let! _ = stream.MoveNextAsync().AsTask().WaitAsync limit
                    Expect.equal stream.Current (ServerEvent.StatusChanged SessionStatus.Working) "no metadata event"
                    let! busy = engine.SendCommand(id, empty, ct)
                    Expect.equal busy (CommandReply.Refused "SessionBusy") "busy even for an empty batch"
                    let! _ = exchange server (answer "done")
                    let! _ = completion.WaitAsync limit
                    ()
                }

            testEngine "settings validate the whole batch before writing or publishing" ask
            <| fun tmp _ engine id ->
                task {
                    let dir = tmp.Path $"home/sessions/{id}"
                    let meta = Path.Combine(dir, "meta.json")
                    let before = File.ReadAllBytes meta
                    use stream = engine.Subscribe(id, 0L, ct).GetAsyncEnumerator()

                    let next () =
                        task {
                            let! more = stream.MoveNextAsync().AsTask().WaitAsync limit
                            Expect.isTrue more "still connected"
                            return stream.Current
                        }

                    let! first = next ()
                    let initial = (snapshot first).meta

                    let changes =
                        [ Setting.Plan true; Setting.Model "review"; Setting.Autonomy Autonomy.Full ]

                    for invalid in [ Setting.Model "unknown"; Setting.AddDir("absent", false) ] do
                        let! refused =
                            engine.SendCommand(id, SessionCommand.UpdateSettings(List.append changes [ invalid ]), ct)

                        Expect.isTrue refused.IsRefused "invalid tail"
                        Expect.sequenceEqual (File.ReadAllBytes meta) before "no partial write"
                        let! live = history engine id
                        Expect.equal live.meta initial "no partial update"

                    do! command engine id (SessionCommand.UpdateSettings changes)
                    let saved = Journal.readMeta dir |> ok

                    Expect.equal
                        (saved.readOnly, saved.model, saved.autonomy)
                        (true, "review", Autonomy.Full)
                        "all changes"

                    let! changed = next ()
                    Expect.equal changed (ServerEvent.MetadataChanged saved) "first and only batch publication"
                    do! command engine id (SessionCommand.Rename "after batch")
                    let! renamed = next ()
                    let! live = history engine id
                    Expect.equal live.meta.title "after batch" "renamed"
                    Expect.equal renamed (ServerEvent.MetadataChanged live.meta) "rename immediately follows batch"
                }

            testEngine "a scoped run reports and reaps only its own processes before completion" full
            <| fun _ server engine id ->
                task {
                    let background =
                        calls [ "shell", """{"op":"exec","cmd":"cat","background":true}""" ]

                    do! command engine id (SessionCommand.UserInput("keep", []))
                    let! _ = exchange server background
                    let! _ = exchange server (answer "first")
                    let! h = idle engine id
                    let keep = List.exactlyOne h.activeProcs
                    use stream = engine.Subscribe(id, h.snapshotSeq, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let runId, completion = engine.StartRun(id, "scoped", None, true, ct) |> ok
                    Expect.isError (engine.StartRun(id, "busy", None, true, ct)) "single admission"
                    let! _ = exchange server background
                    let! pending = accept server
                    let! _ = readBody pending
                    let! live = history engine id
                    Expect.equal live.activeProcs.Length 2 "both scopes visible"
                    reply pending 200 "text/event-stream" (answer "second")
                    let! finished = completion.WaitAsync limit
                    Expect.equal finished.runId runId "exact run"
                    let! after = history engine id
                    Expect.equal after.activeProcs [ keep ] "interactive process survives"

                    let events = ResizeArray<ServerEvent>()

                    while not stream.Current.IsCompleted do
                        let! more = stream.MoveNextAsync().AsTask().WaitAsync limit
                        Expect.isTrue more "stream open"
                        events.Add stream.Current

                    Expect.sequenceEqual
                        (events |> Seq.filter _.IsProcsChanged)
                        [ ServerEvent.ProcsChanged live.activeProcs; ServerEvent.ProcsChanged [ keep ] ]
                        "scoped launch and exactly one cleanup before completion"

                    do! command engine id (SessionCommand.KillProc keep.procId)

                    while stream.Current <> ServerEvent.ProcsChanged [] do
                        let! more = stream.MoveNextAsync().AsTask().WaitAsync limit
                        Expect.isTrue more "idle process exit published"
                }

            testCaseTask "scoped foreground exit is published before completion even when retain reports late"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    let createTable, delayed = delayProcessExit ()

                    use engine =
                        new SessionEngine(tmp.Dir "home", full (config url), Web.fetch, createProcesses = createTable)

                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    use stream = engine.Subscribe(id, 0L, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let _, completion = engine.StartRun(id, "scoped", None, true, ct) |> ok

                    let! _ =
                        exchange server (calls [ "shell", """{"op":"exec","cmd":"cat","wait_ms":10}""" ])

                    let! pending = accept server
                    let! _ = readBody pending
                    let! live = history engine id
                    let proc = List.exactlyOne live.activeProcs
                    do! command engine id (SessionCommand.KillProc proc.procId)
                    let! reportExit = delayed.WaitAsync limit
                    let! empty = history engine id
                    Expect.isEmpty empty.activeProcs "a history read sees the exit without notifying subscribers"
                    reply pending 200 "text/event-stream" (answer "done")
                    let! result = completion.WaitAsync limit
                    Expect.equal result.outcome (Outcome.Finished "done") "run completed normally"
                    reportExit ()

                    let events = ResizeArray<ServerEvent>()

                    while not stream.Current.IsCompleted do
                        let! more = stream.MoveNextAsync().AsTask().WaitAsync limit
                        Expect.isTrue more "stream open"

                        if stream.Current.IsProcsChanged then
                            events.Add stream.Current

                    Expect.sequenceEqual
                        events
                        [ ServerEvent.ProcsChanged [ proc ]; ServerEvent.ProcsChanged [] ]
                        "launch then cleanup before Completed"
                }

            testEngine "three 6 MiB images are refused before admission and the session stays usable" full
            <| fun tmp server engine id ->
                task {
                    let! image = uploadImage engine id 6
                    do! refuseImageWindow engine id [ image; image; image ]

                    for invalid in [ { image with bytes = 1L }; { image with mimeType = "text/plain" } ] do
                        let! reply = engine.SendCommand(id, SessionCommand.UserInput("bad", [ invalid ]), ct)
                        Expect.isTrue reply.IsRefused "invalid reference"

                    tmp.Write $"home/sessions/{id}/files/{image.fileId}" "" |> ignore

                    let! empty =
                        engine.SendCommand(id, SessionCommand.UserInput("empty", [ { image with bytes = 0L } ]), ct)

                    Expect.isTrue empty.IsRefused "zero-length file"
                    let! h = history engine id
                    Expect.equal (h.entries, h.snapshotSeq) ([], 0L) "no input persisted"
                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (answer "ready")
                    let! outcome = run
                    Expect.equal outcome (Outcome.Finished "ready") "normal follow-up"
                }

            testCaseTask "failed turns count toward the image window until rewind zero"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    // A missing model fails inference after the input commits.
                    use engine = new SessionEngine(tmp.Dir "home", Config.parseConfig "{}"B |> ok)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let! image = uploadImage engine id 6

                    let run () =
                        engine.RunHeadless(
                            { prompt id with
                                media = [ image; image ]
                            },
                            ct
                        )

                    let! outcome = run ()
                    Expect.isTrue outcome.IsFailed "failed inference"
                    let! before = history engine id
                    Expect.equal before.entries.Length 1 "unsettled input"
                    do! refuseImageWindow engine id [ image ]
                    let! after = history engine id
                    Expect.equal after.entries before.entries "no follow-up appended"
                    let! extra = uploadImage engine id 4
                    do! command engine id (SessionCommand.UserInput("exactly 16", [ extra ]))
                    let! full = idle engine id
                    Expect.equal full.entries.Length 2 "limit is inclusive"
                    do! command engine id (SessionCommand.Rewind 0L)
                    let! _ = run ()
                    let! reset = history engine id
                    Expect.equal (reset.entries.Length, reset.snapshotSeq) (1, 4L) "old images no longer count"
                }

            testEngine "failed and retried summaries each charge the run exactly once" (fun cfg ->
                { full cfg with compactAtTokens = 1L })
            <| fun _ server engine id ->
                task {
                    let first = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (answer "initial response")
                    let! _ = first
                    let second = engine.RunHeadless(prompt id, ct)
                    let! body = exchange server finish
                    has body "tool_choice"
                    let! failed = second.WaitAsync limit
                    Expect.equal failed (Outcome.Failed "Empty summary.") "empty summary"
                    Expect.equal engine.SpentTokens 10L "first turn and failed summary"

                    let retry = engine.RunHeadless({ prompt id with maxTokens = Some 5L }, ct)
                    let! body = exchange server (answer "saved")
                    has body "tool_choice"
                    let! outcome = retry.WaitAsync limit
                    Expect.equal outcome Outcome.Exhausted "summary used the remaining run budget"
                    Expect.equal engine.SpentTokens 15L "successful summary charged once"
                }

            testEngine "btw leaves no bytes. Manual compaction, rewind, fork, media, rename and cursor" full
            <| fun tmp server engine id ->
                task {
                    let client = InProcessEngineClient.create engine
                    let! image = client.uploadMedia id { bytes = "GIF89a"B } ct
                    let run = engine.RunHeadless({ prompt id with media = [ image ] }, ct)
                    let! _ = exchange server (answer "main")
                    let! _ = run
                    let file = tmp.Path($"home/sessions/{id}/history.jsonl")
                    let before = File.ReadAllBytes file
                    let side = client.sendCommand id (SessionCommand.Btw "side") ct
                    let! body = exchange server (answer "private")
                    has body "first request"
                    has body "side"
                    let! answer = side
                    Expect.equal answer (CommandReply.Answer "private") "side answer"
                    Expect.sequenceEqual (File.ReadAllBytes file) before "zero bytes appended"
                    let compact = command engine id (SessionCommand.Compact(Some "topic"))
                    let! req = accept server
                    let! summary = readBody req
                    let! post, notified, _ = userPost engine id [ "all" ] "during compact"
                    Expect.isEmpty post.mentionIds "compaction does not accept broadcasts"
                    Expect.isEmpty notified "no root delivery"
                    reply req 200 "text/event-stream" (delta "short" + finish)
                    has summary "topic"
                    has summary "tool_choice"
                    do! compact
                    let! history = client.getHistory id 2L ct
                    Expect.equal history.entries.Length 1 "summary only"
                    let! bad = client.sendCommand id (SessionCommand.Rewind 1L) ct
                    Expect.isTrue bad.IsRefused "unsettled"
                    do! command engine id (SessionCommand.Rewind 2L)
                    do! command engine id (SessionCommand.Rename "renamed")
                    let! source = client.getHistory id 0L ct
                    Expect.equal (source.entries.Length, source.snapshotSeq) (2, 4L) "active path vs log"
                    let! fork = client.sendCommand id (SessionCommand.Fork 2L) ct

                    match fork with
                    | CommandReply.Forked child ->
                        Expect.equal child.meta.title "renamed" "metadata"
                        use! file = client.getMedia child.meta.id image.fileId ct
                        Expect.equal file.Length image.bytes "forked attachment"
                        let! h = client.getHistory child.meta.id 0L ct
                        Expect.equal h.entries source.entries "fork prefix"
                    | CommandReply.Started _
                    | CommandReply.Accepted
                    | CommandReply.Refused _
                    | CommandReply.BoardPosted _
                    | CommandReply.Answer _ -> failtest "fork"
                }
        ]

let private lockPath (tmp: TempDir) id = tmp.Path $"home/sessions/{id}/lock"

let private awaitEviction tmp id =
    task {
        use timeout = new CancellationTokenSource(limit)

        let! acquired =
            Galatea.UnixFileStatus.acquireLockAsync (lockPath tmp id) (TimeSpan.FromMilliseconds 10.) timeout.Token

        use _lease = ok acquired
        ()
    }

let private expiring home cfg =
    let mutable now = 0L

    let engine =
        new SessionEngine(
            home,
            cfg,
            Web.fetch,
            tickCount = (fun () -> Volatile.Read &now),
            idleTtl = TimeSpan.FromMilliseconds 40.
        )

    engine, fun () -> Interlocked.Add(&now, 100L) |> ignore

type private Removal =
    | Delete
    | IdleDrain
    | ShutdownWithWaiters

let private concurrency =
    testList
        "e2e.engine.concurrency"
        [
            testCaseTask "cold history and board never acquire a lease, repair a tail or cache a snapshot"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    let cfg = Config.parseConfig "{}"B |> ok
                    use owner = new SessionEngine(home, cfg)
                    let! root = owner.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let! initial, _, _ = userPost owner id [] "start"
                    do! owner.DisposeAsync()

                    use reader = new SessionEngine(home, cfg)
                    let dir = tmp.Path $"home/sessions/{id}"
                    let log = Path.Combine(dir, "history.jsonl")
                    let board = Path.Combine(dir, "board.jsonl")

                    let! retained =
                        task {
                            use writer = SessionWriter.OpenExisting(home, id) |> ok |> fst

                            let note =
                                { Fixtures.call "note" "n" with
                                    args = """{"content":"keep"}"""
                                }

                            for event in
                                [
                                    Fixtures.input "go"
                                    Fixtures.model (Fixtures.calls [ note ])
                                    Fixtures.reply "n"
                                    Fixtures.answer
                                ] do
                                let! _ = writer.Append event
                                ()

                            let retained = writer.AppendBoardPost(4L, "user", [], "keep")
                            let! first = history reader id
                            let! posts = reader.GetBoard(id, initial.seq, ct)
                            Expect.equal first.entries (writer.Entries()) "read through another writer's lease"
                            Expect.equal posts [ retained ] "board cursor"
                            let! _ = writer.Append(Fixtures.input "discard")
                            let! _ = writer.Append Fixtures.answer
                            writer.AppendBoardPost(6L, "user", [], "discard") |> ignore
                            let! _ = writer.Append(Event.Rewind 4L)
                            return retained
                        }

                    for path in [ log; board ] do
                        File.AppendAllText(path, "torn")

                    let! h = reader.GetHistory(id, 3L, ct)
                    let! posts = reader.GetBoard(id, 0L, ct)
                    Expect.equal h.meta root.meta "root metadata"

                    Expect.equal
                        (h.status, h.activeRunId, h.latestNote)
                        (SessionStatus.Idle, None, Some "keep")
                        "idle snapshot"

                    Expect.equal (h.snapshotSeq, h.entries |> List.map _.seq) (7L, [ 4L ]) "watermark includes rewind"
                    Expect.equal posts [ initial; retained ] "active posts"

                    for path in [ log; board ] do
                        Expect.isTrue
                            ((File.ReadAllText path).EndsWith("torn", StringComparison.Ordinal))
                            "read-only tail"

                    if OperatingSystem.IsLinux() then
                        let! result =
                            Process.runDirect
                                {
                                    command = "flock"
                                    args = [ "-n"; lockPath tmp id; "true" ]
                                    cwd = tmp.Root
                                    env = Config.currentLaunchEnv ()
                                    stdin = [||]
                                    timeoutMs = 5000
                                    maxOutputBytes = 1024
                                }
                                ct

                        Expect.equal (ok result).exitCode 0 "external writer acquired immediately"

                    use _lease = Galatea.UnixFileStatus.tryAcquireLock (lockPath tmp id) |> ok
                    Expect.equal (reader.ActiveSessionCount()) 0 "no live activity"
                }

            testCaseTask "idle eviction releases the writer, retains completed runs and reopens from disk"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server
                    let home = tmp.Dir "home"
                    let owner, expire = expiring home (full (config url))
                    use engine = owner
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let events = engine.Subscribe(id, 0L, ct)
                    let! reply = engine.SendCommand(id, SessionCommand.UserInput("first", []), ct)
                    let runId = started reply
                    let! _ = exchange server (answer "done")
                    let! before = idle engine id
                    expire ()
                    do! awaitEviction tmp id
                    let! state = engine.GetRun(id, runId, ct)
                    Expect.isTrue state.IsCompleted "result survives eviction"
                    let! cold = history engine id
                    Expect.equal cold before "cold history matches the former live snapshot"

                    do
                        use writer = SessionWriter.OpenExisting(home, id) |> ok |> fst
                        writer.WriteMeta { root.meta with title = "outside" }

                    do! command engine id (SessionCommand.UserInput("again", []))
                    let! body = exchange server (answer "second")
                    has body "first"
                    let! resumed = idle engine id
                    Expect.equal (resumed.meta.title, resumed.snapshotSeq) ("outside", 4L) "fresh instance"
                    use subscriber = events.GetAsyncEnumerator()
                    let! _ = subscriber.MoveNextAsync()

                    Expect.equal
                        (snapshot subscriber.Current)
                        resumed
                        "delayed enumeration binds to the reopened session"
                }

            testCaseTask "idle eviction respects subscribers and background processes independently"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server
                    let owner, expire = expiring (tmp.Dir "home") (full (config url))
                    use engine = owner

                    let createRoot () =
                        engine.CreateSession(create (tmp.Dir "repo"), ct)

                    let! subscribed = createRoot ()
                    let! running = createRoot ()
                    use subscription = engine.Subscribe(subscribed.meta.id, 0L, ct).GetAsyncEnumerator()
                    let id = running.meta.id
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange server (calls [ "shell", """{"op":"exec","cmd":"cat","background":true}""" ])

                    let! _ = exchange server (answer "started")
                    let! _ = run
                    let! h = history engine id
                    let proc = List.exactlyOne h.activeProcs

                    let! marker = createRoot ()
                    expire ()
                    do! awaitEviction tmp marker.meta.id

                    for active in [ subscribed.meta.id; id ] do
                        Expect.isError (Galatea.UnixFileStatus.tryAcquireLock (lockPath tmp active)) "lease held"

                    Expect.equal (engine.ActiveSessionCount()) 1 "only the process counts for drain"
                    do! subscription.DisposeAsync()
                    do! command engine id (SessionCommand.KillProc proc.procId)

                    do!
                        Galatea.TestSupport.waitUntil
                            limit
                            (fun _ -> Task.FromResult(engine.ActiveSessionCount() = 0))
                            "exit published before advancing the clock"

                    expire ()
                    do! awaitEviction tmp subscribed.meta.id
                    do! awaitEviction tmp id
                    Expect.isTrue (engine.TryBeginIdleDrain()) "sweeper does not count as activity"
                }

            testCaseTask "natural background exit restarts the full idle TTL when the exit is published"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server
                    let createTable, delayed = delayProcessExit ()
                    let mutable now = 0L

                    use engine =
                        new SessionEngine(
                            tmp.Dir "home",
                            full (config url),
                            Web.fetch,
                            tickCount = (fun () -> Volatile.Read &now),
                            createProcesses = createTable,
                            idleTtl = TimeSpan.FromMilliseconds 40.
                        )

                    let createRoot () =
                        engine.CreateSession(create (tmp.Dir "repo"), ct)

                    let! root = createRoot ()
                    let id = root.meta.id
                    let run = engine.RunHeadless(prompt id, ct)

                    let shell =
                        """{"op":"exec","cmd":"while [ ! -e release ]; do sleep 0.01; done","background":true}"""

                    let! _ = exchange server (calls [ "shell", shell ])
                    let! _ = exchange server (answer "started")
                    let! _ = run
                    Volatile.Write(&now, 100L)
                    tmp.Write "repo/release" "" |> ignore
                    let! reportExit = delayed.WaitAsync limit
                    let! exited = history engine id
                    Expect.isEmpty exited.activeProcs "exit already visible in the table"
                    Expect.equal (engine.ActiveSessionCount()) 1 "the pending exit still prevents drain"
                    Expect.isError (Galatea.UnixFileStatus.tryAcquireLock (lockPath tmp id)) "lease held at exit"

                    // The marker's lease proves a sweep ran while the callback was pending.
                    let! marker = createRoot ()
                    Volatile.Write(&now, 140L)
                    do! awaitEviction tmp marker.meta.id
                    Expect.isError (Galatea.UnixFileStatus.tryAcquireLock (lockPath tmp id)) "awaiting exit publication"

                    let! older = createRoot ()
                    Volatile.Write(&now, 141L)
                    reportExit ()
                    Expect.equal (engine.ActiveSessionCount()) 0 "exit published"
                    Volatile.Write(&now, 180L)
                    do! awaitEviction tmp older.meta.id
                    Expect.isError (Galatea.UnixFileStatus.tryAcquireLock (lockPath tmp id)) "only 39 ms idle"
                    Volatile.Write(&now, 181L)
                    do! awaitEviction tmp id
                }

            testCaseTask "a disposed subscription token cannot pin a session"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let owner, expire = expiring (tmp.Dir "home") (Config.parseConfig "{}"B |> ok)
                    use engine = owner
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let source = new CancellationTokenSource()
                    let disposed = source.Token
                    source.Dispose()

                    for request, reader in [ ct, disposed; disposed, ct ] do
                        Expect.throwsT<ObjectDisposedException>
                            (fun () -> engine.Subscribe(root.meta.id, 0L, request).GetAsyncEnumerator reader |> ignore)
                            "disposed token rejected"

                    expire ()
                    do! awaitEviction tmp root.meta.id
                }

            testCaseTask "idle eviction cleans only clean checkouts and resumes the retained branch"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server
                    let owner, expire = expiring (tmp.Dir "home") (full (config url))
                    use engine = owner
                    let request = { create repo with worktree = true }
                    let! clean = engine.CreateSession(request, ct)
                    let! dirty = engine.CreateSession(request, ct)
                    let file = Path.Combine(dirty.meta.cwd, "untracked")
                    File.WriteAllText(file, "keep")
                    expire ()
                    do! awaitEviction tmp clean.meta.id
                    do! awaitEviction tmp dirty.meta.id
                    Expect.isFalse (Directory.Exists clean.meta.cwd) "clean checkout removed"
                    Expect.equal (File.ReadAllText file) "keep" "dirty checkout retained"
                    let! _ = history engine clean.meta.id
                    Expect.isFalse (Directory.Exists clean.meta.cwd) "cold read does not recreate the checkout"
                    let run = engine.RunHeadless(prompt clean.meta.id, ct)
                    let! _ = exchange server (answer "ok")
                    let! result = run
                    Expect.equal result (Outcome.Finished "ok") "reopened"
                    Expect.isTrue (Directory.Exists clean.meta.cwd) "branch checked out for execution"
                }

            testCaseTask "process notifications release the table lock before calling the session"
            <| fun () ->
                task {
                    use tmp = new TempDir()

                    let published =
                        TaskCompletionSource<ProcessSummary list>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let exited =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let changed procs =
                        match procs with
                        | [] -> exited.TrySetResult() |> ignore
                        | _ :: _ ->
                            published.TrySetResult procs |> ignore
                            release.Task.WaitAsync(limit).GetAwaiter().GetResult()

                    use table = new ProcessTable(onChanged = changed)

                    let request =
                        {
                            cmd = "cat"
                            cwd = tmp.Root
                            waitMs = 0
                            pty = false
                            background = true
                            notifyAfterMs = None
                            stallTimeoutMs = None
                            env = Config.currentLaunchEnv ()
                            logDir = tmp.Dir "logs"
                        }

                    let launch =
                        Task.Run<Result<ProcessReply, string>>(fun () -> table.Exec(request, ct))

                    let! expected = published.Task.WaitAsync limit

                    try
                        let! concurrent = Task.Run(table.ListActive).WaitAsync(limit / 2.)
                        Expect.equal concurrent expected "snapshot can complete while the callback is blocked"
                    finally
                        release.TrySetResult() |> ignore

                    let! started = launch.WaitAsync limit
                    let! killed = table.Kill((ok started).procId, 100)
                    ok killed
                    do! exited.Task.WaitAsync limit
                }

            testEngine "late CancelRun leaves the next run and concurrent btw untouched" full
            <| fun _ server engine id ->
                task {
                    let! first = engine.SendCommand(id, SessionCommand.NoticeInput "start", ct)
                    let a = started first
                    let! _ = exchange server (answer "A")
                    let! _ = idle engine id

                    for cancelCurrent in [ false; true ] do
                        let! next = engine.SendCommand(id, SessionCommand.UserInput("next", []), ct)
                        let b = started next
                        let! root = accept server
                        let! _ = readBody root
                        let side = engine.SendCommand(id, SessionCommand.Btw "side", ct)
                        let! question = accept server
                        let! _ = readBody question
                        let! late = engine.SendCommand(id, SessionCommand.CancelRun a, ct)
                        Expect.equal late (CommandReply.Refused "Run not active.") "stale cancellation refused"
                        let! live = engine.GetRun(id, b, ct)
                        Expect.equal live RunState.Running "next turn still active"
                        let! previous = engine.GetRun(id, a, ct)
                        Expect.isTrue previous.IsCompleted "previous result still available"

                        if cancelCurrent then
                            do! command engine id (SessionCommand.CancelRun b)
                        else
                            reply root 200 "text/event-stream" (answer "B")

                        let! h = until engine id (fun h -> h.activeRunId.IsNone)
                        Expect.equal h.status SessionStatus.Working "btw still running"
                        reply question 200 "text/event-stream" (answer "private")
                        let! response = side.WaitAsync limit
                        Expect.equal response (CommandReply.Answer "private") "btw unaffected"
                        let! state = engine.GetRun(id, b, ct)

                        let outcome, cost =
                            if cancelCurrent then
                                Outcome.Cancelled, 0L
                            else
                                Outcome.Finished "B", 5L

                        Expect.equal
                            state
                            (RunState.Completed
                                {
                                    runId = b
                                    outcome = outcome
                                    spentTokens = cost
                                })
                            "only B billed"
                }

            testCaseTask "GetRun does not open a cold session or contend for its writer"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let cfg = Config.parseConfig "{}"B |> ok
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, cfg)
                    let runId = Guid.NewGuid().ToString "N"
                    let! missing = engine.GetRun(Guid.NewGuid().ToString "N", runId, ct)
                    Expect.equal missing RunState.Unknown "no such session"

                    let! id =
                        task {
                            use owner = new SessionEngine(home, cfg)
                            let! s = owner.CreateSession(create (tmp.Dir "repo"), ct)
                            let! state = engine.GetRun(s.meta.id, runId, ct)
                            Expect.equal state RunState.Unknown "writer held elsewhere"
                            return s.meta.id
                        }

                    let! cold = engine.GetRun(id, runId, ct)
                    Expect.equal cold RunState.Unknown "no disk recovery"
                    use _writer = SessionWriter.OpenExisting(home, id) |> ok |> fst
                    ()
                }

            testCaseTask "run cache limits count and age by completion, and forgets deleted sessions"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let mutable now = 0L
                    let cfg = Config.parseConfig "{}"B |> ok

                    use engine =
                        new SessionEngine(tmp.Dir "home", cfg, Web.fetch, tickCount = fun () -> Volatile.Read &now)

                    let! session = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = session.meta.id
                    use timeout = new CancellationTokenSource(limit)
                    use events = engine.Subscribe(id, 0L, timeout.Token).GetAsyncEnumerator()
                    let invalid = SessionCommand.Print { prompt id with jsonSchema = Some "{" }
                    let ids = ResizeArray<RunId>()

                    for i = 1 to 257 do
                        Volatile.Write(&now, int64 i)
                        let! response = engine.SendCommand(id, invalid, ct)
                        let key = started response
                        ids.Add key
                        let mutable reading = true

                        while reading do
                            let! more = events.MoveNextAsync()
                            Expect.isTrue more "connected"

                            match events.Current with
                            | ServerEvent.Completed published ->
                                reading <- false
                                let! state = engine.GetRun(id, key, ct)

                                match state with
                                | RunState.Completed cached ->
                                    Expect.isTrue (obj.ReferenceEquals(published, cached)) "one result instance"
                                | RunState.Running
                                | RunState.Unknown -> failtest "result not available at publication"
                            | ServerEvent.MetadataChanged _
                            | ServerEvent.ChildrenChanged _
                            | ServerEvent.ProcsChanged _
                            | ServerEvent.BoardPosted _
                            | ServerEvent.Snapshot _
                            | ServerEvent.EntryCommitted _
                            | ServerEvent.ApprovalRequired _
                            | ServerEvent.ApprovalResolved _
                            | ServerEvent.StatusChanged _
                            | ServerEvent.ToolEvent _
                            | ServerEvent.Delta _
                            | ServerEvent.Error _ -> ()

                    let! oldest = engine.GetRun(id, ids[0], ct)
                    let! next = engine.GetRun(id, ids[1], ct)
                    Expect.equal oldest RunState.Unknown "oldest evicted"
                    Expect.isTrue next.IsCompleted "last 256 retained"
                    Volatile.Write(&now, 600_002L)
                    let! expired = engine.GetRun(id, ids[1], ct)
                    let! recent = engine.GetRun(id, ids[2], ct)
                    Expect.equal expired RunState.Unknown "query does not extend the ten-minute TTL"
                    Expect.isTrue recent.IsCompleted "newer completion retained"
                    do! engine.DeleteSession(id, ct)
                    let! deleted = engine.GetRun(id, ids[256], ct)
                    Expect.equal deleted RunState.Unknown "removed on delete"
                }

            testEngine "run cache limits final text to 16 MiB of UTF-8 across sessions" full
            <| fun tmp server engine _ ->
                task {
                    // Three 6 MiB answers fit the count limit and exceed the byte limit.
                    let chunk = delta (String.replicate (512 * 1024) "猫")
                    let response = String.replicate 4 chunk + finish
                    let keys = ResizeArray<_>()

                    for _ = 1 to 3 do
                        let! session = engine.CreateSession(create (tmp.Path "repo"), ct)
                        let id = session.meta.id
                        let! reply = engine.SendCommand(id, SessionCommand.Print(prompt id), ct)
                        let runId = started reply
                        keys.Add(id, runId)
                        let! _ = exchange server response
                        let! _ = idle engine id
                        let! state = engine.GetRun(id, runId, ct)

                        match state with
                        | RunState.Completed { outcome = Outcome.Finished text } ->
                            Expect.equal (Encoding.UTF8.GetByteCount text) (6 * 1024 * 1024) "complete answer"
                        | RunState.Completed _
                        | RunState.Unknown
                        | RunState.Running -> failtest "expected a cached final answer"

                    for i in 0..2 do
                        let id, key = keys[i]
                        let! state = engine.GetRun(id, key, ct)
                        Expect.equal state.IsCompleted (i > 0) "only the oldest answer evicted"
                }

            testEngine "session cancellation refuses a pending btw without cancelling its caller" full
            <| fun _ server engine id ->
                task {
                    let side = engine.SendCommand(id, SessionCommand.Btw "question", ct)
                    let! req = accept server
                    let! _ = readBody req
                    do! command engine id SessionCommand.Cancel
                    let! reply = side.WaitAsync limit
                    Expect.equal reply (CommandReply.Refused "Cancelled") "cancelled side reply"
                    let! h = idle engine id
                    Expect.isEmpty h.entries "side question was ephemeral"
                }

            testCaseTask "unexpected tool failure settles root and child histories before completion and compact"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server
                    let fail _ _ = invalidOp "unexpected tool failure"
                    use engine = new SessionEngine(tmp.Dir "home", full (config url), fail)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let broken = calls [ "web_fetch", """{"url":"https://example.org/"}""" ]

                    let checkPair entries =
                        let result = toolResults entries |> List.exactlyOne
                        Expect.isTrue result.isError "error result"
                        has result.content "[Interrupted"
                        Expect.isEmpty (History.repair entries) "no dangling call"
                        Expect.equal (History.settledCutpoints entries) [ 3L ] "settled at the repair"

                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server broken
                    let! failed = run.WaitAsync limit
                    Expect.equal failed (Outcome.Failed "unexpected tool failure") "original failure"
                    let! ended = history engine id
                    checkPair ended.entries
                    let compact = command engine id (SessionCommand.Compact None)
                    let! summary = exchange server (answer "summary")
                    has summary "[Interrupted"
                    do! compact
                    let! after = history engine id
                    Expect.equal (History.settledCutpoints after.entries) [ 3L; 4L ] "compaction follows repair"

                    let parent = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (calls [ spawn; wait ])
                    let! _ = exchange server broken
                    let! next = exchange server (answer "done")
                    has next "unexpected tool failure"
                    let! _ = parent.WaitAsync limit

                    let child =
                        Journal.listSessions (tmp.Path "home") false
                        |> ok
                        |> List.find (fun m -> m.parentId = Some id)

                    Journal.readEntries (tmp.Path $"home/sessions/{child.id}") |> ok |> checkPair
                }
            testCaseTask "failed child settles direct messages before joining a leaf and restarts on send"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server

                    let signal () =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let ready, failWorker, stopping, release =
                        signal (), signal (), signal (), signal ()

                    let fetch (req: WebFetchRequest) (token: CancellationToken) =
                        task {
                            if req.url = "https://example.org/worker" then
                                do! failWorker.Task.WaitAsync limit
                                return invalidOp "worker failed"
                            else
                                use _cancel = token.Register(fun () -> stopping.TrySetResult() |> ignore)
                                ready.SetResult()
                                do! release.Task.WaitAsync limit
                                token.ThrowIfCancellationRequested()
                                return Error "unexpected continuation"
                        }

                    use engine = new SessionEngine(tmp.Dir "home", full (config url), fetch)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! _ = exchange server (calls [ spawn ])
                    let! a = accept server
                    let! b = accept server
                    let! body = readBody a
                    let! _ = readBody b

                    let parent, worker =
                        if body.Contains("ask_user", StringComparison.Ordinal) then
                            a, b
                        else
                            b, a

                    let leaf = "agent", """{"op":"spawn","name":"leaf","task":"hold"}"""

                    let web name =
                        "web_fetch", sprintf """{"url":"https://example.org/%s"}""" name

                    let send text =
                        "agent", sprintf """{"op":"send","name":"worker","message":"%s"}""" text

                    reply worker 200 "text/event-stream" (calls [ leaf; web "worker" ])
                    let! _ = exchange server (calls [ web "leaf" ])
                    do! ready.Task.WaitAsync limit
                    let! h = history engine id
                    let child = h.activeChildren |> List.find (fun c -> c.name = "worker")
                    let dir = tmp.Path $"home/sessions/{child.sessionId}"
                    do! command engine child.sessionId (SessionCommand.Steer "keep")
                    let! _, notified, _ = userPost engine id [ "worker" ] "board only"
                    Expect.equal notified [ "worker" ] "board notice queued between direct messages"
                    reply parent 200 "text/event-stream" (calls [ send "pending" ])
                    let! next = accept server
                    let! _ = readBody next
                    failWorker.SetResult()

                    try
                        do! stopping.Task.WaitAsync limit
                        let! late = engine.SendCommand(child.sessionId, SessionCommand.Steer "late", ct)
                        Expect.isTrue late.IsRefused "admission closed before async cleanup"
                        let! post, notified, _ = userPost engine id [ "all" ] "during cleanup"
                        Expect.contains post.mentionIds child.sessionId "worker is still registered"
                        Expect.equal notified [ "root" ] "closed worker did not accept the broadcast"
                        let entries = Journal.readEntries dir |> ok
                        let repaired = toolResults entries |> List.last
                        has repaired.content "[Interrupted"
                        Expect.isEmpty (History.repair entries) "tool calls paired"

                        Expect.equal
                            (entries |> List.skip 4 |> List.map _.event)
                            [
                                Event.Input(Notice, "[from user]: keep", [])
                                Event.Input(Notice, "[from parent]: pending", [])
                            ]
                            "only direct messages follow the repaired pair"

                        reply next 200 "text/event-stream" (calls [ send "resume"; wait ])
                        let! _ = until engine id (fun h -> h.snapshotSeq >= 6L)
                        ()
                    finally
                        release.TrySetResult() |> ignore

                    let! resumed = exchange server (answer "worker resumed")
                    has resumed "[from user]: keep"
                    has resumed "[from parent]: pending"
                    has resumed "[from parent]: resume"
                    has resumed "during cleanup"

                    Expect.equal
                        (Journal.readEntries dir |> ok |> boardInputs)
                        [ Notice, "[board #2 from user -> @all]: during cleanup" ]
                        "send replays the missed broadcast exactly once"

                    let! doneBody = exchange server (answer "done")
                    has doneBody "worker failed"
                    has doneBody "worker resumed"
                    let! _ = idle engine id
                    ()
                }

            testEngine "Cancel and CancelRun persist accepted steering without another inference" full
            <| fun _ server engine id ->
                task {
                    for cancel in [ (fun _ -> SessionCommand.Cancel); SessionCommand.CancelRun ] do
                        let! reply = engine.SendCommand(id, SessionCommand.UserInput("go", []), ct)
                        let runId = started reply
                        let! req = accept server
                        let! _ = readBody req
                        do! command engine id (SessionCommand.Steer "keep")
                        do! command engine id (SessionCommand.Steer "also keep")
                        do! command engine id (cancel runId)
                        let! ended = idle engine id
                        let! state = engine.GetRun(id, runId, ct)

                        Expect.equal
                            state
                            (RunState.Completed
                                {
                                    runId = runId
                                    outcome = Outcome.Cancelled
                                    spentTokens = 0L
                                })
                            "original run cancelled"

                        Expect.equal
                            (ended.entries |> List.rev |> List.take 3 |> List.rev |> List.map _.event)
                            [ Fixtures.input "go"; Fixtures.input "keep"; Fixtures.input "also keep" ]
                            "accepted in order before idle"
                }
            testEngine "accepted steer commits before failure or exhaustion without another inference" (fun cfg ->
                { full cfg with maxSteps = 1 })
            <| fun _ server engine id ->
                task {
                    let refused =
                        event "response.refusal.delta" (fun w -> str w "delta" "declined") + finish

                    for response, expected in
                        [
                            refused, Outcome.Failed "declined"
                            calls [ "note", """{"content":"saved"}""" ], Outcome.Exhausted
                            answer "done", Outcome.Exhausted
                        ] do
                        use stop = new CancellationTokenSource(limit)
                        use stream = engine.Subscribe(id, 0L, stop.Token).GetAsyncEnumerator()
                        do! command engine id (SessionCommand.UserInput("go", []))
                        let! req = accept server
                        let! _ = readBody req
                        do! command engine id (SessionCommand.Steer "queued")
                        let! refused = engine.SendCommand(id, SessionCommand.UserInput("rejected", []), ct)
                        Expect.equal refused (CommandReply.Refused "SessionBusy") "input is not a steer"
                        do! command engine id (SessionCommand.Steer "also queued")
                        reply req 200 "text/event-stream" response
                        let committed = ResizeArray<Entry>()
                        let mutable doneReading = false

                        while not doneReading do
                            let! more = stream.MoveNextAsync()
                            Expect.isTrue more "still subscribed"

                            match stream.Current with
                            | ServerEvent.EntryCommitted e -> committed.Add e
                            | ServerEvent.Completed { outcome = outcome } ->
                                Expect.equal outcome expected "turn boundary"
                                doneReading <- true
                            | ServerEvent.Snapshot _
                            | ServerEvent.StatusChanged _
                            | ServerEvent.ToolEvent _
                            | ServerEvent.Delta _
                            | ServerEvent.ApprovalRequired _
                            | ServerEvent.ApprovalResolved _
                            | ServerEvent.MetadataChanged _
                            | ServerEvent.ChildrenChanged _
                            | ServerEvent.ProcsChanged _
                            | ServerEvent.BoardPosted _
                            | ServerEvent.Error _ -> ()

                        let! h = history engine id
                        let last = committed.GetRange(committed.Count - 2, 2) |> List.ofSeq
                        Expect.equal last (List.skip (h.entries.Length - 2) h.entries) "published before completion"

                        Expect.equal
                            (List.map _.event last)
                            [ Event.Input(User, "queued", []); Event.Input(User, "also queued", []) ]
                            "accepted in order"
                }

            testEngine "side questions and deadlines participate in idle drain" full
            <| fun _ server engine id ->
                task {
                    let side = engine.SendCommand(id, SessionCommand.Btw "side", ct)
                    let! question = accept server
                    let! _ = readBody question
                    Expect.isFalse (engine.TryBeginIdleDrain()) "side still running"
                    reply question 200 "text/event-stream" (answer "ok")
                    let! _ = side

                    let run =
                        engine.RunHeadless(
                            { prompt id with
                                maxTime = Some(TimeSpan.FromMilliseconds 300.)
                            },
                            ct
                        )

                    let! result = run.WaitAsync limit
                    Expect.equal result Outcome.Cancelled "deadline"
                    Expect.isTrue (engine.TryBeginIdleDrain()) "finished"
                }

            testEngine "headless worker gets a refusal and restarts with its own history" ask
            <| fun tmp server engine id ->
                task {
                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (calls [ spawn; wait ])
                    let! _ = exchange server (calls [ shell ])
                    let! body = exchange server (answer "worker finished")
                    has body "Approval required"
                    let! parent = exchange server (answer "ok")
                    has parent "worker finished"
                    let! outcome = run
                    Expect.isTrue outcome.IsFinished "no headless prompt for parent"

                    let meta =
                        Journal.listSessions (tmp.Path "home") false
                        |> ok
                        |> List.find (fun m -> m.role = SessionRole.Child)

                    let release () =
                        use _writer = SessionWriter.OpenExisting(tmp.Path "home", meta.id) |> ok |> fst
                        ()

                    release ()
                    let next = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls [ "agent", """{"op":"send","name":"worker","message":"new turn"}"""; wait ])

                    let! child = exchange server (answer "worker awake")
                    has child "worker finished"
                    has child "[from parent]: new turn"
                    let! parent = exchange server (answer "done")
                    has parent "worker awake"
                    let! outcome = next
                    Expect.isTrue outcome.IsFinished "resumed"
                    Expect.isFalse (File.Exists(tmp.Path "repo/ran")) "denied"
                }

            testEngine "approval snapshot, approve exactly once and stale response refusal" ask
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("go", []))
                    let! _ = exchange server (calls [ shell ])
                    let! h = until engine id (fun h -> h.pendingApprovals.Count = 1)
                    use stream = engine.Subscribe(id, h.snapshotSeq, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let approval = h.pendingApprovals.Values |> Seq.head

                    let snap = snapshot stream.Current
                    Expect.isEmpty snap.entries "cursor"
                    Expect.equal snap.pendingApprovals h.pendingApprovals "pending snapshot"
                    let commandToSend = SessionCommand.Approve(approval.approvalId, Approve)
                    do! command engine id commandToSend
                    let! stale = engine.SendCommand(id, commandToSend, ct)
                    Expect.isTrue stale.IsRefused "one decision"
                    let! _ = exchange server (answer "done")
                    let! _ = idle engine id
                    Expect.isTrue (File.Exists(tmp.Path "repo/ran")) "approved"
                }

            testEngine "cancel stops the post-hook and preserves the completed edit" (fun cfg ->
                { full cfg with
                    postToolUseHooks = [ hook "edit" "touch started; exec sleep 30" ]
                })
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("go", []))

                    let! _ =
                        exchange server (calls [ "edit", """{"op":"create","path":"saved","content":"kept"}""" ])

                    use stop = new CancellationTokenSource(limit)

                    while not (File.Exists(tmp.Path "repo/started")) do
                        do! Task.Delay(10, stop.Token)

                    do! command engine id SessionCommand.Cancel
                    let! h = idle engine id
                    let output = results h |> List.exactlyOne
                    Expect.isFalse output.isError "effect already completed"
                    has output.content "Hook warning"
                    Expect.equal (File.ReadAllText(tmp.Path "repo/saved")) "kept" "edit preserved"
                }

            testEngine "pre-hook failure blocks execution even in full autonomy" (fun cfg ->
                { full cfg with
                    preToolUseHooks = [ hook "shell" "exit 2" ]
                })
            <| fun tmp server engine id ->
                task {
                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (calls [ shell ])
                    let! _ = exchange server (answer "blocked")
                    let! _ = run
                    let! h = history engine id
                    Expect.isTrue (results h).Head.isError "failed closed"
                    Expect.isFalse (File.Exists(tmp.Path "repo/ran")) "nothing ran"
                }
            testEngine "root and worker call_0 approvals isolated, one denial and cancel clean up" ask
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("go", []))
                    let! _ = exchange server (calls [ spawn ])
                    let! first = accept server
                    let! second = accept server

                    for req in [ first; second ] do
                        let! body = readBody req
                        use doc = JsonDocument.Parse body
                        let names = getList "tools" (getString "name") doc.RootElement
                        let root = List.contains "memory" names
                        Expect.equal (List.contains "ask_user" names) root "root only"
                        reply req 200 "text/event-stream" (calls [ shell ])

                    let! live = until engine id (fun h -> h.pendingApprovals.Count = 2)
                    Expect.equal live.status SessionStatus.NeedsApproval "suspended"
                    let approvals = live.pendingApprovals.Values |> List.ofSeq
                    Expect.equal (approvals |> List.map _.callId) [ "call_0"; "call_0" ] "reused ID"

                    Expect.equal
                        (approvals |> List.map _.sessionId |> List.distinct |> List.length)
                        2
                        "distinct sessions"

                    let child = approvals |> List.find (fun a -> a.agentName = "worker")
                    do! command engine id (SessionCommand.Approve(child.approvalId, Deny(Some "no")))
                    let! childRequest = exchange server (answer "declined")
                    has childRequest "no"
                    let! remaining = until engine id (fun h -> h.pendingApprovals.Count = 1)
                    Expect.equal (remaining.pendingApprovals.Values |> Seq.head).agentName "root" "other gate remains"
                    do! command engine id SessionCommand.Cancel
                    let! ended = idle engine id
                    Expect.isEmpty ended.pendingApprovals "cancelled"
                    Expect.isEmpty ended.activeChildren "joined"
                    Expect.isEmpty (History.repair ended.entries) "paired"
                }

            testEngine "kill joins suspended worker and removes its pending approval" ask
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("go", []))
                    let! _ = exchange server (calls [ spawn ])
                    let! a = accept server
                    let! b = accept server
                    let! body = readBody a
                    let! _ = readBody b

                    let parent, child =
                        if not (body.Contains("ask_user", StringComparison.Ordinal)) then
                            b, a
                        else
                            a, b

                    reply child 200 "text/event-stream" (calls [ shell ])
                    let! _ = until engine id (fun h -> h.pendingApprovals.Count = 1)
                    reply parent 200 "text/event-stream" (calls [ "agent", """{"op":"kill","name":"worker"}"""; wait ])
                    let! body = exchange server (answer "ok")
                    has body "Cancelled"
                    let! ended = idle engine id
                    Expect.isEmpty ended.pendingApprovals "kill removes request"
                }

            testEngine "steer before completion, snapshot watermark and atomic idle drain" full
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("first", []))
                    let! req = accept server
                    let! _ = readBody req
                    Expect.isFalse (engine.TryBeginIdleDrain()) "active"
                    use stop = new CancellationTokenSource(limit)
                    use stream = engine.Subscribe(id, 0L, stop.Token).GetAsyncEnumerator()
                    do! command engine id (SessionCommand.Steer "join")
                    reply req 200 "text/event-stream" (answer "first")
                    let! body = exchange server (answer "second")
                    has body "join"
                    let! _ = idle engine id
                    let! _ = stream.MoveNextAsync()

                    let h = snapshot stream.Current
                    Expect.equal (h.snapshotSeq, h.entries.Length) (1L, 1) "captured before publication"
                    let seqs = ResizeArray<int64>()

                    while not stream.Current.IsCompleted do
                        let! more = stream.MoveNextAsync()
                        Expect.isTrue more "stream open"

                        match stream.Current with
                        | ServerEvent.EntryCommitted e -> seqs.Add e.seq
                        | ServerEvent.Delta _
                        | ServerEvent.ToolEvent _
                        | ServerEvent.ApprovalRequired _
                        | ServerEvent.ApprovalResolved _
                        | ServerEvent.StatusChanged _
                        | ServerEvent.Completed _
                        | ServerEvent.MetadataChanged _
                        | ServerEvent.ChildrenChanged _
                        | ServerEvent.ProcsChanged _
                        | ServerEvent.BoardPosted _
                        | ServerEvent.Error _ -> ()
                        | ServerEvent.Snapshot _ -> failtest "duplicate snapshot"

                    Expect.sequenceEqual seqs [ 2L; 3L; 4L ] "ordered, once"
                    Expect.isTrue (engine.TryBeginIdleDrain()) "idle"
                    Expect.isTrue engine.IsDraining "latched"

                    try
                        let! _ = engine.CreateSession(create Environment.CurrentDirectory, ct)
                        failtest "admitted during drain"
                    with :? InvalidOperationException ->
                        ()
                }

            testCaseTask "remote event and UTF-8 byte budgets include sealed deltas until consumed"
            <| fun () ->
                task {
                    let subscriber = Subscriber false

                    let send event =
                        Expect.isTrue (subscriber.Publish event) "accepted"

                    let consume event =
                        task {
                            let! next = subscriber.Next ct
                            Expect.equal next (Some event) "causal order"
                        }

                    let chunk agent text =
                        ServerEvent.Delta(Guid.Empty.ToString "N", agent, "worker", text)

                    let barrier = ServerEvent.StatusChanged SessionStatus.Working

                    let otherRun =
                        ServerEvent.Delta(Guid.NewGuid().ToString "N", "a", "worker", "other")

                    send (chunk "a" "first")
                    send otherRun
                    send (chunk "a" "last")
                    do! consume (chunk "a" "firstlast")
                    do! consume otherRun

                    for _ in 1..40 do
                        for _ in 1..1024 do
                            send (chunk "a" "猫")
                            send (chunk "b" "🦊")

                        send barrier
                        do! consume (chunk "a" (String.replicate 1024 "猫"))
                        do! consume (chunk "b" (String.replicate 1024 "🦊"))
                        do! consume barrier

                    for _ in 1..128 do
                        send (chunk "a" (String.replicate 2048 "🦊"))
                        send barrier

                    Expect.isFalse (subscriber.Publish(chunk "b" "x")) "1 MiB across all agents and events"
                    subscriber.Close()

                    let wedged = Subscriber false

                    for _ in 1..4096 do
                        Expect.isTrue (wedged.Publish barrier) "event capacity"

                    Expect.isFalse (wedged.Publish barrier) "event cap"
                    wedged.Close()

                    for _ in 1..4096 do
                        let! next = wedged.Next ct
                        Expect.equal next (Some barrier) "drain accepted prefix"

                    let! eof = wedged.Next ct
                    Expect.isNone eof "clean disconnect"
                }

            testCaseTask "local subscriber retains lifecycle events through a child tool burst"
            <| fun () ->
                task {
                    let subscriber = Subscriber true

                    let publish e =
                        Expect.isTrue (subscriber.Publish e) "local subscriber stays connected"

                    let call = ToolEvent.Started { id = "1"; name = "read"; args = "{}" }
                    let first = ServerEvent.StatusChanged SessionStatus.Working
                    let runId = Guid.Empty.ToString "N"

                    let last =
                        ServerEvent.Completed
                            {
                                runId = runId
                                outcome = Outcome.Finished "done"
                                spentTokens = 0L
                            }

                    publish first

                    for i = 1 to 1024 do
                        for _ = 1 to 8 do
                            publish (ServerEvent.ToolEvent(runId, string i, "worker", call))

                    publish last
                    subscriber.Close()
                    let! start = subscriber.Next ct
                    Expect.equal start (Some first) "earlier status retained"
                    let mutable next = start

                    while next <> Some last do
                        let! item = subscriber.Next ct
                        Expect.isSome item "completion retained"
                        next <- item
                }

            testEngine "bursty readers coalesce losslessly before tools and completion" full
            <| fun _ server engine id ->
                task {
                    use stop = new CancellationTokenSource(limit)
                    use remote = engine.Subscribe(id, 0L, stop.Token).GetAsyncEnumerator()
                    let client = InProcessEngineClient.create engine
                    use local = (client.subscribe id 0L stop.Token).GetAsyncEnumerator()
                    let parts = [ for i in 1..600 -> $"猫{i}" ]
                    let burst = parts |> List.map delta |> String.concat ""
                    let expected = String.concat "" parts
                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (burst + calls [ "note", """{"content":"saved"}""" ])
                    let! _ = exchange server (burst + finish)
                    let! result = run
                    Expect.isTrue result.IsFinished "no backpressure"

                    for reader in [ remote; local ] do
                        let text = StringBuilder()
                        let mutable tools = 0
                        let mutable chunks = 0

                        while not reader.Current.IsCompleted do
                            let! next = reader.MoveNextAsync()
                            Expect.isTrue next "still connected"

                            match reader.Current with
                            | ServerEvent.Delta(_, agentId, agent, part) ->
                                Expect.equal agentId id "root identity"
                                Expect.equal agent "root" "agent"
                                chunks <- chunks + 1
                                text.Append part |> ignore
                            | ServerEvent.ToolEvent _ ->
                                Expect.equal (text.ToString()) expected "all preceding text before each tool event"
                                tools <- tools + 1
                            | ServerEvent.Completed _ ->
                                Expect.equal (text.ToString()) (expected + expected) "exact final text"
                            | ServerEvent.Snapshot _
                            | ServerEvent.EntryCommitted _
                            | ServerEvent.StatusChanged _
                            | ServerEvent.ApprovalRequired _
                            | ServerEvent.ApprovalResolved _
                            | ServerEvent.MetadataChanged _
                            | ServerEvent.ChildrenChanged _
                            | ServerEvent.ProcsChanged _
                            | ServerEvent.BoardPosted _
                            | ServerEvent.Error _ -> ()

                        Expect.equal tools 2 "both tool events"
                        Expect.equal chunks 2 "one coalesced delta per burst"
                }

            testEngine "slow remote disconnect, in-process lifecycle survives delta flood" full
            <| fun _ server engine id ->
                task {
                    use stop = new CancellationTokenSource(limit)
                    use remote = engine.Subscribe(id, 0L, stop.Token).GetAsyncEnumerator()
                    let client = InProcessEngineClient.create engine
                    use local = (client.subscribe id 0L stop.Token).GetAsyncEnumerator()
                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (calls [ "note", """{"content":"saved"}""" ])
                    let blocks = Array.init 129 (fun i -> $"{i:D4}" + String.replicate 2047 "🐈")
                    let! _ = exchange server ((blocks |> Array.map delta |> String.concat "") + finish)
                    let! result = run
                    Expect.isTrue result.IsFinished "no backpressure"

                    for reader in [ remote; local ] do
                        let text = StringBuilder()
                        let mutable tools = 0
                        let mutable more = true

                        while more && not reader.Current.IsCompleted do
                            let! next = reader.MoveNextAsync()
                            more <- next

                            if next then
                                match reader.Current with
                                | ServerEvent.Delta(_, _, _, part) -> text.Append part |> ignore
                                | ServerEvent.ToolEvent _ -> tools <- tools + 1
                                | ServerEvent.Snapshot _
                                | ServerEvent.EntryCommitted _
                                | ServerEvent.StatusChanged _
                                | ServerEvent.ApprovalRequired _
                                | ServerEvent.ApprovalResolved _
                                | ServerEvent.Completed _
                                | ServerEvent.MetadataChanged _
                                | ServerEvent.ChildrenChanged _
                                | ServerEvent.ProcsChanged _
                                | ServerEvent.BoardPosted _
                                | ServerEvent.Error _ -> ()

                        Expect.equal more (obj.ReferenceEquals(reader, local)) "only remote disconnects"
                        Expect.equal tools 2 "preserve lifecycle"
                        let expected = if more then blocks[97..] else blocks[..127]
                        Expect.equal (text.ToString()) (String.concat "" expected) "bounded complete UTF-8 chunks"
                }

            testCaseTask "shutdown only cleans worktrees under their session leases"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    let! root = engine.CreateSession({ create repo with worktree = true }, ct)

                    let! checkout =
                        Agents.createWorktree home repo "worker" None (Config.currentLaunchEnv ()) ct

                    let tree = ok checkout

                    let child =
                        { root.meta with
                            id = "child"
                            parentId = Some root.meta.id
                            childName = Some "worker"
                            role = SessionRole.Child
                            cwd = tree.path
                            worktree = Some tree
                        }

                    use _held = SessionWriter.Create(home, child) |> ok
                    do! engine.DisposeAsync()
                    Expect.isFalse (Directory.Exists root.meta.cwd) "clean root removed"
                    Expect.isTrue (Directory.Exists tree.path) "busy child untouched"
                    use _reopened = SessionWriter.OpenExisting(home, root.meta.id) |> ok |> fst
                    ()
                }

            testCaseTask "delete drains admitted writes under lease and never lets a second engine reopen the root"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    let cfg = Config.parseConfig "{}"B |> ok

                    let pause, writing, release = pausedBoardWrite ()

                    use owner = new SessionEngine(home, cfg, Web.fetch, writeBoard = pause)
                    use other = new SessionEngine(home, cfg)
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    let! root = owner.CreateSession({ create repo with worktree = true }, ct)
                    let id = root.meta.id
                    let pending = userPost owner id [] "finish before delete"
                    do! writing.Task.WaitAsync limit
                    let deleting = owner.DeleteSession(id, ct)

                    let tryOpen () =
                        task {
                            match! other.SendCommand(id, SessionCommand.UpdateSettings [], ct) with
                            | CommandReply.Refused reason -> return reason
                            | CommandReply.Accepted
                            | CommandReply.Answer _
                            | CommandReply.Started _
                            | CommandReply.BoardPosted _
                            | CommandReply.Forked _ -> return failtest "second engine opened a deleting session"
                        }

                    try
                        Expect.isFalse deleting.IsCompleted "still draining"
                        let! busy = tryOpen ()
                        Expect.equal busy "SessionBusy" "writer still owns the lease"
                    finally
                        release.TrySetResult() |> ignore

                    use timeout = new CancellationTokenSource(limit)

                    while not deleting.IsCompleted do
                        let! blocked = tryOpen ()
                        Expect.contains [ "SessionBusy"; "File not found." ] blocked "leased or hidden"
                        do! Task.Delay(1, timeout.Token)

                    do! deleting
                    let! _ = pending
                    let! missing = tryOpen ()
                    Expect.equal missing "File not found." "deleted"
                    Expect.isError (SessionWriter.OpenExisting(home, id)) "no direct reopen"

                    Expect.isEmpty
                        (Directory.GetDirectories(tmp.Path "home/sessions"))
                        "no resurrected or hidden directory"

                    Expect.isFalse (Directory.Exists(tmp.Path("home/shared/" + id))) "no shared directory"
                }

            let duringRemoval scenario () =
                task {
                    use tmp = new TempDir()
                    let home, repo = tmp.Dir "home", tmp.Dir "repo"
                    do! AgentsTests.initRepo repo

                    let git =
                        tmp.Write
                            "bin/git"
                            """#!/bin/sh
PATH=${PATH#*:}
case " $* " in
  *" worktree remove "*)
    touch removing
    while [ ! -e release ]; do /bin/sleep 0.01; done ;;
esac
exec git "$@"
"""

                    File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                    let original = Environment.GetEnvironmentVariable "PATH"

                    let owner, expire =
                        try
                            Environment.SetEnvironmentVariable("PATH", tmp.Path "bin" + ":" + original)
                            expiring home (Config.parseConfig "{}"B |> ok)
                        finally
                            Environment.SetEnvironmentVariable("PATH", original)

                    use engine = owner
                    let! root = engine.CreateSession({ create repo with worktree = true }, ct)

                    let operation =
                        match scenario with
                        | Delete -> engine.DeleteSession(root.meta.id, ct)
                        | IdleDrain
                        | ShutdownWithWaiters ->
                            expire ()
                            Task.FromResult()

                    let mutable reopen = Task.FromResult()

                    try
                        do!
                            Galatea.TestSupport.waitUntil
                                limit
                                (fun _ -> Task.FromResult(File.Exists(tmp.Path "repo/removing")))
                                "removing checkout"

                        if scenario = Delete then
                            let hidden =
                                Directory.GetDirectories(tmp.Path "home/sessions", ".deleting-*")
                                |> Array.exactlyOne

                            let! _ = Galatea.Maintenance.prune home false ct
                            Expect.isTrue (Directory.Exists hidden) "clean cannot reap an active deletion"
                        else
                            Expect.isError (SessionWriter.OpenExisting(home, root.meta.id)) "lease held during eviction"
                            Expect.equal (engine.ActiveSessionCount()) 0 "cleanup is not client activity"

                            if scenario = ShutdownWithWaiters then
                                let queue token =
                                    task {
                                        do! Task.Yield()

                                        let! _ =
                                            engine.SendCommand(root.meta.id, SessionCommand.Rename "reopened", token)

                                        ()
                                    }

                                let waitForAdmission () =
                                    Galatea.TestSupport.waitUntil
                                        limit
                                        (fun _ -> Task.FromResult(engine.ActiveSessionCount() = 1))
                                        "request waiting behind eviction"

                                use cancel = new CancellationTokenSource()
                                let waiting = queue cancel.Token
                                do! waitForAdmission ()
                                cancel.Cancel()

                                do!
                                    Galatea.TestSupport.throwsTask<OperationCanceledException>
                                        (fun () -> waiting.WaitAsync(limit / 2.))
                                        "cancel before cleanup finishes"

                                Expect.equal (engine.ActiveSessionCount()) 0 "only the sweep remains"
                                reopen <- queue ct
                                do! waitForAdmission ()
                                Expect.isFalse reopen.IsCompleted "cancellation did not release the sweep's gate"
                                Expect.isFalse (engine.TryBeginIdleDrain()) "the waiting request counts as activity"
                            else
                                Expect.isTrue (engine.TryBeginIdleDrain()) "can drain while cleaning"

                            Expect.isFalse (engine.DisposeAsync().IsCompleted) "shutdown joins the sweep"
                            Expect.isTrue engine.IsDraining "shutdown latched before releasing the sweep"
                    finally
                        tmp.Write "repo/release" "" |> ignore

                    do! operation.WaitAsync limit

                    if scenario = Delete then
                        Expect.isEmpty
                            (Directory.GetDirectories(tmp.Path "home/sessions"))
                            "owner removed the directory"
                    else
                        if scenario = ShutdownWithWaiters then
                            try
                                do! reopen.WaitAsync limit
                                failtest "reopened after shutdown"
                            with :? InvalidOperationException as ex ->
                                Expect.equal ex.Message "Engine is draining." "recheck after wake"

                        do! engine.DisposeAsync().AsTask().WaitAsync limit
                        Expect.isFalse (Directory.Exists root.meta.cwd) "checkout removed before shutdown returned"
                        let writer, stored = SessionWriter.OpenExisting(home, root.meta.id) |> ok
                        use _writer = writer
                        Expect.equal stored.title root.meta.title "queued rename never ran"
                }

            testSequenced
            <| testCaseTask "delete keeps the hidden lease throughout worktree removal" (duringRemoval Delete)

            testSequenced
            <| testCaseTask
                "idle eviction retains the lease and joins shutdown during worktree removal"
                (duringRemoval IdleDrain)

            testSequenced
            <| testCaseTask
                "idle eviction admits cancellation and rejects queued reopen after shutdown"
                (duringRemoval ShutdownWithWaiters)

            testCaseTask "a root request rejects a child before repairing either journal"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)

                    let child =
                        { root.meta with
                            id = "child"
                            parentId = Some root.meta.id
                            childName = Some "worker"
                            role = SessionRole.Child
                        }

                    do
                        use _writer = SessionWriter.Create(home, child) |> ok
                        ()

                    let log = tmp.Write "home/sessions/child/history.jsonl" "torn history"
                    let board = tmp.Write "home/sessions/child/board.jsonl" "torn board"

                    try
                        let! _ = history engine child.id
                        failtest "child registered as a root"
                    with :? IOException as ex ->
                        Expect.equal ex.Message "Expected a root session." "role checked before recovery"

                    Expect.equal (File.ReadAllText log) "torn history" "history unchanged"
                    Expect.equal (File.ReadAllText board) "torn board" "board unchanged"

                    use _writer =
                        SessionWriter.OpenExisting(home, child.id, expectedRole = SessionRole.Child)
                        |> ok
                        |> fst

                    Expect.equal (File.ReadAllText log) "" "validated child acquired the released lease"
                }

            testCaseTask "delete refuses a leased child before hiding any member of the family"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    use engine = new SessionEngine(home, Config.parseConfig "{}"B |> ok)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)

                    let child =
                        { root.meta with
                            id = "child"
                            parentId = Some root.meta.id
                            childName = Some "worker"
                            role = SessionRole.Child
                        }

                    do!
                        task {
                            use _writer = SessionWriter.Create(home, child) |> ok

                            try
                                do! engine.DeleteSession(root.meta.id, ct)
                                failtest "deleted a leased child"
                            with :? IOException as ex ->
                                Expect.equal ex.Message "SessionBusy" "busy child"

                            Expect.equal (Journal.listSessions home false |> ok |> List.length) 2 "both still visible"
                        }

                    do! engine.DeleteSession(root.meta.id, ct)
                    Expect.isError (SessionWriter.OpenExisting(home, child.id)) "child deleted"
                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "home/sessions")) "retry removed the family"
                }

            testCaseTask "delete removes clean worktrees and preserves commits ahead of the base"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    use engine = new SessionEngine(tmp.Dir "home", Config.parseConfig "{}"B |> ok)

                    for ahead in [ false; true ] do
                        let! root = engine.CreateSession({ create repo with worktree = true }, ct)
                        let tree = root.meta.worktree.Value

                        if ahead then
                            do! AgentsTests.importRevision tree.path tree.branch $"from refs/heads/{tree.branch}^0\n"

                        do! engine.DeleteSession(root.meta.id, ct)
                        Expect.equal (Directory.Exists tree.path) ahead "only clean, uncommitted checkout removed"
                }

            testCaseTask "a worktree removal failure does not strand shared or staged session directories"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    use engine = new SessionEngine(tmp.Dir "home", Config.parseConfig "{}"B |> ok)
                    let! root = engine.CreateSession({ create repo with worktree = true }, ct)
                    Galatea.GitFixture.run repo [ "worktree"; "lock"; root.meta.cwd ]

                    do!
                        Galatea.TestSupport.throwsTask<IOException>
                            (fun () -> engine.DeleteSession(root.meta.id, ct))
                            "locked checkout reported"

                    Expect.isTrue (Directory.Exists root.meta.cwd) "locked checkout remains"
                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "home/sessions")) "no hidden session"
                    Expect.isFalse (Directory.Exists(tmp.Path $"home/shared/{root.meta.id}")) "shared removed"
                }

            testEngine "delete cancels a waiting tree and removes sessions and shared while preserving dirty work" full
            <| fun tmp server engine id ->
                task {
                    do! AgentsTests.initRepo (tmp.Path "repo")
                    do! command engine id (SessionCommand.UserInput("go", []))

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "agent", """{"op":"spawn","name":"worker","task":"pending","worktree":true}"""
                                    wait
                                ])

                    let! req = accept server
                    let! _ = readBody req

                    let child =
                        Journal.listSessions (tmp.Path "home") false
                        |> ok
                        |> List.find (fun m -> m.role = SessionRole.Child)

                    let dirty = Path.Combine(child.cwd, "dirty")
                    File.WriteAllText(dirty, "x")
                    do! engine.DeleteSession(id, ct).WaitAsync limit
                    Expect.equal (File.ReadAllText dirty) "x" "child work preserved"

                    for path in
                        [
                            tmp.Path("home/sessions/" + child.id)
                            tmp.Path("home/sessions/" + id)
                            tmp.Path("home/shared/" + id)
                        ] do
                        Expect.isFalse (Directory.Exists path) path
                }
        ]

let tests = testList "engine" [ schemas; operations; concurrency; boardTests ]
