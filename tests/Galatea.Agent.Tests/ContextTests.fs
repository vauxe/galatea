module Galatea.Agent.ContextTests

open System
open System.Threading
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Agent

let private session = SessionId "s"

let private message id parent body : Message =
    {
        id = MessageId id
        session = session
        parent = parent |> Option.map MessageId
        at = DateTimeOffset.UnixEpoch
        body = body
    }

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private assistant input text =
    MessageBody.Assistant
        {
            model = "m"
            parts = [ Part.Text text ]
            calls = []
            reasoning = Some(String('r', 40_000))
            native = None
            usage =
                { Usage.zero with
                    input = input
                    output = 50_000L
                }
            stop = StopReason.Natural
        }

let private settings =
    {
        providerProfile = None
        instructions = None
        model = "m"
        effort = None
        profile = None
        rawPrompt = false
        workspace = Workspace.Dir("/work", WorkspaceAccess.ReadWrite)
        tools = Set.empty
        mode = PermissionMode.Ask
    }

let private historySession =
    {
        id = session
        lineage = SessionLineage.Root None
        title = None
        head = None
        settings = settings
        spent = Usage.zero
        budget = None
        activatedTools = Set.empty
        autoClose = false
        closed = false
        createdAt = DateTimeOffset.UnixEpoch
    }

let private auditEntries (messages: Message list) =
    messages
    |> List.choose (fun message ->
        match message.body with
        | MessageBody.Summary _ -> Some CacheAuditEntry.Summary
        | MessageBody.Assistant turn -> Some(CacheAuditEntry.Assistant(message.id, turn.model, turn.usage))
        | _ -> None)

let private tree messages =
    messages |> List.map (fun (m: Message) -> m.id, m) |> Map.ofList

let private ids path =
    path |> List.map (fun (m: Message) -> let (MessageId id) = m.id in id)

let private propertyConfig =
    Config.QuickThrowOnFailure.WithMaxTest(200).WithEndSize(40).WithQuietOnSuccess(true)

let private result id body =
    MessageBody.Result(id, TaskReply.Finished(Outcome.Returned [ Part.Text body ]))

