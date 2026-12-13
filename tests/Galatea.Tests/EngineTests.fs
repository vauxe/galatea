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

let private command (engine: SessionEngine) id cmd =
    task {
        let! response = engine.SendCommand(id, cmd, ct)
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

let private boardTests =
    testList
        "e2e.board"
        [
            testCaseTask "a paused board write leaves deltas, snapshots and child registration live"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server

                    let pending =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let pause file data =
                        ValueTask(
                            task {
                                pending.TrySetResult() |> ignore
                                do! release.Task.WaitAsync limit
                                do! Journal.writeBoard file data
                            }
                            :> Task
                        )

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

                                Expect.equal stream.Current (ServerEvent.Delta("root", "live")) "streaming during write"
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

            testEngine "board marker failure cannot hide a committed history rewind" full
            <| fun tmp server engine id ->
                task {
                    for text in [ "one"; "two" ] do
                        do! command engine id (SessionCommand.UserInput(text, []))
                        let! _ = exchange server (answer "done")
                        let! _ = idle engine id
                        ()

                    let! _ = userPost engine id [] "discard"
                    use stream = engine.Subscribe(id, 4L, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let file = tmp.Path $"home/sessions/{id}/board.jsonl"
                    File.Move(file, file + ".saved")
                    Directory.CreateDirectory file |> ignore

                    try
                        do! command engine id (SessionCommand.Rewind 2L)
                    finally
                        Directory.Delete file
                        File.Move(file + ".saved", file)

                    let! _ = stream.MoveNextAsync()
                    Expect.equal stream.Current (ServerEvent.StatusChanged SessionStatus.Working) "rewind started"
                    let! _ = stream.MoveNextAsync()

                    Expect.equal
                        stream.Current
                        (ServerEvent.EntryCommitted { seq = 5L; event = Event.Rewind 2L })
                        "published"

                    let! _ = stream.MoveNextAsync()
                    Expect.isTrue stream.Current.IsError "failed marker reported"
                    let! h = history engine id
                    Expect.equal (h.snapshotSeq, h.entries.Length) (5L, 2) "committed history is visible"
                    let! posts = engine.GetBoard(id, 0L, ct)
                    Expect.isEmpty posts "live view agrees with history"

                    let! blocked =
                        engine.SendCommand(id, SessionCommand.BoardPost([], "before recovery"), ct)

                    Expect.isTrue blocked.IsRefused "missing marker blocks later posts"

                    do! engine.DisposeAsync()

                    use recovered =
                        new SessionEngine(tmp.Path "home", full (config (Seq.exactlyOne server.Prefixes)))

                    let! next, _, _ = userPost recovered id [] "after recovery"
                    Expect.equal next.rootSeq 2L "new posts use the committed cut"
                    Expect.equal (Journal.readBoard (tmp.Path $"home/sessions/{id}")) (Ok [ next ]) "disk agrees"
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
                    Expect.equal (notified, offline) ([], [ "b"; "root"; "a" ]) "idle targets"
                    Expect.isFalse (File.Exists(tmp.Path $"home/shared/{id}/board.jsonl")) "private journal"
                    Expect.equal (engine.ActiveSessionCount()) 0 "idle user post never wakes"
                    do! command engine id (SessionCommand.UpdateSettings(Setting.Plan true))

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
                    Expect.equal resumed.seq 1102L "no reuse after rewind"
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

                    Expect.equal
                        (active |> List.map _.author)
                        [ "user"; "user"; "root"; "alpha"; "leaf"; "leaf" ]
                        "trusted identities"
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

let private operations =
    testList
        "e2e.engine"
        [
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
                    Expect.isFalse (File.Exists audit) "no review"
                    File.WriteAllText(audit, "private verdict")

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
                    Expect.equal (File.ReadAllText audit) "private verdict" "reviewer never invoked"
                    Expect.equal engine.SpentTokens 15L "main inference only"

                    do! command engine id (SessionCommand.UpdateSettings(Setting.Autonomy Autonomy.Full))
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

                    for output in results h |> List.skip 4 do
                        Expect.isTrue output.isError "audit unavailable even in Full"
                        has output.content "safety review log"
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
                    do! command engine s.meta.id (SessionCommand.UpdateSettings(Setting.Plan false))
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
                    do! command engine id (SessionCommand.UpdateSettings(Setting.Plan true))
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

                    for dir in Directory.GetDirectories(tmp.Path "home/sessions") do
                        let name = Path.GetFileName dir

                        if name <> id then
                            use _released = SessionWriter.Open(tmp.Path "home", name) |> ok
                            ()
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
                    | CommandReply.Accepted
                    | CommandReply.Refused _
                    | CommandReply.BoardPosted _
                    | CommandReply.Answer _ -> failtestf "fork failed %O" fork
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
                    let! summary = exchange server (delta "short" + finish)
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
                    | CommandReply.Accepted
                    | CommandReply.Refused _
                    | CommandReply.BoardPosted _
                    | CommandReply.Answer _ -> failtest "fork"
                }
        ]

let private concurrency =
    testList
        "e2e.engine.concurrency"
        [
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
                            | ServerEvent.Completed outcome ->
                                Expect.equal outcome expected "turn boundary"
                                doneReading <- true
                            | ServerEvent.Snapshot _
                            | ServerEvent.StatusChanged _
                            | ServerEvent.ToolEvent _
                            | ServerEvent.Delta _
                            | ServerEvent.ApprovalRequired _
                            | ServerEvent.ApprovalResolved _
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
                        use _writer = SessionWriter.Open(tmp.Path "home", meta.id) |> ok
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

                    let chunk agent text = ServerEvent.Delta(agent, text)
                    let barrier = ServerEvent.StatusChanged SessionStatus.Working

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
                    let last = ServerEvent.Completed(Outcome.Finished "done")
                    publish first

                    for i = 1 to 1024 do
                        for _ = 1 to 8 do
                            publish (ServerEvent.ToolEvent(string i, call))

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
                            | ServerEvent.Delta(agent, part) ->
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
                                | ServerEvent.Delta(_, part) -> text.Append part |> ignore
                                | ServerEvent.ToolEvent _ -> tools <- tools + 1
                                | ServerEvent.Snapshot _
                                | ServerEvent.EntryCommitted _
                                | ServerEvent.StatusChanged _
                                | ServerEvent.ApprovalRequired _
                                | ServerEvent.ApprovalResolved _
                                | ServerEvent.Completed _
                                | ServerEvent.BoardPosted _
                                | ServerEvent.Error _ -> ()

                        Expect.equal more (obj.ReferenceEquals(reader, local)) "only remote disconnects"
                        Expect.equal tools 2 "preserve lifecycle"
                        let expected = if more then blocks[97..] else blocks[..127]
                        Expect.equal (text.ToString()) (String.concat "" expected) "bounded complete UTF-8 chunks"
                }

            testEngine "delete cancels waiting tree, removes sessions, shared and dirty worktree" full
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

                    File.WriteAllText(Path.Combine(child.cwd, "dirty"), "x")
                    do! engine.DeleteSession(id, ct).WaitAsync limit

                    for path in
                        [
                            child.cwd
                            tmp.Path("home/sessions/" + child.id)
                            tmp.Path("home/sessions/" + id)
                            tmp.Path("home/shared/" + id)
                        ] do
                        Expect.isFalse (Directory.Exists path) path
                }
        ]

let tests = testList "engine" [ schemas; operations; concurrency; boardTests ]
