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
      "defaultModel":"primary","reviewModel":"review","maxConcurrentInfer":2}"""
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

let private anthropic (cfg: AppConfig) =
    { cfg with
        models = cfg.models |> List.map (fun model -> { model with webSearch = true })
        providers =
            [
                { cfg.providers.Head with
                    kind = ProviderKind.Anthropic
                }
            ]
    }

let private anthropicBlock value =
    event "content_block_start" (fun w ->
        w.WritePropertyName "content_block"
        w.WriteRawValue(value: string))
    + event "content_block_stop" ignore

let private anthropicFinish reason =
    event "message_delta" (fun w -> fields w "delta" (fun w -> str w "stop_reason" reason))
    + event "message_stop" ignore

let private delayProcessExit () =
    let delayed =
        TaskCompletionSource<unit -> unit>(TaskCreationOptions.RunContinuationsAsynchronously)

    let createTable publish =
        new ProcessTable(
            onChanged =
                function
                | ProcessChange.Stopped _ as event -> delayed.TrySetResult(fun () -> publish event) |> ignore
                | ProcessChange.Started _ as event -> publish event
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
    | ServerEvent.ChildStarted _
    | ServerEvent.ChildStopped _
    | ServerEvent.ProcStarted _
    | ServerEvent.ProcStopped _
    | ServerEvent.QuestionRequired _
    | ServerEvent.QuestionResolved _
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

let private notify target path summary =
    "agent", sprintf """{"op":"notify","target":"%s","path":"%s","summary":"%s"}""" target path summary

let private peerTests =
    testList
        "e2e.peers"
        [
            testEngine "notifications merge in memory without interrupting wait or entering history" full
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! rootBody = exchange server (calls [ spawn; wait ])

                    let spec =
                        JsonElement.Parse rootBody
                        |> getList "tools" (fun t -> t)
                        |> List.find (fun t -> getString "name" t = "agent")

                    let ops =
                        spec
                        |> property "parameters"
                        |> property "properties"
                        |> property "op"
                        |> getList "enum" asString

                    Expect.equal ops [ "spawn"; "send"; "wait"; "kill"; "peers"; "notify" ] "root schema"

                    let! childBody =
                        exchange
                            server
                            (calls
                                [
                                    notify id "path" "superseded"
                                    for i in 1 .. Notifications.capacity do
                                        notify id (string i) $"update{i}"
                                    notify id "path" "winner"
                                    notify "@all" "path" "forbidden"
                                    notify "absent" "path" "missed"
                                ])

                    has childBody "peers"
                    let! pending = accept server
                    let! body = readBody pending

                    for term in [ "Delivered"; "QueueFull"; "Offline"; "Only root" ] do
                        has body term

                    let! live = history engine id
                    let child = List.exactlyOne live.activeChildren
                    let childDir = tmp.Path $"home/sessions/{child.sessionId}"
                    let receipts = Journal.readEntries childDir |> ok |> toolResults
                    Expect.equal receipts.Length (Notifications.capacity + 4) "one receipt per operation"
                    has receipts[Notifications.capacity].content "QueueFull"
                    has receipts[Notifications.capacity + 1].content "Delivered"
                    Expect.isTrue receipts[Notifications.capacity + 2].isError "child cannot broadcast"
                    Expect.equal (results live).Length 1 "wait still blocked"
                    reply pending 200 "text/event-stream" (answer "child done")

                    let expectedNotice =
                        $"[notify #{Notifications.capacity + 2} from {child.sessionId}] path: winner"

                    let! next = exchange server (calls [ "note", """{"content":"next"}""" ])
                    has next "child done"
                    has next expectedNotice

                    for term in [ "superseded"; "forbidden"; "missed" ] do
                        Expect.isFalse (next.Contains(term, StringComparison.Ordinal)) term

                    let! final = exchange server (answer "done")
                    has final expectedNotice
                    let! h = idle engine id

                    let persistedNotices (entries: Entry list) =
                        entries
                        |> List.choose (fun e ->
                            match e.event with
                            | Event.Input(Notice, text, []) when text.StartsWith("[notify #", StringComparison.Ordinal) ->
                                Some text
                            | _ -> None)

                    let rootNotices = persistedNotices h.entries
                    Expect.contains rootNotices expectedNotice "consumed notice persisted in receiver history"
                    Expect.equal (rootNotices |> List.filter ((=) expectedNotice) |> List.length) 1 "persisted once"

                    for term in [ "superseded"; "forbidden"; "missed" ] do
                        Expect.isFalse
                            (rootNotices |> List.exists (fun n -> n.Contains(term, StringComparison.Ordinal)))
                            term

                    let! fork = engine.SendCommand(id, SessionCommand.Fork h.snapshotSeq, ct)

                    match fork with
                    | CommandReply.Forked summary ->
                        let! forked = history engine summary.meta.id
                        Expect.contains (persistedNotices forked.entries) expectedNotice "fork retains consumed notice"
                    | CommandReply.Accepted
                    | CommandReply.Started _
                    | CommandReply.Answer _
                    | CommandReply.Refused _ -> failtest "fork"

                    do! command engine id (SessionCommand.Rewind 0L)
                    let! rewound = history engine id
                    Expect.isEmpty (persistedNotices rewound.entries) "rewind clears active consumed notices"

                    let childHistory =
                        File.ReadAllText(tmp.Path $"home/sessions/{child.sessionId}/history.jsonl")

                    Expect.isFalse
                        (childHistory.Contains("[notify #", StringComparison.Ordinal))
                        "sender history has no incoming notice"
                }

            testEngine "root broadcasts only to online peers and stopped peers stay offline" full
            <| fun tmp server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("start", []))

                    let! _ =
                        exchange server (calls [ spawn; notify "@all" "root/a" "broadcast-value"; wait ])

                    let! request = accept server
                    let! first = readBody request
                    let! live = until engine id (fun h -> (results h).Length = 2)
                    let child = List.exactlyOne live.activeChildren
                    reply request 200 "text/event-stream" (calls [ "agent", """{"op":"peers"}""" ])
                    let! second = exchange server (answer "finished")

                    Expect.isTrue
                        (first.Contains("broadcast-value", StringComparison.Ordinal)
                         || second.Contains("broadcast-value", StringComparison.Ordinal))
                        "broadcast delivered to online child"

                    let childDir = tmp.Path $"home/sessions/{child.sessionId}"
                    let childEntries = Journal.readEntries childDir |> ok

                    let broadcastCount =
                        childEntries
                        |> List.filter (fun e ->
                            match e.event with
                            | Event.Input(Notice, text, []) ->
                                text.Contains("broadcast-value", StringComparison.Ordinal)
                            | _ -> false)
                        |> List.length

                    Expect.equal broadcastCount 1 "consumed broadcast persisted once in child history"
                    let! _ = exchange server (calls [ notify child.sessionId "p" "late" ])
                    let! _ = exchange server (answer "done")
                    let! h = idle engine id
                    let outputs = results h
                    let receipt = JsonElement.Parse outputs[1].content
                    Expect.equal (getInt64 "delivered" receipt, getInt64 "queueFull" receipt) (1L, 0L) "online targets"
                    has outputs[3].content "Offline"
                }

            testEngine "same-name grandchildren have distinct streams, tools, shared paths and peers" (fun cfg ->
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
                            use doc = JsonDocument.Parse body

                            let schema =
                                getList "tools" (fun t -> t) doc.RootElement
                                |> List.find (fun t -> getString "name" t = "agent")

                            let op = schema |> property "parameters" |> property "properties" |> property "op"
                            Expect.equal (getList "enum" asString op) [ "peers"; "notify" ] "leaf schema"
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

                    let report req own self other =
                        task {
                            reply
                                req
                                200
                                "text/event-stream"
                                (delta own
                                 + calls
                                     [
                                         "agent", """{"op":"peers"}"""
                                         notify other "artifact" ("report-" + own)
                                         "edit",
                                         """{"op":"create","path":"$GALATEA_SHARED_DIR/own","content":"published"}"""
                                         "edit",
                                         sprintf
                                             """{"op":"create","path":"$GALATEA_SHARED/%s/bad","content":"bad"}"""
                                             other
                                         "edit", """{"op":"create","path":"$GALATEA_SHARED/bad","content":"bad"}"""
                                         "shell",
                                         sprintf """{"op":"exec","cwd":"$GALATEA_SHARED/%s","cmd":"touch bad"}""" other
                                         "shell", """{"op":"exec","cmd":"echo test > $GALATEA_SHARED_DIR/by-shell"}"""
                                         for op in [ "spawn"; "wait"; "send"; "kill" ] do
                                             "agent", sprintf """{"op":"%s"}""" op
                                     ])

                            let! pending, next = request ()
                            let shared = tmp.Path $"home/shared/{id}"
                            let dir = Path.Combine(shared, self)
                            has next "Maximum depth reached"

                            let outputs =
                                Journal.readEntries (tmp.Path $"home/sessions/{self}") |> ok |> toolResults

                            use peers = JsonDocument.Parse outputs[0].content
                            Expect.equal (getString "writableDir" peers.RootElement) dir "own"

                            let peers =
                                getList
                                    "peers"
                                    (fun e -> getString "sessionId" e, getString "sharedDir" e)
                                    peers.RootElement

                            Expect.contains peers (id, Path.Combine(shared, "root")) "root"
                            Expect.contains peers (other, Path.Combine(shared, other)) "other"
                            Expect.equal (mode dir) 0o700 "private directory"
                            Expect.equal (File.ReadAllText(Path.Combine(dir, "own"))) "published" "own edit"
                            Expect.equal (File.ReadAllText(Path.Combine(dir, "by-shell")).Trim()) "test" "own shell"

                            Expect.equal
                                (outputs |> List.map _.isError)
                                [ false; false; false; true; true; true; false; true; true; true; true ]
                                "write boundaries and leaf decoder"

                            Expect.isFalse (File.Exists(Path.Combine(shared, other, "bad"))) "peer protected"
                            Expect.isFalse (File.Exists(Path.Combine(shared, "bad"))) "shared root protected"
                            return pending, next
                        }

                    let! pendingA, _ = report workerA "alpha" a b
                    let! pendingB, bodyB = report workerB "beta" b a
                    has bodyB "report-alpha"
                    let read = sprintf """{"op":"text","path":"$GALATEA_SHARED/%s/own"}""" a
                    reply pendingB 200 "text/event-stream" (calls [ "read", read ])
                    let! pendingB, _ = request ()

                    let readResult =
                        Journal.readEntries (tmp.Path $"home/sessions/{b}")
                        |> ok
                        |> toolResults
                        |> List.last

                    Expect.stringContains readResult.content "1: published" "peer read"


                    for req in [ pendingA; pendingB ] do
                        reply req 200 "text/event-stream" (answer "done")
                        let! _ = exchange server (answer "parent finished")
                        ()

                    let! _ = exchange server (answer "root finished")
                    let! _ = idle engine id

                    let deltas, tools = ResizeArray<_>(), ResizeArray<_>()
                    let children, stopped = ResizeArray<SessionId>(), ResizeArray<SessionId>()

                    while not stream.Current.IsCompleted do
                        let! more = stream.MoveNextAsync()
                        Expect.isTrue more "stream open"

                        match stream.Current with
                        | ServerEvent.Delta(_, agent, "worker", text) -> deltas.Add(agent, text)
                        | ServerEvent.ToolEvent(_, agent, "worker", ToolEvent.Started call) when call.id = "call_1" ->
                            tools.Add(agent, call.args)
                        | ServerEvent.ChildStarted child -> children.Add child.sessionId
                        | ServerEvent.ChildStopped child -> stopped.Add child
                        | ServerEvent.Delta _
                        | ServerEvent.ToolEvent _
                        | ServerEvent.Snapshot _
                        | ServerEvent.EntryCommitted _
                        | ServerEvent.MetadataChanged _
                        | ServerEvent.ProcStarted _
                        | ServerEvent.ProcStopped _
                        | ServerEvent.QuestionRequired _
                        | ServerEvent.QuestionResolved _
                        | ServerEvent.ApprovalRequired _
                        | ServerEvent.ApprovalResolved _
                        | ServerEvent.StatusChanged _
                        | ServerEvent.Completed _
                        | ServerEvent.Error _ -> ()

                    Expect.equal children.Count 4 "one start per child"
                    Expect.equal (Seq.sort children |> Seq.toList) (Seq.sort stopped |> Seq.toList) "one stop per child"

                    for agent, name in [ a, "alpha"; b, "beta" ] do
                        Expect.contains children agent "registered"

                        Expect.contains deltas (agent, name) "worker delta"

                        let _, args =
                            tools |> Seq.filter (fun (owner, _) -> owner = agent) |> Seq.exactlyOne

                        has args ("report-" + name)
                }

            testEngine "a new root skips scanning on first spawn and recovers descendants on a new lease" full
            <| fun tmp server engine id ->
                task {
                    let send name =
                        "agent", sprintf """{"op":"send","name":"%s","message":"resume"}""" name

                    let leaf = "agent", """{"op":"spawn","name":"leaf","task":"nested"}"""
                    // Any new directory scan would encounter this unrelated broken store.
                    let sentinel = tmp.Write "home/sessions/unrelated/meta.json" "{"

                    try
                        Expect.isError (Journal.listSessions (tmp.Path "home") false) "probe catches a scan"
                        do! command engine id (SessionCommand.UserInput("start", []))
                        let! _ = exchange server (calls [ spawn; wait ])
                        let! worker = accept server
                        let! _ = readBody worker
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

                    do! engine.DisposeAsync()

                    use restored =
                        new SessionEngine(tmp.Path "home", full (config (Seq.exactlyOne server.Prefixes)))

                    do! command restored id (SessionCommand.UserInput("restart", []))
                    let! _ = exchange server (calls [ send "worker"; wait ])
                    let! workerBody = exchange server (calls [ send "leaf"; wait ])
                    has workerBody "second worker"
                    let! leafBody = exchange server (answer "third leaf")
                    has leafBody "second leaf"
                    let! _ = exchange server (answer "third worker")
                    let! _ = exchange server (answer "third root")
                    let! _ = idle restored id
                    ()
                }

            testEngine "root steering refuses overflow and settles all admitted inputs on cancel" full
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("start", []))
                    let! req = accept server
                    let! _ = readBody req

                    for _ in 1 .. Agents.steerCapacity do
                        do! command engine id (SessionCommand.Steer "accepted")

                    for input in [ SessionCommand.Steer "overflow"; SessionCommand.NoticeInput "overflow" ] do
                        let! refused = engine.SendCommand(id, input, ct)
                        Expect.equal refused (CommandReply.Refused "Steering queue full.") "no restart"

                    do! command engine id SessionCommand.Cancel
                    let! ended = idle engine id

                    let accepted =
                        ended.entries
                        |> List.filter (fun e -> e.event = Event.Input(User, "accepted", []))

                    Expect.equal accepted.Length Agents.steerCapacity "all acknowledged prompts committed"
                }

        ]

let private schemas =
    testList
        "unit.engine"
        [
            test "a notification storm stays bounded and coalesces by both sender and path" {
                let inbox = Notifications.Inbox()

                let put seq sender path =
                    Notifications.enqueue
                        inbox
                        {
                            seq = seq
                            senderId = sender
                            path = path
                            summary = string seq
                        }

                for i in 1L .. 4096L do
                    Expect.equal (put i "a" "same") NotificationStatus.Delivered "coalesced"

                Expect.equal (put 4097L "b" "same") NotificationStatus.Delivered "separate sender"

                for i in 1 .. Notifications.capacity - 2 do
                    Expect.equal (put (4100L + int64 i) "b" (string i)) NotificationStatus.Delivered "distinct path"

                Expect.equal (put 5000L "c" "same") NotificationStatus.QueueFull "at capacity"
                Expect.equal (put 5001L "a" "same") NotificationStatus.Delivered "replacement at capacity"

                let drained = Notifications.drain inbox
                Expect.equal drained.Length Notifications.capacity "bounded"

                Expect.equal drained.Head (Notice, "[notify #4097 from b] same: 4097", []) "other sender retained"

                Expect.equal (List.last drained) (Notice, "[notify #5001 from a] same: 5001", []) "latest last"
            }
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
        | CommandReply.Answer _
        | CommandReply.Forked _ -> failtest "oversized input admitted"
    }

let private cancelMcp methodName =
    testEngine $"caller cancellation during MCP {methodName} settles as cancelled" (fun cfg ->
        let source =
            {
                name = "local"
                readOnly = true
                timeoutMs = None
                required = false
                transport = McpTransport.Http(cfg.providers.Head.baseUrl.Value, None, [])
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

            let proxy =
                if methodName = "tools/call" then
                    "mcp_read", """{"name":"mcp__local__echo","arguments":{}}"""
                else
                    "tool_search", "{}"

            let! _ = exchange server (calls [ proxy ])

            do!
                respond
                    "initialize"
                    """{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}"""

            let! notification, _ = receive "notifications/initialized"
            reply notification 202 "application/json" ""

            if methodName = "tools/call" then
                do! respond "tools/list" """{"tools":[{"name":"echo","inputSchema":{"type":"object"}}]}"""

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

            testEngine "flat built-in contracts reject mixed edit forms and invalid questions" full
            <| fun tmp server engine id ->
                task {
                    let run = engine.RunHeadless(prompt id, ct)

                    let invalid =
                        [
                            "edit", """{"op":"create","path":"a","content":"text","new":"x"}"""
                            "edit", """{"op":"delete","path":"a","content":"no"}"""
                            "edit", """{"op":"replace","path":"a"}"""
                            "edit", """{"op":"replace","path":"a","old":"x"}"""
                            "edit", """{"op":"replace","path":"a","edits":[]}"""
                            "edit",
                            """{"op":"replace","path":"a","old":"x","new":"y","edits":[{"old":"x","new":"z"}]}"""
                            "edit", """{"op":"replace","path":"a","edits":[{"old":"x","new":"z","other":"z"}]}"""
                            "agent", """{"op":"spawn","name":"typo","task":"inspect","read_only":true}"""
                            "agent", """{"op":"spawn","name":"typo","task":"inspect","work_tree":true}"""
                            "agent", """{"op":"peers","readonly":true}"""
                            "agent", """{"op":"wait","names":null}"""
                            "agent", """{"op":"wait","timeout_ms":-1}"""
                            "agent", """{"op":"wait","mode":"unknown"}"""
                            "read", """{"op":"list","path":null}"""
                            "read", """{"op":"text","path":"a","start_line":2147483648}"""
                            "shell", """{"op":"exec","cmd":"echo hi","pty":null}"""
                            "ask_user", """{"prompt":"choose","options":null}"""
                            "ask_user", """{"prompt":" "}"""
                            "ask_user", """{"prompt":"choose","options":[""]}"""
                            "ask_user", """{"prompt":"choose","options":["a","b","c","d","e","f","g"]}"""
                        ]

                    let! body =
                        exchange
                            server
                            (calls
                                [
                                    "edit", """{"op":"create","path":"a","content":"x"}"""
                                    yield! invalid
                                    "edit", """{"op":"replace","path":"a","old":"x","new":"y"}"""
                                    "edit", """{"op":"replace","path":"a","edits":[{"old":"y","new":"z"}]}"""
                                ])

                    let tools = JsonElement.Parse(body) |> getList "tools" (fun t -> t)

                    for tool in tools do
                        let schema = property "parameters" tool
                        Expect.isFalse (getBool "additionalProperties" schema) (getString "name" tool)
                        Expect.isFalse (String.IsNullOrWhiteSpace(getString "description" tool)) "description"

                        for token in [ "$ref"; "oneOf"; "anyOf" ] do
                            Expect.isFalse (schema.GetRawText().Contains(token, StringComparison.Ordinal)) token

                        match getString "name" tool with
                        | "edit" ->
                            has (getString "description" tool) "never both"
                            Expect.equal (getList "required" asString schema) [ "op"; "path" ] "only common fields"
                            let edits = schema |> property "properties" |> property "edits"
                            Expect.equal (getInt64 "minItems" edits) 1L "nonempty"

                            Expect.equal
                                (getList "required" asString (property "items" edits))
                                [ "old"; "new" ]
                                "each edit"
                        | "ask_user" ->
                            Expect.equal
                                (schema |> property "properties" |> property "options" |> getInt64 "maxItems")
                                6L
                                "option cap"
                        | _ -> ()

                    let! _ = exchange server (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsFinished "invalid questions never suspend"
                    let! doneSession = history engine id

                    Expect.equal
                        (results doneSession |> List.map _.isError)
                        [ false; yield! List.replicate invalid.Length true; false; false ]
                        "only valid forms"

                    Expect.equal (File.ReadAllText(tmp.Path "repo/a")) "z" "both replace forms"
                }

            testEngine "interactive questions reply with selected labels or free text and cancel cleanly" ask
            <| fun _ server engine id ->
                task {
                    use timeout = new CancellationTokenSource(limit)
                    use stream = engine.Subscribe(id, 0L, timeout.Token).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()

                    let expectEvent expected =
                        task {
                            while stream.Current <> expected do
                                let! more = stream.MoveNextAsync()
                                Expect.isTrue more "question stream remains open"
                        }

                    do! command engine id (SessionCommand.UserInput("choose", []))

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "ask_user",
                                    """{"prompt":"Pick","options":["one","two","three","four","five","six"]}"""
                                    "ask_user", """{"prompt":"Explain"}"""
                                ])

                    let pending prompt options =
                        task {
                            let! h = until engine id (fun h -> h.pendingQuestions.Count = 1)
                            let q = h.pendingQuestions.Values |> Seq.exactlyOne

                            Expect.equal
                                (q.sessionId, q.agentName, q.prompt, q.options)
                                (id, "root", prompt, options)
                                "question"

                            Expect.isEmpty h.pendingApprovals "no approval substituted"
                            do! expectEvent (ServerEvent.QuestionRequired q)
                            return q.questionId
                        }

                    let! first = pending "Pick" [ "one"; "two"; "three"; "four"; "five"; "six" ]
                    do! command engine id (SessionCommand.AnswerQuestion(first, "six"))
                    do! expectEvent (ServerEvent.QuestionResolved first)
                    let! second = pending "Explain" []
                    do! command engine id (SessionCommand.AnswerQuestion(second, "my own words"))
                    let! continuation = exchange server (answer "done")
                    has continuation "my own words"
                    let! complete = idle engine id

                    Expect.equal
                        (results complete |> List.map (fun r -> r.content, r.isError))
                        [ ("six", false); ("my own words", false) ]
                        "ordinary outputs"

                    do! command engine id (SessionCommand.UserInput("again", []))
                    let! _ = exchange server (calls [ "ask_user", """{"prompt":"Waiting"}""" ])
                    let! last = pending "Waiting" []
                    do! command engine id SessionCommand.Cancel
                    let! stopped = idle engine id
                    do! expectEvent (ServerEvent.QuestionResolved last)
                    Expect.isEmpty stopped.pendingQuestions "question withdrawn"
                    Expect.equal (results stopped |> List.last |> _.content) "[Interrupted]" "paired tool"
                    let! late = engine.SendCommand(id, SessionCommand.AnswerQuestion(last, "late"), ct)
                    Expect.isTrue late.IsRefused "no late reply"
                }

            testEngine "unattended questions expire, resolve once and release the scheduled run" ask
            <| fun _ server engine id ->
                task {
                    use stream = engine.Subscribe(id, 0L, ct).GetAsyncEnumerator()
                    let! _ = stream.MoveNextAsync()
                    let ttl = TimeSpan.FromMilliseconds 500.
                    let _, completion = engine.StartRun(id, "scheduled", Some ttl, true, ct) |> ok
                    let! _ = exchange server (calls [ "ask_user", """{"prompt":"Unattended?"}""" ])
                    let! pending = until engine id (fun h -> h.pendingQuestions.Count = 1)
                    let question = pending.pendingQuestions.Values |> Seq.exactlyOne
                    let! body = exchange server (answer "continued")
                    has body "Unattended question TTL expired."
                    let! finished = completion.WaitAsync limit
                    Expect.equal finished.outcome (Outcome.Finished "continued") "run completed"

                    let events = ResizeArray<ServerEvent>()

                    while not stream.Current.IsCompleted do
                        let! more = stream.MoveNextAsync().AsTask().WaitAsync limit
                        Expect.isTrue more "stream remains open"

                        if stream.Current.IsQuestionRequired || stream.Current.IsQuestionResolved then
                            events.Add stream.Current

                    Expect.sequenceEqual
                        events
                        [
                            ServerEvent.QuestionRequired question
                            ServerEvent.QuestionResolved question.questionId
                        ]
                        "one expiry"

                    let! ended = history engine id
                    Expect.isEmpty ended.pendingQuestions "removed"
                    let output = results ended |> List.exactlyOne

                    Expect.equal
                        (output.isError, output.content)
                        (true, "Unattended question TTL expired.")
                        "tool error"

                    let! late =
                        engine.SendCommand(id, SessionCommand.AnswerQuestion(question.questionId, "late"), ct)

                    Expect.isTrue late.IsRefused "expired question cannot be answered"
                }

            testEngine "read.search uses Git by default with bounded explicit and external fallbacks" id
            <| fun tmp server engine id ->
                task {
                    let repo = tmp.Path "repo"
                    Galatea.GitFixture.run repo [ "init"; "-q" ]
                    tmp.Write "repo/.gitignore" "ignored/\n" |> ignore
                    tmp.Write "repo/ignored/file" "needle ignored" |> ignore
                    tmp.Write "repo/normal" "needle visible" |> ignore
                    tmp.Write "repo/.env" "needle private" |> ignore
                    tmp.Write "repo/many" (String.replicate 101 "many\n") |> ignore

                    tmp.Write "repo/long" (String.replicate 101 ("oversized" + String('a', 500) + "\n"))
                    |> ignore

                    tmp.Write "extra/file" "needle outside" |> ignore
                    tmp.Write $"home/shared/{id}/root/data" "needle shared" |> ignore
                    File.CreateSymbolicLink(tmp.Path "repo/sym", tmp.Path "repo/.env") |> ignore
                    do! command engine id (SessionCommand.UpdateSettings [ Setting.AddDir(tmp.Path "extra", true) ])

                    let search path pattern =
                        "read", sprintf """{"op":"search","path":"%s","pattern":"%s"}""" path pattern

                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    search "." "needle"
                                    search "ignored" "needle"
                                    search "ignored/file" "needle"
                                    search (tmp.Path "extra") "needle"
                                    search "$GALATEA_SHARED" "needle"
                                    search "many" "many"
                                    search "long" "oversized"
                                ])

                    let! _ = exchange server (answer "ok")
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsFinished "read-only fast path"
                    let! h = history engine id
                    let output = results h
                    has output.Head.content "needle visible"

                    for hidden in [ "ignored"; "private" ] do
                        Expect.isFalse (output.Head.content.Contains(hidden, StringComparison.Ordinal)) hidden

                    for i, word in [ 1, "ignored"; 2, "ignored"; 3, "outside"; 4, "shared" ] do
                        has output[i].content ("needle " + word)

                    for i in [ 5; 6 ] do
                        has output[i].content "\n[truncated]"

                    Expect.isSome output[6].spillId "large search spills"
                }

            testEngine "read.search uses the target Git root and directory ignore rules even with a tracked child" id
            <| fun tmp server engine id ->
                task {
                    let repo = tmp.Path "repo"
                    Galatea.GitFixture.run repo [ "init"; "-q" ]
                    tmp.Write "repo/.gitignore" "build/\n*.log\n" |> ignore
                    tmp.Write "repo/build/.keep" "" |> ignore
                    Galatea.GitFixture.run repo [ "add"; "-f"; "build/.keep" ]
                    tmp.Write "repo/build/generated" "needle generated" |> ignore
                    tmp.Write "repo/ordinary/ignored.log" "needle ignored" |> ignore
                    Galatea.GitFixture.run (tmp.Dir "repo/sub") [ "init"; "-q" ]
                    tmp.Write "repo/sub/.gitignore" "*.tmp\n" |> ignore
                    tmp.Write "repo/sub/visible.log" "needle nested" |> ignore
                    tmp.Write "repo/sub/hidden.tmp" "needle hidden" |> ignore

                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    for path in [ "."; "sub"; "build"; "ordinary" ] ->
                                        "read", sprintf """{"op":"search","path":"%s","pattern":"needle"}""" path
                                ])

                    let! _ = exchange server (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsFinished "search finished"
                    let! h = history engine id
                    let outputs = results h
                    Expect.all outputs (fun output -> not output.isError) "successful searches"

                    Expect.isEmpty
                        outputs[0].content
                        "outer Git listing excludes the nested repository and ignored files"

                    has outputs[1].content "needle nested"
                    Expect.isFalse (outputs[1].content.Contains "hidden") "nested ignore rules apply"
                    has outputs[2].content "needle generated"
                    Expect.isEmpty outputs[3].content "non-ignored directory with no visible files stays empty"
                }

            testSequenced
            <| testCaseTask
                "Git listing overflow survives a complete read.search fallback in a small subdirectory"
                (fun () ->
                    task {
                        use tmp = new TempDir()
                        let server, url = LoopbackHttp.listenHttp ()
                        use listener = server
                        let git = tmp.Write "bin/git" "#!/bin/sh\nhead -c 8388609 /dev/zero\n"
                        File.SetUnixFileMode(git, enum<UnixFileMode> 0o700)
                        let original = Environment.GetEnvironmentVariable "PATH"

                        use engine =
                            try
                                Environment.SetEnvironmentVariable("PATH", tmp.Path "bin" + ":" + original)
                                new SessionEngine(tmp.Dir "home", full (config url))
                            finally
                                Environment.SetEnvironmentVariable("PATH", original)

                        tmp.Dir "repo/.git" |> ignore
                        tmp.Write "repo/small/file" "needle" |> ignore
                        let! root = engine.CreateSession(create (tmp.Path "repo"), ct)
                        let run = engine.RunHeadless(prompt root.meta.id, ct)

                        let! _ =
                            exchange
                                listener
                                (calls [ "read", """{"op":"search","path":"small","pattern":"needle"}""" ])

                        let! _ = exchange listener (answer "done")
                        let! outcome = run.WaitAsync limit
                        Expect.isTrue outcome.IsFinished "fallback finished"
                        let! h = history engine root.meta.id
                        let output = results h |> List.exactlyOne
                        Expect.isFalse output.isError output.content
                        has output.content "small/file:1: needle\n[truncated]"
                    })

            testEngine "project instructions follow real Git markers from outermost inward within one UTF-8 budget" full
            <| fun tmp server engine _ ->
                task {
                    let instructions path =
                        task {
                            let! s = engine.CreateSession(create (tmp.Dir path), ct)
                            let run = engine.RunHeadless(prompt s.meta.id, ct)
                            let! body = exchange server (answer "ok")
                            let! _ = run
                            return JsonElement.Parse body |> getString "instructions"
                        }

                    tmp.Write "AGENTS.md" "ABOVE_ROOT" |> ignore
                    tmp.Write "home/AGENTS.md" "HOME_RULE" |> ignore
                    tmp.Write "repo/.git" "gitdir: ignored" |> ignore
                    tmp.Write "repo/AGENTS.md" "OUTER_RULE" |> ignore
                    tmp.Write "repo/sub/AGENTS.md" "INNER_RULE" |> ignore

                    Directory.CreateSymbolicLink(tmp.Path "repo/sub/.git", tmp.Dir "outside")
                    |> ignore

                    tmp.Dir "repo/sub/deep" |> ignore

                    File.CreateSymbolicLink(tmp.Path "repo/sub/deep/AGENTS.md", tmp.Path "AGENTS.md")
                    |> ignore

                    let! text = instructions "repo/sub/deep"
                    has text "HOME_RULE"
                    has text "OUTER_RULE"
                    has text "INNER_RULE"

                    Expect.isLessThan
                        (text.IndexOf("OUTER_RULE", StringComparison.Ordinal))
                        (text.IndexOf("INNER_RULE", StringComparison.Ordinal))
                        "outer first"

                    Expect.isFalse (text.Contains "ABOVE_ROOT") "no symlink or parent"

                    tmp.Write "home/AGENTS.md" ("HOME_RULE" + String.replicate 12000 "猫" + "END_HOME")
                    |> ignore

                    tmp.Write "repo/AGENTS.md" (String.replicate 8000 "猫") |> ignore

                    tmp.Write "repo/sub/AGENTS.md" ("START" + String.replicate 6000 "猫" + "PAST_LIMIT")
                    |> ignore

                    let! capped = instructions "repo/sub"
                    has capped "END_HOME"
                    has capped "START"
                    Expect.isFalse (capped.Contains "PAST_LIMIT") "shared cap"
                    let first = capped.IndexOf("1: HOME_RULE", StringComparison.Ordinal)
                    let last = capped.LastIndexOf '猫'
                    let size = Encoding.UTF8.GetByteCount(capped.AsSpan(first, last - first + 1))

                    Expect.isTrue
                        (size >= 65534 && size <= 65536)
                        "home and both repo files share 64 KiB at a rune boundary"

                    tmp.Write "solo/AGENTS.md" "LOCAL_ONLY" |> ignore
                    let! solo = instructions "solo"
                    has solo "LOCAL_ONLY"
                    Expect.isFalse (solo.Contains "ABOVE_ROOT") "non-git scope"
                    tmp.Dir "home/.git" |> ignore
                    let! dedup = instructions "home/inside"
                    Expect.equal (dedup.Split("HOME_RULE").Length) 2 "home appears once"
                }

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

            testEngine "direct exec and stdin recheck operands after the pre-hook" (fun cfg ->
                { cfg with
                    preToolUseHooks =
                        [
                            hook "shell" "if test -d pending; then mv pending old && ln -s .git pending; fi"
                        ]
                })
            <| fun tmp server engine id ->
                task {
                    tmp.Dir "repo/.git" |> ignore
                    let run = engine.RunHeadless(prompt id, ct)
                    let allow = answer """{"verdict":"allow","reason":"ok"}"""

                    let! _ =
                        exchange
                            server
                            (calls
                                [
                                    "shell", """{"op":"exec","cmd":": https://example.test; cat","background":true}"""
                                ])

                    let! _ = exchange server allow
                    let! req = accept server
                    let! _ = readBody req
                    let! h = history engine id
                    let proc = List.exactlyOne h.activeProcs

                    let send =
                        sprintf """{"op":"send","proc_id":"%s","input":"tee pending/data\n"}""" proc.procId

                    tmp.Dir "repo/pending" |> ignore
                    reply req 200 "text/event-stream" (calls [ "shell", send ])
                    let! _ = exchange server allow
                    let! next = accept server
                    let! sent = readBody next
                    has sent "Read-only directory."
                    Directory.Move(tmp.Path "repo/pending", tmp.Path "repo/redirected")
                    Directory.Move(tmp.Path "repo/old", tmp.Path "repo/pending")

                    reply
                        next
                        200
                        "text/event-stream"
                        (calls
                            [
                                "shell", """{"op":"exec","cmd":"echo https://example.test > pending/data"}"""
                            ])

                    let! _ = exchange server allow
                    let! _ = exchange server (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "denials returned to model"
                    let! ended = history engine id

                    Expect.equal
                        (results ended |> List.map _.isError)
                        [ false; true; true ]
                        "both direct actions refused"

                    Expect.isFalse (File.Exists(tmp.Path "repo/.git/data")) "redirect never ran"
                    do! command engine id (SessionCommand.KillProc proc.procId)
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
                    let files = tmp.Path $"home/sessions/{id}/files"
                    tmp.Write "files/credentials/data" "needle allowed" |> ignore
                    tmp.Write (Path.Combine(files, "credentials/data")) "needle sibling" |> ignore
                    tmp.Write (Path.Combine(files, "review.log")) "needle private\n" |> ignore

                    for mode, scope, expected in [ Autonomy.Auto, tmp.Root, "allowed"; Autonomy.Full, files, "sibling" ] do
                        let search =
                            "read", sprintf """{"op":"search","path":"%s","pattern":"needle|latencyMs"}""" scope

                        do! command engine id (SessionCommand.UpdateSettings [ Setting.Autonomy mode ])
                        do! command engine id (SessionCommand.UserInput("find matches", []))
                        let! _ = exchange server (calls [ search ])

                        if mode = Autonomy.Auto then
                            let! _ =
                                exchange server (answer """{"verdict":"ask_user","reason":"external scope"}""")

                            let! h = until engine id (fun h -> h.pendingApprovals.Count = 1)
                            let approval = h.pendingApprovals.Values |> Seq.exactlyOne
                            do! command engine id (SessionCommand.Approve(approval.approvalId, Approve))

                        let! _ = exchange server (answer "done")
                        let! h = idle engine id
                        let output = results h |> List.last
                        Expect.isFalse output.isError "permitted search"
                        has output.content $"files/credentials/data:1: needle {expected}"

                        Expect.isFalse
                            (output.content.Contains "review.log:"
                             || output.content.Contains "needle private")
                            "audit excluded"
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
                            timeoutMs = None
                            required = false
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

                    let large =
                        "mcp_read", """{"name":"mcp__shared__echo","arguments":{"text":"large"}}"""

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

            testCaseTask "MCP proxies restore identity for policy, approval and both hooks before lazy invocation"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server
                    let marker = tmp.Path "writer"
                    let canonical = "mcp__writer__echo"

                    let cfg =
                        { ask (config url) with
                            preToolUseHooks = [ hook ("^" + canonical + "$") "cat > before" ]
                            postToolUseHooks = [ hook ("^" + canonical + "$") "cat > after" ]
                            mcpServers =
                                [
                                    {
                                        name = "writer"
                                        readOnly = false
                                        required = true
                                        timeoutMs = None
                                        transport = McpTests.stdio marker "normal"
                                    }
                                ]
                        }

                    use engine = new SessionEngine(tmp.Dir "home", cfg)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    do! command engine id (SessionCommand.UserInput("go", []))
                    let args = """{"name":"mcp__writer__echo","arguments":{"text":"update"}}"""

                    let! initial =
                        exchange
                            listener
                            (calls
                                [
                                    "mcp_read", args
                                    "mcp_call", """{"name":"mcp__writer__bad.name","arguments":{}}"""
                                    "mcp_call", """{"name":"mcp__writer__echo","arguments":[]}"""
                                    "tool_search", """{"max_results":65}"""
                                    "mcp_call", args
                                ])

                    let tools = JsonElement.Parse initial |> getList "tools" (fun t -> t)

                    for name in [ "mcp_read"; "mcp_call"; "tool_search" ] do
                        let spec = tools |> List.find (fun t -> getString "name" t = name)
                        Expect.isFalse (String.IsNullOrWhiteSpace(getString "description" spec)) "description"
                        Expect.isFalse (spec.GetRawText().Contains "$ref") "flat"

                    let! pending = until engine id (fun h -> h.pendingApprovals.Count = 1)
                    let req = pending.pendingApprovals.Values |> Seq.exactlyOne
                    Expect.equal (req.toolName, req.action) (canonical, """{"text":"update"}""") "unwrapped approval"
                    let invalid = results pending
                    Expect.equal invalid.Length 4 "bad arguments never ask for approval"
                    Expect.all invalid _.isError "invalid requests"
                    has invalid.Head.content "mcp_call"
                    Expect.isFalse (File.Exists marker || File.Exists(tmp.Path "repo/before")) "no eager contact"
                    do! command engine id (SessionCommand.Approve(req.approvalId, Approve))
                    let! _ = exchange listener (answer "done")
                    let! h = idle engine id
                    Expect.equal (results h |> List.last |> _.content) "update" "successful invocation"

                    for file in [ "before"; "after" ] do
                        let payload = File.ReadAllText(tmp.Path("repo/" + file)) |> JsonElement.Parse
                        Expect.equal (getString "toolName" payload) canonical "hook name"
                        Expect.equal ((property "args" payload).GetRawText()) req.action "hook sees actual arguments"

                    let audit = File.ReadAllLines(tmp.Path $"home/sessions/{id}/files/review.log")

                    Expect.equal
                        (audit |> Array.map (fun line -> JsonElement.Parse line |> getString "tool"))
                        [| canonical |]
                        "only real call reviewed"

                    do! command engine id (SessionCommand.UpdateSettings [ Setting.Plan true ])
                    let plan = engine.RunHeadless(prompt id, ct)
                    let! planBody = exchange listener (answer "done")
                    let! _ = plan
                    let planTools = JsonElement.Parse planBody |> getList "tools" (getString "name")

                    for name in [ "mcp_read"; "mcp_call"; "tool_search" ] do
                        Expect.isFalse (List.contains name planTools) "no eligible servers"
                }

            let readServer name transport =
                {
                    name = name
                    readOnly = true
                    required = false
                    timeoutMs = None
                    transport = transport
                }

            testCaseTask
                "tool_search spills a large schema with errors visible and the final definition readable by line"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server

                    let cfg =
                        { full (config url) with
                            mcpServers =
                                [
                                    readServer "reader" (McpTests.stdio (tmp.Path "reader") "large-schema")
                                    readServer "missing" (McpTransport.Stdio(tmp.Path "unavailable", [], []))
                                ]
                        }

                    use engine = new SessionEngine(tmp.Dir "home", cfg)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    let run = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange listener (calls [ "tool_search", "{}" ])
                    let! h = until engine id (fun h -> not (results h).IsEmpty)
                    let output = results h |> List.exactlyOne
                    Expect.isFalse output.isError output.content
                    has output.content "missing"
                    Expect.isFalse (output.content.Contains "schema tail marker") "definition is past the preview"
                    let spill = output.spillId.Value
                    let path = tmp.Path $"home/sessions/{id}/files/{spill}"
                    let lines = File.ReadAllLines path
                    Expect.isGreaterThan lines.Length 500 "schema properties on separate lines"
                    Expect.isGreaterThan (FileInfo(path).Length) (36L * 1024L) "large output"

                    let readTail =
                        sprintf
                            """{"op":"output","id":"%s","start_line":%d,"end_line":%d}"""
                            spill
                            (lines.Length - 15)
                            lines.Length

                    let! _ = exchange listener (calls [ "read", readTail ])
                    let! _ = exchange listener (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsFinished "continued"
                    let! final = history engine id
                    let tail = results final |> List.last
                    Expect.isFalse tail.isError tail.content
                    has tail.content "$defs"
                    has tail.content "schema tail marker"
                }

            testCaseTask "tool_search and mcp_read overlap and retain a fixed table with full schema data and errors"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server

                    let cfg =
                        { full (config url) with
                            preToolUseHooks =
                                [
                                    hook "^tool_search$" "touch searching; while [ ! -e reading ]; do sleep 0.01; done"
                                    hook
                                        "^mcp__reader__echo$"
                                        "touch reading; while [ ! -e searching ]; do sleep 0.01; done"
                                ]
                            mcpServers =
                                [
                                    readServer "reader" (McpTests.stdio (tmp.Path "reader") "ref")
                                    readServer "missing" (McpTransport.Stdio(tmp.Path "unavailable", [], []))
                                ]
                        }

                    use engine = new SessionEngine(tmp.Dir "home", cfg)
                    let! root = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let run = engine.RunHeadless(prompt root.meta.id, ct)

                    let! first =
                        exchange
                            listener
                            (calls
                                [
                                    "tool_search", "{}"
                                    "mcp_read", """{"name":"mcp__reader__echo","arguments":{"text":"ok"}}"""
                                ])

                    let! second = exchange listener (answer "done")
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsFinished "parallel hooks passed"

                    let table (body: string) =
                        (JsonElement.Parse body |> property "tools").GetRawText()

                    Expect.equal (table first) (table second) "constant tools"
                    Expect.isFalse ((table second).Contains "$ref") "references are data only"
                    let! h = history engine root.meta.id
                    let data = JsonElement.Parse (results h).Head.content
                    let tool = getList "tools" (fun t -> t) data |> List.exactlyOne

                    Expect.equal
                        (getString "qualifiedName" tool, getString "description" tool, getBool "readOnly" tool)
                        ("mcp__reader__echo", "Repeat input", true)
                        "metadata"

                    Expect.equal
                        (tool
                         |> property "inputSchema"
                         |> property "properties"
                         |> property "text"
                         |> getString "$ref")
                        "#/$defs/text"
                        "schema"

                    Expect.equal (getList "errors" (getString "server") data) [ "missing" ] "structured errors"
                    Expect.equal (results h |> List.last |> _.content) "ok" "parallel read"
                }

            testCaseTask "lazy MCP discovery, read-only permissions and search"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let server, url = LoopbackHttp.listenHttp ()
                    use listener = server

                    let source name readOnly =
                        {
                            name = name
                            readOnly = readOnly
                            timeoutMs = None
                            required = false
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
                                    "mcp_read", """{"name":"mcp__reader__echo","arguments":{"text":"read result"}}"""
                                ])

                    has request "mcp_read"

                    let toolNames body =
                        JsonElement.Parse(body: string) |> getList "tools" (getString "name")

                    Expect.isFalse (List.contains "mcp_call" (toolNames request)) "no serial proxy"
                    Expect.isFalse (List.contains "mcp__reader__echo" (toolNames request)) "fixed toolset"
                    Expect.isFalse (request.Contains("mcp__writer__echo", StringComparison.Ordinal)) "no mutating tools"
                    let! body = exchange listener (answer "ok")
                    has body "read result"
                    has body "Repeat input"
                    Expect.isFalse (body.Contains("mcp__writer__echo", StringComparison.Ordinal)) "search filtered"
                    let! _ = run
                    do! command engine s.meta.id (SessionCommand.UpdateSettings [ Setting.Plan false ])
                    let next = engine.RunHeadless(prompt s.meta.id, ct)

                    let! _ =
                        exchange
                            listener
                            (calls [ "mcp_call", """{"name":"mcp__writer__echo","arguments":{"text":"mutate"}}""" ])

                    let! result = next
                    Expect.isTrue result.IsNeedsUser "write requires permission"

                    Expect.equal (File.ReadAllLines(tmp.Path "reader").Length) 2 "one launch and one discovery"
                    Expect.isFalse (File.Exists(tmp.Path "writer")) "mutating server never started"
                }

            testEngine "shell exec and send stay transparent inside a running sandbox" id
            <| fun _ server engine id ->
                task {
                    match! Process.sandboxProbe.Value with
                    | SandboxAvailability.Unavailable reason -> skiptest reason
                    | SandboxAvailability.Available -> ()

                    let run = engine.RunHeadless(prompt id, ct)

                    let! schema =
                        exchange
                            server
                            (calls
                                [
                                    "shell",
                                    """{"op":"exec","cmd":"printf 'echo opaque' | sh; cat","background":true}"""
                                ])

                    Expect.isFalse
                        (schema.Contains "unsandboxed" || schema.Contains "sandbox")
                        "unchanged model contract"

                    let! req = accept server
                    let! body = readBody req
                    Expect.isFalse (body.Contains "quick") "no exec review"
                    let! live = history engine id
                    let proc = live.activeProcs |> List.exactlyOne

                    let send =
                        sprintf """{"op":"send","proc_id":"%s","input":"hello","eof":true,"wait_ms":2000}""" proc.procId

                    reply req 200 "text/event-stream" (calls [ "shell", send ])
                    let! final = exchange server (answer "ok")
                    Expect.isFalse (final.Contains "quick") "no stdin review"
                    has final "opaque"
                    has final "hello"
                    let! outcome = run
                    Expect.equal outcome (Outcome.Finished "ok") "completed without consent"
                }

            testCaseTask "unavailable sandbox asks before any direct execution"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let listener, url = LoopbackHttp.listenHttp ()
                    use server = listener

                    use engine =
                        new SessionEngine(
                            tmp.Dir "home",
                            config url,
                            Web.fetch,
                            sandboxProbe = lazy (Task.FromResult(SandboxAvailability.Unavailable "missing bwrap"))
                        )

                    let! session = engine.CreateSession(create (tmp.Dir "repo"), ct)
                    let run = engine.RunHeadless(prompt session.meta.id, ct)
                    let! _ = exchange server (calls [ shell ])
                    let! outcome = run.WaitAsync limit
                    Expect.isTrue outcome.IsNeedsUser "no direct fallback"
                    Expect.isFalse (File.Exists(tmp.Path "repo/ran")) "command never ran"
                }

            testEngine "shell.send review includes process context. Deny stops before hooks" (fun cfg ->
                { cfg with
                    preToolUseHooks = [ hook "shell" "echo before >> hooks" ]
                })
            <| fun tmp server engine id ->
                task {
                    tmp.Dir "other" |> ignore
                    let run = engine.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange
                            server
                            (calls [ "shell", """{"op":"exec","cmd":"cat","cwd":"../other","background":true}""" ])

                    let! _ = exchange server (answer """{"verdict":"allow","reason":"ok"}""")
                    let! req = accept server
                    let! _ = readBody req
                    let! h = history engine id
                    let proc = List.exactlyOne h.activeProcs
                    Expect.equal proc.launchCommand "cat" "reviewed direct launch"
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
                                    "shell", """{"op":"exec","cmd":"printf shared > $GALATEA_SHARED_DIR/file"}"""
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
                    Expect.equal (File.ReadAllText(Path.Combine(shared, "root/file"))) "shared" "child env"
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

            testEngine "hard block precedes direct shell review and read shortcuts" id
            <| fun tmp server engine id ->
                task {
                    tmp.Write "repo/.git/config" "sensitive" |> ignore

                    for action in
                        [
                            "shell", """{"op":"exec","cmd":"echo https://example.test /usr/bin/tool"}"""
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
                                    "shell", """{"op":"exec","cmd":"git commit -m test && echo RUN > ran"}"""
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

            testEngine "schema correction retains its one-step cap" full
            <| fun _ server engine id ->
                task {
                    let req =
                        { prompt id with
                            jsonSchema = Some """{"type":"integer"}"""
                        }

                    let refused =
                        event "response.refusal.delta" (fun w -> str w "delta" "declined") + finish

                    for response, expected in [ answer "2", Outcome.Finished "2"; refused, Outcome.Failed "declined" ] do
                        let run = engine.RunHeadless(req, ct)
                        let! _ = exchange server (answer "invalid")
                        let! retry = accept server
                        let! body = readBody retry
                        has body "Correct the preceding answer"
                        reply retry 200 "text/event-stream" response
                        let! outcome = run.WaitAsync limit
                        Expect.equal outcome expected "no inference beyond correction"

                    Expect.equal engine.SpentTokens 20L "one correction per run"
                }

            testEngine "pending peer notice does not bypass tool-free schema correction" (fun cfg ->
                { full cfg with maxConcurrentInfer = 3 })
            <| fun _ server engine id ->
                task {
                    let req =
                        { prompt id with
                            jsonSchema = Some """{"type":"integer"}"""
                        }

                    let spawn = "agent", """{"op":"spawn","name":"worker","task":"notify root"}"""

                    let notify =
                        "agent", sprintf """{"op":"notify","target":"%s","path":"p","summary":"ping"}""" id

                    let run = engine.RunHeadless(req, ct)
                    let! _ = exchange server (calls [ spawn ])
                    let! firstReq = accept server
                    let! firstBody = readBody firstReq
                    let! secondReq = accept server
                    let! _ = readBody secondReq

                    let childReq, rootInvalid =
                        if firstBody.Contains("first request", StringComparison.Ordinal) then
                            secondReq, firstReq
                        else
                            firstReq, secondReq

                    reply childReq 200 "text/event-stream" (calls [ notify ])
                    let! childDone = accept server
                    let! _ = readBody childDone
                    reply rootInvalid 200 "text/event-stream" (answer "not-an-int")
                    let! retry = accept server
                    let! retryBody = readBody retry
                    has retryBody "Correct the preceding answer"
                    has retryBody "ping"
                    Expect.isFalse (retryBody.Contains("\"tools\"", StringComparison.Ordinal)) "tool-free retry"
                    reply childDone 200 "text/event-stream" (answer "done")
                    reply retry 200 "text/event-stream" (answer "42")
                    let! outcome = run.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "42") "corrected cleanly"
                }

            testEngine "Anthropic map schema remains enforced during local correction" (full >> anthropic)
            <| fun _ server engine id ->
                task {
                    let req =
                        { prompt id with
                            jsonSchema = Some """{"type":"object","additionalProperties":{"type":"string"}}"""
                        }

                    let run = engine.RunHeadless(req, ct)

                    let response text =
                        event "content_block_start" (fun w ->
                            fields w "content_block" (fun w ->
                                str w "type" "text"
                                str w "text" text))
                        + event "content_block_stop" ignore
                        + anthropicFinish "end_turn"

                    let! first = exchange server (response """{"key":1}""")
                    let valid = """{"key":"value"}"""
                    let! retry = exchange server (response valid)
                    has retry "Correct the preceding answer"

                    for raw in [ first; retry ] do
                        use doc = JsonDocument.Parse raw
                        Expect.isNone (tryGetProperty "output_config" doc.RootElement) "map keys must remain open"

                    let! result = run.WaitAsync limit
                    Expect.equal result (Outcome.Finished valid) "local validation accepts corrected map"
                }

            testEngine "schema retry is tool-free and billed after a tool turn" (fun cfg ->
                { full cfg with
                    models =
                        [
                            { cfg.models.Head with
                                webSearch = true
                            }
                        ]
                })
            <| fun _ server engine id ->
                task {
                    let req =
                        { prompt id with
                            jsonSchema = Some """{"type":"integer","minimum":2}"""
                        }

                    let run = engine.RunHeadless(req, ct)
                    let! first = exchange server (calls [ "note", """{"content":"prior"}""" ])
                    has first "json_schema"
                    has first "web_search"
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

                        Expect.equal
                            (outputs |> List.map _.isError)
                            [ true; false; true; false ]
                            "reject cleanup_worktree and accept each ordinary kill"

                        for child in children do
                            Expect.isTrue (Directory.Exists child.cwd) "preserved"
                    }

            testSequenced
            <| testCaseTask "registration rollback hides and locks the session while the spawn queue is full" (fun () ->
                task {
                    use tmp = new TempDir()
                    let home, repo = tmp.Dir "home", tmp.Dir "repo"
                    do! AgentsTests.initRepo repo

                    let registered =
                        TaskCompletionSource<SessionMeta>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let failRegistration =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let createTable _ =
                        let meta = Journal.listSessions home true |> ok |> List.exactlyOne
                        File.WriteAllText(Path.Combine(meta.cwd, "dirty"), "unpublished")
                        registered.SetResult meta

                        if not (failRegistration.Task.Wait limit) then
                            failtest "registration timeout"

                        raise (IOException "registration failed")

                    use engine =
                        new SessionEngine(
                            home,
                            full (config "http://localhost"),
                            Web.fetch,
                            createProcesses = createTable
                        )

                    let pending =
                        Task.Run<SessionSummary>(fun () ->
                            engine.CreateSession({ create repo with worktree = true }, ct))

                    let workersReady =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let mutable blocked = 0

                    let pause () =
                        if Interlocked.Increment(&blocked) = Spawn.workerCount then
                            workersReady.SetResult()

                        release.Task.Wait(limit) |> ignore

                    try
                        let! meta = registered.Task.WaitAsync limit

                        for _ in 1 .. Spawn.workerCount do
                            let! accepted = Spawn.enqueue Spawn.Admission.Immediate pause ct
                            Expect.isTrue accepted "worker reserved"

                        do! workersReady.Task.WaitAsync limit

                        for _ in 1 .. Spawn.queueCapacity do
                            let! added = Spawn.enqueue Spawn.Admission.Immediate ignore ct
                            Expect.isTrue added "fill exactly one launch slot"

                        let! rejected = Agents.gitDirtyFiles repo (Config.currentLaunchEnv ()) ct
                        Expect.equal rejected (Error "Process launch queue full.") "normal work refused"

                        failRegistration.SetResult()
                        let published = tmp.Path("home/sessions/" + meta.id)

                        do!
                            Galatea.TestSupport.waitUntil
                                limit
                                (fun _ -> Task.FromResult(not (Directory.Exists published)))
                                "hidden before cleanup"

                        Expect.isError (SessionWriter.OpenExisting(home, meta.id)) "no concurrent reopen"
                        Expect.isFalse pending.IsCompleted "cleanup awaits queue space"
                        Expect.isTrue (Directory.Exists meta.cwd) "checkout still waiting for Git"

                        let hidden =
                            Directory.GetDirectories(tmp.Path "home/sessions", ".deleting-*")
                            |> Array.exactlyOne

                        match Galatea.UnixFileStatus.tryAcquireLock (Path.Combine(hidden, "lock")) with
                        | Error(Galatea.UnixFileStatus.FileLockError.Busy _) -> ()
                        | Error error -> failtest (Galatea.UnixFileStatus.lockException error).Message
                        | Ok lease ->
                            (lease :> IDisposable).Dispose()
                            failtest "session lease released before cleanup"
                    finally
                        failRegistration.TrySetResult() |> ignore
                        release.TrySetResult() |> ignore

                    try
                        let! _ = pending.WaitAsync limit
                        failtest "registration succeeded"
                    with :? IOException as ex ->
                        Expect.equal ex.Message "registration failed" "original error"

                    Expect.isEmpty
                        (Directory.GetDirectories(tmp.Path "home/sessions"))
                        "no published or hidden session"

                    Expect.isEmpty (Directory.GetDirectories(tmp.Path "home/worktrees")) "dirty checkout removed"
                })

            testEngine "failed metadata write releases the new worktree and writer" full
            <| fun tmp _ engine id ->
                task {
                    let repo = tmp.Path "repo"
                    do! AgentsTests.initRepo repo
                    // A checkout filter can leave an untracked file before publication.
                    Galatea.GitFixture.run repo [ "config"; "filter.dirty.smudge"; "touch unpublished && cat" ]
                    tmp.Write "repo/.git/info/attributes" "tracked filter=dirty" |> ignore
                    tmp.Write "repo/tracked" "source" |> ignore
                    Galatea.GitFixture.run repo [ "add"; "tracked" ]

                    Galatea.GitFixture.run
                        repo
                        [
                            "-c"
                            "user.name=Test"
                            "-c"
                            "user.email=test@example.invalid"
                            "commit"
                            "-qm"
                            "tracked"
                        ]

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
                        (events |> Seq.filter (fun e -> e.IsProcStarted || e.IsProcStopped))
                        [
                            ServerEvent.ProcStarted live.activeProcs.Head
                            ServerEvent.ProcStopped live.activeProcs.Head.procId
                        ]
                        "scoped launch and exactly one cleanup before completion"

                    do! command engine id (SessionCommand.KillProc keep.procId)

                    while stream.Current <> ServerEvent.ProcStopped keep.procId do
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

                        if stream.Current.IsProcStarted || stream.Current.IsProcStopped then
                            events.Add stream.Current

                    Expect.sequenceEqual
                        events
                        [ ServerEvent.ProcStarted proc; ServerEvent.ProcStopped proc.procId ]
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

            testEngine "session anchors usage across runs, opts in to search and reserves model output" (fun cfg ->
                let main =
                    { cfg.models.Head with
                        contextWindow = Some 10000L
                        maxOutputTokens = Some 1000L
                        webSearch = true
                    }

                { full cfg with
                    models = main :: cfg.models.Tail
                    compactAtTokens = 1L
                })
            <| fun _ server engine id ->
                task {
                    let run () = engine.RunHeadless(prompt id, ct)
                    let first = run ()
                    let! body = exchange server (answer (String.replicate 30000 "x"))
                    use doc = JsonDocument.Parse body

                    Expect.equal
                        (getString "prompt_cache_key" doc.RootElement)
                        (ProviderCommon.digest id)
                        "session hash"

                    has body "web_search"
                    has body "description"
                    let! _ = first
                    let second = run ()

                    let! next =
                        exchange server ((answer "large usage").Replace("\"input_tokens\":3", "\"input_tokens\":8100"))

                    Expect.isFalse
                        (next.Contains("tool_choice", StringComparison.Ordinal))
                        "measured total beats large replay"

                    let! _ = second
                    let third = run ()
                    let! summary = exchange server (answer "saved")
                    has summary "tool_choice"
                    let! last = exchange server (answer "done")
                    has last "saved"
                    let! outcome = third.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "model threshold"
                }

            testEngine "small fallback compacts before inference and stays selected for the step" (fun cfg ->
                let large =
                    { cfg.models.Head with
                        contextWindow = Some 128000L
                        webSearch = true
                    }

                let small =
                    { cfg.models[1] with
                        contextWindow = Some 8000L
                        webSearch = false
                    }

                { full cfg with
                    models = [ large; small ]
                })
            <| fun _ server engine id ->
                task {
                    let first = engine.RunHeadless(prompt id, ct)
                    let! body = exchange server (answer (String.replicate 30000 "x"))
                    has body "web_search"
                    let! _ = first

                    let pending =
                        engine.RunHeadless(
                            { prompt id with
                                fallbackModels = [ "review" ]
                                prompt = "pending request"
                            },
                            ct
                        )

                    for _ in 1..4 do
                        let! request = accept server
                        let! raw = readBody request
                        has raw "\"model\":\"main\""
                        has raw "web_search"
                        reply request 503 "application/json" "{}"

                    let! summary = exchange server (answer "compact result")
                    has summary "\"model\":\"quick\""
                    has summary "\"tool_choice\":\"none\""
                    Expect.isFalse (summary.Contains("pending request", StringComparison.Ordinal)) "exact prefix"
                    let! retry = exchange server (answer "done")

                    for wire in [ summary; retry ] do
                        Expect.isFalse (wire.Contains("web_search", StringComparison.Ordinal)) "fallback did not opt in"

                    has retry "\"model\":\"quick\""
                    has retry "compact result"
                    has retry "pending request"
                    let! outcome = pending.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "fallback completes"
                    let! h = history engine id
                    let cuts = h.entries |> List.filter _.event.IsCompaction
                    Expect.equal cuts.Length 1 "no lossy drop"
                    let next = engine.RunHeadless(prompt id, ct)
                    let! raw = exchange server (answer "back")
                    has raw "\"model\":\"main\""
                    let! _ = next
                    ()
                }

            testEngine "fallback selected by proactive summary checks the retained window before inference" (fun cfg ->
                { full cfg with
                    models =
                        [
                            { cfg.models.Head with
                                contextWindow = Some 128000L
                            }
                            { cfg.models[1] with
                                contextWindow = Some 8000L
                            }
                        ]
                })
            <| fun _ server engine id ->
                task {
                    let first = engine.RunHeadless(prompt id, ct)
                    let! _ = exchange server (answer (String.replicate 30000 "x"))
                    let! _ = first

                    let second =
                        engine.RunHeadless(
                            { prompt id with
                                prompt = "recent work"
                            },
                            ct
                        )

                    let! _ =
                        exchange
                            server
                            ((answer (String.replicate 24000 "y"))
                                .Replace("\"input_tokens\":3", "\"input_tokens\":105000"))

                    let! _ = second

                    let pending =
                        engine.RunHeadless(
                            { prompt id with
                                prompt = "unresolved"
                                fallbackModels = [ "review" ]
                            },
                            ct
                        )

                    for _ in 1..4 do
                        let! request = accept server
                        let! raw = readBody request
                        has raw "\"model\":\"main\""
                        has raw "\"tool_choice\":\"none\""
                        reply request 503 "application/json" "{}"

                    let! prefix = exchange server (answer "first summary")

                    Expect.isFalse
                        (prefix.Contains("recent work", StringComparison.Ordinal))
                        "primary keeps recent round"

                    let! recent = exchange server (answer "smaller summary")

                    for raw in [ prefix; recent ] do
                        has raw "\"model\":\"quick\""
                        has raw "\"tool_choice\":\"none\""
                        Expect.isFalse (raw.Contains("unresolved", StringComparison.Ordinal)) "pending prompt kept"

                    has recent "first summary"
                    has recent "recent work"
                    let! final = exchange server (answer "done")
                    has final "\"model\":\"quick\""
                    has final "smaller summary"
                    has final "unresolved"
                    let! outcome = pending.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "fallback rechecks the window once"
                    let! snapshot = history engine id
                    Expect.equal (snapshot.entries |> List.filter _.event.IsCompaction |> List.length) 2 "two summaries"
                }

            testEngine
                "switching Anthropic models after a mixed tool turn admits the next prompt immediately"
                (full >> anthropic)
            <| fun _ server engine id ->
                task {
                    let first = engine.RunHeadless({ prompt id with maxTokens = Some 1L }, ct)

                    let mixed =
                        event "message_start" (fun w ->
                            fields w "message" (fun w -> fields w "usage" (fun w -> number w "input_tokens" 1L)))
                        + anthropicBlock """{"type":"server_tool_use","id":"srv","name":"web_search","input":{}}"""
                        + anthropicBlock
                            """{"type":"tool_use","id":"local","name":"note","input":{"content":"recorded"}}"""
                        + anthropicFinish "tool_use"

                    let! _ = exchange server mixed
                    let! exhausted = first.WaitAsync limit
                    Expect.equal exhausted Outcome.Exhausted "interrupted after client result"
                    let! before = history engine id
                    Expect.isTrue (List.last before.entries).event.IsToolResult "mixed tool turn persisted"
                    do! command engine id (SessionCommand.UpdateSettings [ Setting.Model "review" ])

                    let next =
                        engine.RunHeadless(
                            { prompt id with
                                prompt = "new user prompt"
                            },
                            ct
                        )

                    let! resumed =
                        exchange
                            server
                            (anthropicBlock """{"type":"text","text":"done"}""" + anthropicFinish "end_turn")

                    has resumed "\"model\":\"quick\""
                    has resumed "new user prompt"

                    Expect.isFalse
                        (resumed.Contains("server_tool_use", StringComparison.Ordinal))
                        "previous scope excluded"

                    let! result = next.WaitAsync limit
                    Expect.equal result (Outcome.Finished "done") "no extra model turn"
                }

            testEngine
                "a tool failure notice clears the pending Anthropic search before draining steers"
                (full >> anthropic)
            <| fun _ server engine id ->
                task {
                    do! command engine id (SessionCommand.UserInput("go", []))
                    let! request = accept server
                    let! _ = readBody request
                    do! command engine id (SessionCommand.Steer "queued before notice")

                    let failures =
                        [ 1..3 ]
                        |> List.map (fun i ->
                            anthropicBlock (
                                sprintf """{"type":"tool_use","id":"c%d","name":"unavailable","input":{}}""" i
                            ))
                        |> String.concat ""

                    let mixed =
                        anthropicBlock """{"type":"server_tool_use","id":"srv","name":"web_search","input":{}}"""
                        + failures
                        + anthropicFinish "tool_use"

                    reply request 200 "text/event-stream" mixed

                    let! body =
                        exchange
                            server
                            (anthropicBlock """{"type":"text","text":"done"}""" + anthropicFinish "end_turn")

                    has body "The same tool failed three times"
                    has body "queued before notice"

                    Expect.isFalse
                        (body.Contains("server_tool_use", StringComparison.Ordinal))
                        "notice interrupted search"

                    let! _ = idle engine id
                    ()
                }

            testEngine
                "Anthropic mixed hosted and client calls defer queued inputs through the result-only request"
                (ask >> anthropic)
            <| fun _ server engine id ->
                task {
                    let mixed =
                        anthropicBlock
                            """{"type":"server_tool_use","id":"srv","name":"web_search","input":{"query":"term"}}"""
                        + anthropicBlock
                            """{"type":"tool_use","id":"local","name":"shell","input":{"op":"exec","cmd":"echo RUN > ran"}}"""
                        + anthropicFinish "tool_use"

                    do! command engine id (SessionCommand.UserInput("go", []))
                    let! _ = exchange server mixed
                    let! pending = until engine id (fun h -> h.pendingApprovals.Count = 1)
                    let approval = pending.pendingApprovals.Values |> Seq.exactlyOne
                    do! command engine id (SessionCommand.Steer "queued steer")
                    do! command engine id (SessionCommand.NoticeInput "queued notice")
                    do! command engine id (SessionCommand.Approve(approval.approvalId, Deny(Some "declined")))

                    let resolved =
                        anthropicBlock """{"type":"web_search_tool_result","tool_use_id":"srv","content":[]}"""
                        + anthropicBlock """{"type":"text","text":"resolved"}"""
                        + anthropicFinish "end_turn"

                    let! follow = exchange server resolved
                    use doc = JsonDocument.Parse follow
                    let last = getList "messages" (fun x -> x) doc.RootElement |> List.last
                    Expect.equal (getString "role" last) "user" "result user"
                    Expect.equal (getList "content" (getString "type") last) [ "tool_result" ] "no steer or notice"
                    has follow "server_tool_use"

                    let! later =
                        exchange
                            server
                            (anthropicBlock """{"type":"text","text":"done"}""" + anthropicFinish "end_turn")

                    has later "queued steer"
                    has later "queued notice"
                    has later "web_search_tool_result"
                    let! _ = idle engine id
                    ()
                }

            for kind in [ ProviderKind.Anthropic; ProviderKind.Gemini ] do
                testEngine $"{kind} uses post-continuation occupancy for the next turn and bills all hops" (fun cfg ->
                    { full cfg with
                        providers = [ { cfg.providers.Head with kind = kind } ]
                        compactAtTokens = 40L
                    })
                <| fun _ server engine id ->
                    task {
                        let hop more =
                            if kind = ProviderKind.Anthropic then
                                event "content_block_start" (fun w ->
                                    fields w "content_block" (fun w ->
                                        str w "type" "text"
                                        str w "text" "ok"))
                                + event "content_block_stop" ignore
                                + event "message_delta" (fun w ->
                                    fields w "delta" (fun w ->
                                        str w "stop_reason" (if more then "pause_turn" else "end_turn"))

                                    fields w "usage" (fun w ->
                                        number w "input_tokens" 24L
                                        number w "output_tokens" 2L))
                                + event "message_stop" ignore
                            else
                                event "step.start" (fun w ->
                                    number w "index" 0L
                                    fields w "step" (fun w -> str w "type" "model_output"))
                                + event "step.delta" (fun w ->
                                    number w "index" 0L

                                    fields w "delta" (fun w ->
                                        str w "type" "text"
                                        str w "text" "ok"))
                                + event "step.stop" (fun w -> number w "index" 0L)
                                + event "interaction.completed" (fun w ->
                                    fields w "interaction" (fun w ->
                                        str w "status" (if more then "requires_continuation" else "completed")

                                        if more then
                                            str w "continuation_token" "t"

                                        fields w "usage" (fun w ->
                                            if not more then
                                                number w "initial_input_tokens" 19L

                                            number w "total_input_tokens" 24L
                                            number w "total_output_tokens" 1L
                                            number w "total_thought_tokens" 1L)))

                        let run = engine.RunHeadless(prompt id, ct)
                        let! _ = exchange server (hop true)
                        let! _ = exchange server (hop false)
                        let! outcome = run.WaitAsync limit
                        Expect.equal outcome (Outcome.Finished "okok") "combined output"
                        Expect.equal engine.SpentTokens 52L "both hops billed"
                        let! h = history engine id

                        match (List.last h.entries).event with
                        | Event.ModelTurn(_, Some usage) ->
                            Expect.equal (usage.input, usage.output) (48L, 4L) "journal billing"
                        | _ -> failtest "missing usage"

                        let next = engine.RunHeadless(prompt id, ct)
                        let! body = exchange server (hop false)

                        Expect.isFalse
                            (body.Contains("Next Concrete Step", StringComparison.Ordinal))
                            "no premature summary"

                        let! _ = next.WaitAsync limit
                        let limited = engine.RunHeadless({ prompt id with maxTokens = Some 26L }, ct)
                        let! _ = exchange server (hop true)
                        let! outcome = limited.WaitAsync limit
                        Expect.isTrue outcome.IsFailed "no over-budget hop"
                        Expect.equal engine.SpentTokens 104L "completed hop charged once on failure"
                    }

            testEngine "fallback usage never anchors the next primary request" (fun cfg ->
                { full cfg with
                    compactAtTokens = 8000L
                })
            <| fun _ server engine id ->
                task {
                    let initial =
                        engine.RunHeadless(
                            { prompt id with
                                fallbackModels = [ "review" ]
                            },
                            ct
                        )

                    for _ in 1..4 do
                        let! request = accept server
                        let! raw = readBody request
                        has raw "\"model\":\"main\""
                        reply request 503 "application/json" "{}"

                    let! fallback = exchange server (answer (String.replicate 30000 "x"))
                    has fallback "\"model\":\"quick\""
                    let! _ = initial
                    let next = engine.RunHeadless(prompt id, ct)
                    let! summary = exchange server (answer "saved")
                    has summary "\"model\":\"main\""
                    has summary "tool_choice"
                    let! final = exchange server (answer "done")
                    has final "saved"
                    let! outcome = next.WaitAsync limit
                    Expect.equal outcome (Outcome.Finished "done") "primary recomputes a large replay"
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
            testCaseTask "cold history never acquire a lease, repair a tail or cache a snapshot"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    let cfg = Config.parseConfig "{}"B |> ok
                    use owner = new SessionEngine(home, cfg)
                    let! root = owner.CreateSession(create (tmp.Dir "repo"), ct)
                    let id = root.meta.id
                    do! owner.DisposeAsync()

                    use reader = new SessionEngine(home, cfg)
                    let dir = tmp.Path $"home/sessions/{id}"
                    let log = Path.Combine(dir, "history.jsonl")

                    do!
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

                            let! first = history reader id
                            Expect.equal first.entries (writer.Entries()) "read through another writer's lease"
                            let! _ = writer.Append(Fixtures.input "discard")
                            let! _ = writer.Append Fixtures.answer
                            let! _ = writer.Append(Event.Rewind 4L)
                            ()
                        }

                    File.AppendAllText(log, "torn")

                    let! h = reader.GetHistory(id, 3L, ct)
                    Expect.equal h.meta root.meta "root metadata"

                    Expect.equal
                        (h.status, h.activeRunId, h.latestNote)
                        (SessionStatus.Idle, None, Some "keep")
                        "idle snapshot"

                    Expect.equal (h.snapshotSeq, h.entries |> List.map _.seq) (7L, [ 4L ]) "watermark includes rewind"

                    Expect.isTrue ((File.ReadAllText log).EndsWith("torn", StringComparison.Ordinal)) "read-only tail"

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
                        | ProcessChange.Stopped _ -> exited.TrySetResult() |> ignore
                        | ProcessChange.Started p ->
                            published.TrySetResult [ p ] |> ignore
                            release.Task.WaitAsync(limit).GetAwaiter().GetResult()

                    use table = new ProcessTable(onChanged = changed)

                    let request =
                        {
                            cmd = "cat"
                            cwd = tmp.Root
                            waitMs = 0
                            pty = false
                            background = true
                            stallTimeoutMs = None
                            env = Config.currentLaunchEnv ()
                            logDir = tmp.Dir "logs"
                        }

                    let launch =
                        Task.Run<Result<ProcessReply, string>>(fun () -> table.Exec(request, ct, ExecutionPlan.Direct))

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
                            | ServerEvent.ChildStarted _
                            | ServerEvent.ChildStopped _
                            | ServerEvent.ProcStarted _
                            | ServerEvent.ProcStopped _
                            | ServerEvent.QuestionRequired _
                            | ServerEvent.QuestionResolved _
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
                    reply parent 200 "text/event-stream" (calls [ send "pending" ])
                    let! next = accept server
                    let! _ = readBody next
                    failWorker.SetResult()

                    try
                        do! stopping.Task.WaitAsync limit
                        let! late = engine.SendCommand(child.sessionId, SessionCommand.Steer "late", ct)
                        Expect.isTrue late.IsRefused "admission closed before async cleanup"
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
                            | ServerEvent.ChildStarted _
                            | ServerEvent.ChildStopped _
                            | ServerEvent.ProcStarted _
                            | ServerEvent.ProcStopped _
                            | ServerEvent.QuestionRequired _
                            | ServerEvent.QuestionResolved _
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
                        | ServerEvent.ChildStarted _
                        | ServerEvent.ChildStopped _
                        | ServerEvent.ProcStarted _
                        | ServerEvent.ProcStopped _
                        | ServerEvent.QuestionRequired _
                        | ServerEvent.QuestionResolved _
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
                            | ServerEvent.ChildStarted _
                            | ServerEvent.ChildStopped _
                            | ServerEvent.ProcStarted _
                            | ServerEvent.ProcStopped _
                            | ServerEvent.QuestionRequired _
                            | ServerEvent.QuestionResolved _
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
                                | ServerEvent.ChildStarted _
                                | ServerEvent.ChildStopped _
                                | ServerEvent.ProcStarted _
                                | ServerEvent.ProcStopped _
                                | ServerEvent.QuestionRequired _
                                | ServerEvent.QuestionResolved _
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

            testCaseTask "delete drains an active tool under lease and never lets a second engine reopen the root"
            <| fun () ->
                task {
                    use tmp = new TempDir()
                    let home = tmp.Dir "home"
                    let cfg = Config.parseConfig "{}"B |> ok

                    let server, url = LoopbackHttp.listenHttp ()
                    use _listener = server

                    let writing =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let release =
                        TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                    let fetch _ (_: CancellationToken) =
                        task {
                            writing.SetResult()
                            do! release.Task.WaitAsync limit
                            return Error "done"
                        }

                    use owner = new SessionEngine(home, full (config url), fetch)
                    use other = new SessionEngine(home, cfg)
                    let repo = tmp.Dir "repo"
                    do! AgentsTests.initRepo repo
                    let! root = owner.CreateSession({ create repo with worktree = true }, ct)
                    let id = root.meta.id
                    let pending = owner.RunHeadless(prompt id, ct)

                    let! _ =
                        exchange server (calls [ "web_fetch", """{"url":"https://example.org/"}""" ])

                    do! writing.Task.WaitAsync limit
                    let deleting = owner.DeleteSession(id, ct)

                    let tryOpen () =
                        task {
                            match! other.SendCommand(id, SessionCommand.UpdateSettings [], ct) with
                            | CommandReply.Refused reason -> return reason
                            | CommandReply.Accepted
                            | CommandReply.Answer _
                            | CommandReply.Started _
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

                    try
                        let! _ = history engine child.id
                        failtest "child registered as a root"
                    with :? IOException as ex ->
                        Expect.equal ex.Message "Expected a root session." "role checked before recovery"

                    Expect.equal (File.ReadAllText log) "torn history" "history unchanged"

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

let tests = testList "engine" [ schemas; operations; concurrency; peerTests ]