let tests =
    testList
        "context"
        [
            testList
                "unit"
                [
                    testCase "todo results stay short and survive microcompaction with their calls"
                    <| fun () ->
                        let items =
                            [
                                for _ in 1..12 ->
                                    {
                                        title = String('x', 200)
                                        status = TodoStatus.InProgress
                                    }
                            ]

                        let turn =
                            match assistant 0L "" with
                            | MessageBody.Assistant value ->
                                MessageBody.Assistant
                                    { value with
                                        calls =
                                            [
                                                {
                                                    id = "todo"
                                                    name = "todo"
                                                    arguments = """{"items":[]}"""
                                                }
                                            ]
                                        stop = StopReason.ToolUse
                                    }
                            | _ -> failtest "expected assistant turn"

                        let update =
                            message
                                "t2"
                                (Some "t1")
                                (MessageBody.Result(
                                    "todo",
                                    TaskReply.Finished(Outcome.Returned [ Part.TodoList items ])
                                ))

                        let path =
                            [
                                message "t0" None (user "work")
                                message "t1" (Some "t0") turn
                                update
                                message "t3" (Some "t2") (result "large" (String('x', 10_000)))
                                for index in 4..24 do
                                    message (string<int> index) None (user "recent")
                            ]

                        let plan = Context.selectMicrocompaction (fun _ -> None) None path
                        Expect.isSome plan "the oversized result triggers microcompaction"
                        let compacted = Context.applyMicrocompact plan path
                        Expect.equal compacted[..2] path[..2] "call and typed result stay unchanged"
                        Expect.notEqual compacted[3] path[3] "the sibling large result is compacted"

                        Expect.equal
                            (Transcript.formatBody update.body)
                            "[tool_result todo]\nTodo list updated."
                            "short result text"

                    testCase "summary budgets reserve exact checklist JSON before excerpts"
                    <| fun () ->
                        let compose items capacity =
                            SummaryRetention.compose
                                (fun _ -> None)
                                "Pinned"
                                (fun _ -> [])
                                None
                                "summary"
                                items
                                capacity
                                CancellationToken.None

                        let items =
                            [
                                {
                                    title = "Quoted \"title\""
                                    status = TodoStatus.InProgress
                                }
                            ]

                        let value = compose (Some items) 1000L |> Result.defaultWith failtest
                        let title = "\n\nCurrent todo list:\n"
                        let suffix = (value.Split(title, StringSplitOptions.None))[1]
                        let json = (suffix.Split("\n\n", StringSplitOptions.None))[0]
                        use parsed = System.Text.Json.JsonDocument.Parse json
                        let item = parsed.RootElement[0]

                        Expect.equal
                            (item.GetProperty("title").GetString())
                            items.Head.title
                            "JSON escaping preserves the title"

                        Expect.equal (item.GetProperty("status").GetString()) "in_progress" "wire keys in continuation"
                        Expect.equal (compose (Some items) (int64 value.Length)) (Ok value) "exact fit"

                        Expect.isError
                            (compose (Some items) (int64 value.Length - 1L))
                            "insufficient budget fails atomically"

                        Expect.stringContains
                            (compose (Some []) 1000L |> Result.defaultWith failtest)
                            (title + "[]")
                            "explicit clear"

                        Expect.isFalse
                            (((compose None 1000L |> Result.defaultWith failtest).Contains title))
                            "never-used state is omitted"

                    testCase "path follows parents from the head, oldest first"
                    <| fun () ->
                        let messages =
                            tree
                                [
                                    message "a" None (user "one")
                                    message "b" (Some "a") (assistant 0L "two")
                                    message "c" (Some "b") (user "three")
                                    message "x" (Some "a") (user "abandoned branch")
                                ]

                        Expect.equal
                            (ids (Context.path messages (Some(MessageId "c"))))
                            [ "a"; "b"; "c" ]
                            "active branch"

                        Expect.equal (ids (Context.path messages (Some(MessageId "x")))) [ "a"; "x" ] "other branch"
                        Expect.isEmpty (Context.path messages None) "empty Session"

                    testCase "cache audit compares adjacent reported inputs within summary and model boundaries"
                    <| fun () ->
                        let recorded id model input read write =
                            let usage =
                                {
                                    input = input
                                    output = 10L
                                    cacheRead = read
                                    cacheWrite = write
                                }

                            let turn =
                                {
                                    model = model
                                    usage = usage
                                    parts = []
                                    calls = []
                                    native = None
                                    reasoning = None
                                    stop = StopReason.Natural
                                }

                            message id None (MessageBody.Assistant turn)

                        let branch =
                            [
                                recorded "a" "anthropic" 9000L 0L 8000L
                                message "u" None (user "continue")
                                recorded "b" "anthropic" 10000L 7976L 950L
                                recorded "c" "anthropic" 8000L 6000L 0L
                                message "s" None (MessageBody.Summary "boundary")
                                recorded "d" "anthropic" 3000L 0L 0L
                                recorded "e" "responses" 5000L 3000L 0L
                                recorded "f" "responses" 6000L 5120L 0L
                                recorded "g" "chat" 4000L 0L 0L
                                recorded "h" "chat" 0L 0L 0L
                                recorded "i" "chat" 6000L 0L 0L
                                recorded "j" "chat" 8000L 4000L 0L
                            ]

                        let summary, turns = Context.cacheAudit (auditEntries branch)

                        Expect.equal
                            (List.map _.comparison turns)
                            [
                                CacheComparison.FirstTurn
                                CacheComparison.Comparable 1024L
                                CacheComparison.Comparable 2000L
                                CacheComparison.Summary
                                CacheComparison.ModelChanged
                                CacheComparison.Comparable 0L
                                CacheComparison.ModelChanged
                                CacheComparison.MissingInput
                                CacheComparison.MissingInput
                                CacheComparison.Comparable 2000L
                            ]
                            "gap retains breakpoint noise and resets on either side of missing usage"

                        Expect.equal summary.recordedTurns 10 "all persisted assistants"
                        Expect.equal summary.comparablePairs 4 "only adjacent comparable pairs"
                        Expect.equal summary.latestHitRate (Some 0.5) "current input denominator"
                        Expect.equal turns[7].hitRate None "missing input has no hit rate"

                        Expect.equal
                            summary.totalUsage
                            {
                                input = 59000L
                                cacheRead = 26096L
                                cacheWrite = 8950L
                                output = 100L
                            }
                            "raw normalized provider usage"

                        Expect.equal summary.overallHitRate (Some(26096. / 59000.)) "weighted by input"

                        Expect.equal
                            (summary.notableShortfalls, summary.estimatedShortfall)
                            (2, 4000L)
                            "ignore gaps up to one breakpoint"

                        let empty, rows = Context.cacheAudit []
                        Expect.isEmpty rows "cold branch"
                        Expect.isNone empty.latestHitRate "no latest usage"
                        Expect.isNone empty.overallHitRate "no overall usage"

                    testCase "path starts at the latest summary"
                    <| fun () ->
                        let messages =
                            tree
                                [
                                    message "a" None (user "old")
                                    message "s1" (Some "a") (MessageBody.Summary "first")
                                    message "b" (Some "s1") (user "middle")
                                    message "s2" (Some "b") (MessageBody.Summary "second")
                                    message "c" (Some "s2") (user "new")
                                ]

                        Expect.equal (ids (Context.path messages (Some(MessageId "c")))) [ "s2"; "c" ] "latest boundary"

                    testCase "a reported input count anchors the estimate"
                    <| fun () ->
                        let path =
                            [
                                message "a" None (user (String('x', 40_000)))
                                message "b" (Some "a") (assistant 1_000L "ok")
                                message "c" (Some "b") (user (String('y', 400)))
                            ]

                        let request = Context.build settings "" [] path

                        Expect.equal
                            (Context.estimate (Some(MessageId "b")) request)
                            (1_000L + 1L + 8L + 100L + 8L)
                            "replayed text and framing"

                        let addedTool =
                            {
                                name = "tool"
                                description = ""
                                schema = String('s', 8_000)
                            }

                        let grown = { request with tools = [ addedTool ] }

                        Expect.equal
                            (Context.estimate (Some(MessageId "b")) grown)
                            (2_001L + 1L + 8L + 100L + 8L)
                            "larger fixed prefix"

                    testCase "without a report the whole request is approximated"
                    <| fun () ->
                        let request =
                            Context.build settings (String('i', 400)) [] [ message "a" None (user (String('x', 400))) ]

                        Expect.equal (Context.estimate None request) (100L + 100L + 8L) "approximate estimate"

                    testCase "breakdown uses replayed context and the same reported-input estimate as a request"
                    <| fun () ->
                        let file name = FileRef("files/" + name)

                        let path =
                            [
                                message "summary" None (MessageBody.Summary "past")
                                message
                                    "input"
                                    (Some "summary")
                                    (MessageBody.Input(
                                        Source.User,
                                        [ Part.Text "look"; Part.Image(file "in.png", "image/png") ]
                                    ))
                                message "turn" (Some "input") (assistant 8_000L "tool")
                                message
                                    "old"
                                    (Some "turn")
                                    (MessageBody.Result(
                                        "fetch",
                                        TaskReply.Finished(Outcome.Returned [ Part.Image(file "old.png", "image/png") ])
                                    ))
                                message "recent" (Some "old") (result "read" (String('a', 2000)))
                                message "notice" (Some "recent") (MessageBody.Notice "note")
                                message
                                    "next"
                                    (Some "notice")
                                    (MessageBody.Input(Source.User, [ Part.Saved(file "note.txt", String('n', 400)) ]))
                            ]

                        let tool name count =
                            {
                                name = name
                                description = ""
                                schema = String('s', count - name.Length)
                            }

                        let tools =
                            [
                                tool "native" 80
                                tool "search" 8_000
                                tool "index" 4_000
                                tool "other" 4_000
                            ]

                        let prefix =
                            function
                            | "search"
                            | "index" -> Some "docs"
                            | "other" -> Some "other"
                            | _ -> None

                        let spend =
                            {
                                input = 5_000L
                                output = 200L
                                cacheRead = 1_250L
                                cacheWrite = 500L
                            }

                        let report (view: ContextView) =
                            let current = { historySession with spent = spend }

                            let request =
                                Context.build
                                    settings
                                    (String('i', 400))
                                    tools
                                    (Context.applyMicrocompact view.Compaction path)

                            Context.preview current request path view true [] false 12_000L 2_000L (auditEntries path)
                            |> Context.breakdown prefix

                        let anchor = Some(MessageId "turn")
                        let full = report (ContextView.Full anchor)

                        Expect.equal full.usableWindow 10_000L "input budget reserves output"
                        Expect.equal full.estimatedInput (Context.estimateInput anchor 400 tools path) "one estimator"
                        Expect.isTrue full.anchoredToReported "reported input is available"
                        Expect.equal full.systemInstructionsTokens 100L "rendered instructions"
                        Expect.equal full.builtinToolsTokens 20L "built-ins"
                        Expect.equal full.mcpToolsTokens 4_000L "all MCP schemas"
                        Expect.equal full.userTokens (1_509L + 108L) "images, previews and user framing"
                        Expect.equal full.assistantTokens 9L "assistant framing and text"
                        Expect.equal full.toolResultsTokens (1_508L + 508L) "both tool results"
                        Expect.equal full.summaryAndNoticesTokens 18L "summary and notice"
                        Expect.equal full.imageParts 2 "user and tool images"
                        Expect.equal full.spent spend "real provider spend including cached input"
                        Expect.hasLength full.topConsumers 5 "only the five biggest consumers"

                        Expect.equal
                            full.topConsumers.Head
                            {
                                kind = "mcp"
                                label = "docs"
                                estimatedTokens = 3_000L
                            }
                            "schemas grouped by prefix"

                        let sizes = full.topConsumers |> List.map _.estimatedTokens
                        Expect.equal sizes (List.sortDescending sizes) "descending cost"

                        let plan =
                            {
                                cutoff = MessageId "old"
                                cleared = Set.singleton (MessageId "old")
                            }

                        let compacted = report (ContextView.Microcompacted plan)
                        Expect.isFalse compacted.anchoredToReported "old reported input includes replaced bytes"

                        Expect.equal
                            compacted.estimatedInput
                            (Context.applyMicrocompact (Some plan) path
                             |> Context.estimateInput None 400 tools)
                            "estimates the active tombstone"

                        Expect.equal compacted.microcompactedResults 1 "one result replaced"
                        Expect.equal compacted.imageParts 1 "replaced image is no longer replayed"

                        Expect.isFalse
                            (compacted.topConsumers
                             |> List.exists (fun entry -> entry.label = "files/old.png"))
                            "no replaced image"

                        Expect.isTrue (compacted.toolResultsTokens < full.toolResultsTokens) "tombstone saves context"

                    testCase "summary capacity includes the new prefix, tools, trailing input and reserved output"
                    <| fun () ->
                        let user = message "u" (Some "older") (user "short question")
                        let full = [ user; message "a" (Some "u") (assistant 0L (String('A', 20_000))) ]

                        let pending =
                            [
                                message "p" (Some "a") (MessageBody.Input(Source.User, [ Part.Text(String('p', 600)) ]))
                            ]

                        let tools =
                            [
                                {
                                    name = "tool"
                                    description = String('t', 300)
                                    schema = "{}"
                                }
                            ]

                        let instructions = String('i', 500)
                        let window, reserve = 720L, 180L

                        let capacity =
                            Context.summaryCapacity window reserve instructions tools user pending

                        let text =
                            SummaryRetention.compose
                                (fun _ -> None)
                                "Pinned tool results:"
                                (fun head -> if head = (List.last full).id then List.rev full else [])
                                (Some (List.last full).id)
                                "summary"
                                None
                                capacity
                                CancellationToken.None
                            |> Result.defaultWith failtest

                        Expect.stringContains text "User: short question" "small passage survives"
                        Expect.stringContains text "Assistant: [Passage omitted." "oversize passage has a lookup hint"

                        let resulting value =
                            Context.build
                                settings
                                instructions
                                tools
                                ({ user with
                                    body = MessageBody.Summary value
                                 }
                                 :: pending)

                        Expect.isFalse
                            (Context.needsCompaction window reserve (Context.estimate None (resulting text)))
                            "persisted summary fits"

                        Expect.isTrue
                            (Context.needsCompaction
                                window
                                reserve
                                (Context.estimate None (resulting (String('x', int capacity + 1)))))
                            "one more character crosses the exact budget"

                    testCase "compaction triggers when input and reserved output reach the window"
                    <| fun () ->
                        Expect.isFalse (Context.needsCompaction 1_000L 100L 899L) "below"
                        Expect.isTrue (Context.needsCompaction 1_000L 100L 900L) "at the limit"

                    testCase "microcompaction only rewrites oversized results through the cutoff"
                    <| fun () ->
                        Check.One(
                            propertyConfig,
                            fun (oversized: bool list) ->
                                let path =
                                    oversized
                                    |> List.mapi (fun i large ->
                                        let id = string i
                                        let size = if large then 1001 else 1000

                                        message
                                            id
                                            (if i = 0 then None else Some(string (i - 1)))
                                            (result id (String('x', size))))

                                let selected = Context.selectMicrocompaction (fun _ -> None) None path

                                let expectedIndex =
                                    oversized
                                    |> List.truncate (max 0 (oversized.Length - 6))
                                    |> List.tryFindIndexBack id

                                let expected =
                                    List.map3
                                        (fun i large entry ->
                                            if large && (expectedIndex |> Option.exists (fun last -> i <= last)) then
                                                let tombstone =
                                                    $"[Result cleared. session_query SQL: SELECT body FROM messages WHERE id='%d{i}']"

                                                { entry with
                                                    body = result (string i) tombstone
                                                }
                                            else
                                                entry)
                                        [ 0 .. path.Length - 1 ]
                                        oversized
                                        path

                                (selected |> Option.map _.cutoff) = (expectedIndex |> Option.map (string >> MessageId))
                                && Context.applyMicrocompact selected path = expected
                        )

                    testCase "named cutoff spans newer small copies and uses the issuer before a pinned seam"
                    <| fun () ->
                        let ids = [ "prefix"; "candidate"; "small"; "newest" ]

                        let issuing =
                            match assistant 0L "" with
                            | MessageBody.Assistant turn ->
                                let calls =
                                    ids
                                    |> List.map (fun id ->
                                        {
                                            id = id
                                            name = "guide"
                                            arguments = ""
                                        })

                                MessageBody.Assistant { turn with calls = calls }
                            | _ -> failtest "expected a turn"

                        let pinned =
                            {
                                cutoff = MessageId "prefix"
                                cleared = Set.singleton (MessageId "older")
                            }

                        for size, expected in [ 8_192, "newest"; 8_193, "candidate" ] do
                            let path =
                                [
                                    yield message "turn" None issuing
                                    for id, length in List.zip ids [ 8_000; size; 2; 2 ] do
                                        yield message id None (result id (String('x', length)))
                                    for i in 1 .. Context.microcompactKeepRecent do
                                        yield message (string i) None (user "tail")
                                ]

                            let retained (call: ToolCall) = Some call.name
                            let plan = Context.selectMicrocompaction retained (Some pinned) path |> Option.get

                            Expect.equal
                                plan.cleared
                                (Set.add (MessageId "candidate") pinned.cleared)
                                "exact cleared IDs"

                            Expect.equal
                                plan.cutoff
                                (MessageId expected)
                                "only retainable results require their newest copy"

                            Expect.isNone
                                (Context.selectMicrocompaction retained (Some plan) path)
                                "unchanged pinned path"

                    testCase "no plan and started calls leave their original messages intact"
                    <| fun () ->
                        let started =
                            MessageBody.Result("pending", TaskReply.Started(TaskId "t", FileRef "output"))

                        let path =
                            [
                                message "a" None started
                                message "b" (Some "a") (result "other" (String('x', 1_001)))
                            ]

                        Expect.equal (Context.applyMicrocompact None path) path "no plan"

                        let expanded =
                            path
                            @ List.replicate Context.microcompactKeepRecent (message "c" (Some "b") (user "recent"))

                        let plan = Context.selectMicrocompaction (fun _ -> None) None expanded
                        Expect.isSome plan "the oversized result can be cleared"

                        Expect.equal
                            (Context.applyMicrocompact plan expanded |> List.head)
                            (List.head path)
                            "started result keeps the task handle"

                    testCase "the compaction fallback drops half and skips leading tool results"
                    <| fun () ->
                        let plain = [ for i in 1..7 -> message (string i) None (user "input") ]

                        Expect.equal
                            (Context.trimForCompaction plain |> Option.map ids)
                            (Some [ "4"; "5"; "6"; "7" ])
                            "drop the oldest half, rounded down"

                        let paired =
                            List.take 2 plain
                            @ [
                                message "turn" None (assistant 0L "calling tools")
                                message "first" None (result "call1" "one")
                                message "second" None (result "call2" "two")
                                message "later" None (assistant 0L "done")
                            ]

                        Expect.equal
                            (Context.trimForCompaction paired |> Option.map ids)
                            (Some [ "compaction-prefix"; "later" ])
                            "advance to the first message that can start the suffix"

                    testCase "the compaction fallback stops when there is no valid shorter suffix"
                    <| fun () ->
                        let turn = message "turn" None (assistant 0L "calling a tool")
                        let reply = message "reply" (Some "turn") (result "call" "output")

                        Expect.isNone (Context.trimForCompaction []) "empty path"
                        Expect.isNone (Context.trimForCompaction [ turn ]) "one message"
                        Expect.isNone (Context.trimForCompaction [ turn; reply ]) "only an orphaned result would remain"

                    testCase "the transcript records all message bodies, input sources, and parts in plain text"
                    <| fun () ->
                        let text = "雪\nlet path = \"C:\\work\\a.fs\"\t"
                        let preview = "preview\nsecond line"
                        let saved = Part.Saved(FileRef "results/more.txt", preview)
                        let image = Part.Image(FileRef "files/test.png", "image/png")
                        let earlier = "Earlier decisions and progress"
                        let arguments = "{\n  \"path\": \"a.fs\"\n}"

                        let spoken =
                            match assistant 0L text with
                            | MessageBody.Assistant turn ->
                                MessageBody.Assistant
                                    { turn with
                                        calls =
                                            [
                                                {
                                                    id = "c"
                                                    name = "read"
                                                    arguments = arguments
                                                }
                                            ]
                                    }
                            | _ -> failtest "expected an assistant turn"

                        let result reply = MessageBody.Result("c", reply)

                        let messages =
                            [
                                message "m1" None (MessageBody.Input(Source.User, [ Part.Text text; saved; image ]))
                                message "m2" None spoken
                                message
                                    "m3"
                                    None
                                    (result (TaskReply.Finished(Outcome.Returned [ Part.Text text; saved ])))
                                message "m4" None (result (TaskReply.Started(TaskId "job", FileRef "tasks/job.out")))
                                message
                                    "m5"
                                    None
                                    (MessageBody.Input(
                                        Source.Peer(PeerOrigin.Session(SessionId "child")),
                                        [ Part.Text "report" ]
                                    ))
                                message
                                    "m6"
                                    None
                                    (MessageBody.Input(Source.Task(TaskId "job"), [ Part.Text "finished" ]))
                                message "m7" None (MessageBody.Input(Source.System "hook", [ Part.Text "feedback" ]))
                                message "m8" None (MessageBody.Summary earlier)
                                message "m9" None (MessageBody.Notice "Interrupted.")
                            ]

                        let header number role =
                            $"### [%d{number}] %s{role} (m%d{number}, 1970-01-01T00:00:00.0000000+00:00)\n"

                        let expected =
                            [
                                header 1 "user"
                                + text
                                + "\n[saved: results/more.txt]\n"
                                + preview
                                + "\n[image: files/test.png (image/png)]"
                                header 2 "assistant" + text + "\n[tool_call c: read " + arguments + "]"
                                header 3 "tool"
                                + "[tool_result c]\n"
                                + text
                                + "\n[saved: results/more.txt]\n"
                                + preview
                                header 4 "tool" + "[tool_result c]\n[started job: tasks/job.out]"
                                header 5 "session:child" + "report"
                                header 6 "task:job" + "finished"
                                header 7 "system:hook" + "feedback"
                                header 8 "summary" + "[summary]\n" + earlier
                                header 9 "notice" + "[notice]\nInterrupted."
                            ]
                            |> String.concat "\n\n"

                        Expect.equal
                            (Transcript.formatMessages messages)
                            expected
                            "message text, arguments, and paths are literal"

                    testCase "the transcript records outcomes and omits empty returned text"
                    <| fun () ->
                        let returned text = Outcome.Returned [ Part.Text text ]

                        for outcome, expected in
                            [
                                returned "long\n\"output\"", Some "long\n\"output\""
                                Outcome.Failed "bad\nstack", Some "[failed]\nbad\nstack"
                                Outcome.Denied "blocked", Some "[denied]\nblocked"
                                Outcome.Cancelled, Some "[cancelled]"
                                Outcome.Unknown "lost", Some "[unknown]\nlost"
                                Outcome.Returned [], None
                                returned "", None
                            ] do
                            let reply = TaskReply.Finished outcome

                            let transcript =
                                Transcript.formatMessages [ message "r" None (MessageBody.Result("c", reply)) ]

                            let suffix =
                                expected |> Option.map (fun text -> "\n" + text) |> Option.defaultValue ""

                            Expect.stringEnds
                                transcript
                                ("\n[tool_result c]" + suffix)
                                "the transcript uses the same outcome text"

                    testCase "history requires one bounded SQL string"
                    <| fun () ->
                        let parse = SessionQuery.parse
                        let sql = String('界', 5461) + "x"

                        Expect.equal
                            (parse (JsonOutput.objectText [ "sql", JsonOutput.text sql ]))
                            (Ok sql)
                            "16384 UTF-8 bytes"

                        for arguments in
                            [
                                "[]"
                                "{}"
                                """{"sql":3}"""
                                """{"sql":"  "}"""
                                """{"sql":"x\u0000y"}"""
                                """{"sql":"x","limit":2}"""
                                """{"sql":"x","sql":"y"}"""
                                """{"\uD800":"x","sql":"SELECT 1"}"""
                                JsonOutput.objectText [ "sql", JsonOutput.text (sql + "x") ]
                            ] do
                            Expect.isError (parse arguments) "invalid arguments"

                        Expect.equal
                            (parse """{"action":"list"}""")
                            (Error """Use {"sql":"SELECT ..."} for session_query.""")
                            "legacy correction"

                        Expect.equal
                            (SessionQuery.boundOutcome 1 (Outcome.Denied "😀x"))
                            (Outcome.Denied "")
                            "surrogate-safe host denial"

                    testCase "transcripts preserve long multiline message bodies"
                    <| fun () ->
                        let body = String('x', 239) + "😀\n\tend"
                        let transcript = Transcript.formatMessages [ message "long" None (user body) ]
                        Expect.stringStarts transcript "### [1] user (long, " "message header"
                        Expect.stringEnds transcript ("\n" + body) "complete message text"

                    testCase "offered tools are sorted by ordinal name after selection and child eligibility checks"
                    <| fun () ->
                        let spec name : ToolSpec =
                            {
                                name = name
                                description = ""
                                schema = "{}"
                            }

                        let chosen =
                            { settings with
                                tools = Set.ofList [ "agent_spawn"; "A"; "a"; "z"; "é" ]
                            }

                        let builtins = [ spec "agent_spawn"; spec "z" ]
                        let adapters = [ spec "é"; spec "a"; spec "omitted"; spec "A" ]

                        let names builtins adapters =
                            Loop.offered true builtins adapters chosen |> List.map _.name

                        Expect.equal (names builtins adapters) [ "A"; "a"; "z"; "é" ] "ordinal order"

                        Expect.equal
                            (names (List.rev builtins) (List.rev adapters))
                            (names builtins adapters)
                            "input order independent"

                    testCase "recent files use valid path strings and the last mention of each path"
                    <| fun () ->
                        let call name arguments : ToolCall =
                            {
                                id = name
                                name = name
                                arguments = arguments
                            }

                        let turn id calls =
                            match assistant 0L "" with
                            | MessageBody.Assistant assistant ->
                                message id None (MessageBody.Assistant { assistant with calls = calls })
                            | _ -> failtest "expected an assistant turn"

                        let path =
                            [
                                turn "a" [ call "read" """{"path":"one"}"""; call "write" """{"path":"two"}""" ]
                                turn
                                    "b"
                                    [
                                        call "edit" """{"path":"one"}"""
                                        call "read" """{"path":"three"}"""
                                        call "write" """{"path":" "}"""
                                        call "edit" """{"path":3}"""
                                        call "read" "{"
                                        call "shell" """{"path":"ignore"}"""
                                    ]
                            ]

                        let target (call: ToolCall) =
                            match call.name with
                            | "read"
                            | "edit"
                            | "write" ->
                                ToolArguments.parse
                                    call.name
                                    (fun root -> Ok(ToolArguments.text root "path"))
                                    call.arguments
                                |> Result.toOption
                                |> Option.flatten
                                |> Option.filter (String.IsNullOrWhiteSpace >> not)
                            | _ -> None

                        Expect.equal
                            (Loop.recentTouchedFiles 10 target path)
                            [ "three"; "one"; "two" ]
                            "last valid mention wins"

                        Expect.equal
                            (Loop.recentTouchedFiles 2 target path)
                            [ "three"; "one" ]
                            "limit after deduplication"
                ]
        ]
