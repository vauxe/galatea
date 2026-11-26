module Galatea.Agent.ContextTests

open System
open System.Threading
open Expecto
open FsCheck
open FsCheck.FSharp
open Galatea.Agent

let private session = SessionId "s"

let private message id parent body : Message =
    { id = MessageId id
      session = session
      parent = parent |> Option.map MessageId
      at = DateTimeOffset.UnixEpoch
      body = body }

let private user text =
    MessageBody.Input(Source.User, [ Part.Text text ])

let private assistant input text =
    MessageBody.Assistant
        { model = "m"
          parts = [ Part.Text text ]
          calls = []
          reasoning = Some(String('r', 40_000))
          native = None
          usage =
            { Usage.zero with
                input = input
                output = 50_000L }
          stop = StopReason.Natural }

let private settings =
    { providerProfile = None
      instructions = None
      model = "m"
      effort = None
      directory = "/work"
      tools = Set.empty
      mode = PermissionMode.Ask }

let private historySession =
    { id = session
      lineage = SessionLineage.Root None
      title = None
      head = None
      settings = settings
      spent = Usage.zero
      budget = None
      closed = false
      createdAt = DateTimeOffset.UnixEpoch }

let private filters: SessionHistory.MessageFilters =
    { query = None
      kinds = None
      errorsOnly = false
      since = None
      until = None }

let private auditEntries (messages: Message list) =
    messages
    |> List.choose (fun message ->
        match message.body with
        | MessageBody.Summary _ -> Some CacheAuditEntry.Summary
        | MessageBody.Assistant turn -> Some(CacheAuditEntry.Assistant(message.id, turn.model, turn.usage))
        | _ -> None)

let private readOptions: SessionHistory.ReadOptions =
    { target = session
      selection = SessionHistory.ReadSelection.Filtered filters
      compact = false
      activeBranchOnly = false
      offset = 1L
      limit = 200 }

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
        [ testList
              "unit"
              [ testCase "path follows parents from the head, oldest first"
                <| fun () ->
                    let messages =
                        tree
                            [ message "a" None (user "one")
                              message "b" (Some "a") (assistant 0L "two")
                              message "c" (Some "b") (user "three")
                              message "x" (Some "a") (user "abandoned branch") ]

                    Expect.equal (ids (Context.path messages (Some(MessageId "c")))) [ "a"; "b"; "c" ] "active branch"
                    Expect.equal (ids (Context.path messages (Some(MessageId "x")))) [ "a"; "x" ] "other branch"
                    Expect.isEmpty (Context.path messages None) "empty Session"

                testCase "cache audit compares adjacent reported inputs within summary and model boundaries"
                <| fun () ->
                    let recorded id model input read write =
                        let usage =
                            { input = input
                              output = 10L
                              cacheRead = read
                              cacheWrite = write }

                        let turn =
                            { model = model
                              usage = usage
                              parts = []
                              calls = []
                              native = None
                              reasoning = None
                              stop = StopReason.Natural }

                        message id None (MessageBody.Assistant turn)

                    let branch =
                        [ recorded "a" "anthropic" 9000L 0L 8000L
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
                          recorded "j" "chat" 8000L 4000L 0L ]

                    let summary, turns = Context.cacheAudit (auditEntries branch)

                    Expect.equal
                        (List.map _.comparison turns)
                        [ CacheComparison.FirstTurn
                          CacheComparison.Comparable 1024L
                          CacheComparison.Comparable 2000L
                          CacheComparison.Summary
                          CacheComparison.ModelChanged
                          CacheComparison.Comparable 0L
                          CacheComparison.ModelChanged
                          CacheComparison.MissingInput
                          CacheComparison.MissingInput
                          CacheComparison.Comparable 2000L ]
                        "gap retains breakpoint noise and resets on either side of missing usage"

                    Expect.equal summary.recordedTurns 10 "all persisted assistants"
                    Expect.equal summary.comparablePairs 4 "only adjacent comparable pairs"
                    Expect.equal summary.latestHitRate (Some 0.5) "current input denominator"
                    Expect.equal turns[7].hitRate None "missing input has no hit rate"

                    Expect.equal
                        summary.totalUsage
                        { input = 59000L
                          cacheRead = 26096L
                          cacheWrite = 8950L
                          output = 100L }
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
                            [ message "a" None (user "old")
                              message "s1" (Some "a") (MessageBody.Summary "first")
                              message "b" (Some "s1") (user "middle")
                              message "s2" (Some "b") (MessageBody.Summary "second")
                              message "c" (Some "s2") (user "new") ]

                    Expect.equal (ids (Context.path messages (Some(MessageId "c")))) [ "s2"; "c" ] "latest boundary"

                testCase "a reported input count anchors the estimate"
                <| fun () ->
                    let path =
                        [ message "a" None (user (String('x', 40_000)))
                          message "b" (Some "a") (assistant 1_000L "ok")
                          message "c" (Some "b") (user (String('y', 400))) ]

                    let request = Context.build settings "" [] path

                    Expect.equal
                        (Context.estimate (Some(MessageId "b")) request)
                        (1_000L + 1L + 8L + 100L + 8L)
                        "replayed text and framing"

                    let addedTool =
                        { name = "tool"
                          description = ""
                          schema = String('s', 8_000) }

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
                        [ message "summary" None (MessageBody.Summary "past")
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
                              (MessageBody.Input(Source.User, [ Part.Saved(file "note.txt", String('n', 400)) ])) ]

                    let tool name count =
                        { name = name
                          description = ""
                          schema = String('s', count - name.Length) }

                    let tools =
                        [ tool "native" 80
                          tool "search" 8_000
                          tool "index" 4_000
                          tool "other" 4_000 ]

                    let prefix =
                        function
                        | "search"
                        | "index" -> Some "docs"
                        | "other" -> Some "other"
                        | _ -> None

                    let spend =
                        { input = 5_000L
                          output = 200L
                          cacheRead = 1_250L
                          cacheWrite = 500L }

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
                        { kind = "mcp"
                          label = "docs"
                          estimatedTokens = 3_000L }
                        "schemas grouped by prefix"

                    let sizes = full.topConsumers |> List.map _.estimatedTokens
                    Expect.equal sizes (List.sortDescending sizes) "descending cost"

                    let plan =
                        { cutoff = MessageId "old"
                          cleared = Set.singleton (MessageId "old") }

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
                        [ message "p" (Some "a") (MessageBody.Input(Source.User, [ Part.Text(String('p', 600)) ])) ]

                    let tools =
                        [ { name = "tool"
                            description = String('t', 300)
                            schema = "{}" } ]

                    let instructions = String('i', 500)
                    let window, reserve = 720L, 180L

                    let capacity =
                        Context.summaryCapacity window reserve instructions tools user pending

                    let text =
                        SummaryRetention.compose
                            (fun _ -> None)
                            (fun head -> if head = (List.last full).id then List.rev full else [])
                            (Some (List.last full).id)
                            "summary"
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
                                body = MessageBody.Summary value }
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
                                                $"[Previous tool result cleared to save context (message %d{i}). Use session_history to read it if needed.]"

                                            { entry with
                                                body = result (string i) tombstone }
                                        else
                                            entry)
                                    [ 0 .. path.Length - 1 ]
                                    oversized
                                    path

                            (selected |> Option.map _.cutoff) = (expectedIndex |> Option.map (string >> MessageId))
                            && Context.applyMicrocompact selected path = expected
                    )

                testCase "no plan and started calls leave their original messages intact"
                <| fun () ->
                    let started =
                        MessageBody.Result("pending", TaskReply.Started(TaskId "t", FileRef "output"))

                    let path =
                        [ message "a" None started
                          message "b" (Some "a") (result "other" (String('x', 1_001))) ]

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
                        @ [ message "turn" None (assistant 0L "calling tools")
                            message "first" None (result "call1" "one")
                            message "second" None (result "call2" "two")
                            message "later" None (assistant 0L "done") ]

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
                                        [ { id = "c"
                                            name = "read"
                                            arguments = arguments } ] }
                        | _ -> failtest "expected an assistant turn"

                    let result reply = MessageBody.Result("c", reply)

                    let messages =
                        [ message "m1" None (MessageBody.Input(Source.User, [ Part.Text text; saved; image ]))
                          message "m2" None spoken
                          message "m3" None (result (TaskReply.Finished(Outcome.Returned [ Part.Text text; saved ])))
                          message "m4" None (result (TaskReply.Started(TaskId "job", FileRef "tasks/job.out")))
                          message "m5" None (MessageBody.Input(Source.Agent(SessionId "child"), [ Part.Text "report" ]))
                          message "m6" None (MessageBody.Input(Source.Task(TaskId "job"), [ Part.Text "finished" ]))
                          message "m7" None (MessageBody.Input(Source.Harness "hook", [ Part.Text "feedback" ]))
                          message "m8" None (MessageBody.Summary earlier)
                          message "m9" None (MessageBody.Notice "Interrupted.") ]

                    let header number role =
                        $"### [%d{number}] %s{role} (m%d{number}, 1970-01-01T00:00:00.0000000+00:00)\n"

                    let expected =
                        [ header 1 "user"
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
                          header 5 "agent:child" + "report"
                          header 6 "task:job" + "finished"
                          header 7 "harness:hook" + "feedback"
                          header 8 "summary" + "[summary]\n" + earlier
                          header 9 "notice" + "[notice]\nInterrupted." ]
                        |> String.concat "\n\n"

                    Expect.equal
                        (Loop.formatTranscript messages)
                        expected
                        "message text, arguments, and paths are literal"

                testCase "the transcript records outcomes and omits empty returned text"
                <| fun () ->
                    let returned text = Outcome.Returned [ Part.Text text ]

                    for outcome, expected in
                        [ returned "long\n\"output\"", Some "long\n\"output\""
                          Outcome.Failed "bad\nstack", Some "[failed]\nbad\nstack"
                          Outcome.Denied "blocked", Some "[denied]\nblocked"
                          Outcome.Cancelled, Some "[cancelled]"
                          Outcome.Unknown "lost", Some "[unknown]\nlost"
                          Outcome.Returned [], None
                          returned "", None ] do
                        let reply = TaskReply.Finished outcome

                        let transcript =
                            Loop.formatTranscript [ message "r" None (MessageBody.Result("c", reply)) ]

                        let suffix =
                            expected |> Option.map (fun text -> "\n" + text) |> Option.defaultValue ""

                        Expect.stringEnds
                            transcript
                            ("\n[tool_result c]" + suffix)
                            "the transcript uses the same outcome text"

                testCase "session history decodes action-specific defaults and caps"
                <| fun () ->
                    let parse = SessionHistory.parse historySession

                    let listOptions: SessionHistory.ListOptions =
                        { query = None
                          workdir = None
                          includeClosed = true
                          rootsOnly = false
                          since = None
                          until = None
                          limit = 20 }

                    Expect.equal
                        (parse """{"action":"list"}""")
                        (Ok(SessionHistory.Request.List listOptions))
                        "list defaults"

                    Expect.equal
                        (parse """{"action":"list","limit":110,"workdir":"src","query":"  "}""")
                        (Ok(
                            SessionHistory.Request.List
                                { listOptions with
                                    limit = 100
                                    workdir = Some "/work/src" }
                        ))
                        "list caps and resolves the workdir against the Session"

                    Expect.equal
                        (parse """{"action":"inspect"}""")
                        (Ok(SessionHistory.Request.Inspect session))
                        "current"

                    Expect.equal
                        (parse """{"action":"read"}""")
                        (Ok(SessionHistory.Request.Read readOptions))
                        "read defaults"

                    Expect.equal
                        (parse """{"action":"read","session_id":"other","limit":501}""")
                        (Ok(
                            SessionHistory.Request.Read
                                { readOptions with
                                    target = SessionId "other"
                                    limit = 500 }
                        ))
                        "read caps at 500"

                testCase "cross-Session search validates its query and action-specific filters"
                <| fun () ->
                    let parse = SessionHistory.parse historySession

                    let options: SessionHistory.SearchOptions =
                        { query = "SocketException (13)"
                          workdir = None
                          includeClosed = true
                          rootsOnly = false
                          since = None
                          until = None
                          kinds = None
                          errorsOnly = false
                          limit = 20 }

                    Expect.equal
                        (parse """{"action":"search","query":"SocketException (13)"}""")
                        (Ok(SessionHistory.Request.Search options))
                        "required query and defaults"

                    Expect.equal
                        (parse
                            """{"action":"search","query":"SocketException (13)","limit":100,"workdir":"src","include_closed":false}""")
                        (Ok(
                            SessionHistory.Request.Search
                                { options with
                                    workdir = Some "/work/src"
                                    includeClosed = false
                                    limit = 50 }
                        ))
                        "cap and relative workdir"

                    for arguments, field in
                        [ """{"action":"search"}""", "query"
                          """{"action":"search","query":" \t"}""", "query"
                          """{"action":"search","query":true}""", "query"
                          """{"action":"search","query":"text","session_id":"other"}""", "session_id"
                          """{"action":"search","query":"text","message_id":"other"}""", "message_id"
                          """{"action":"search","query":"text","offset":1}""", "offset"
                          """{"action":"search","query":"text","workdir":" "}""", "workdir"
                          """{"action":"search","query":"text","include_closed":"false"}""", "include_closed"
                          """{"action":"search","query":"text","limit":0}""", "limit" ] do
                        match parse arguments with
                        | Ok request -> failtestf "Expected a failure for %s, got %A." arguments request
                        | Error reason -> Expect.stringContains reason ("'" + field + "'") arguments

                    Expect.equal
                        (parse """{"action":"unknown"}""")
                        (Error "session_history requires 'action' to be 'list', 'search', 'inspect', or 'read'.")
                        "invalid actions list every valid action"

                testCase "history rejects invalid filters and conflicting selections"
                <| fun () ->
                    let parse = SessionHistory.parse historySession

                    for arguments, field in
                        [ """{"action":"search","query":"x","kinds":[]}""", "kinds"
                          """{"action":"read","kinds":["user","user"]}""", "kinds"
                          """{"action":"read","kinds":["bogus"]}""", "kinds"
                          """{"action":"read","kinds":[5]}""", "kinds"
                          """{"action":"read","around":0}""", "message_id"
                          """{"action":"read","message_id":"a","around":51}""", "around"
                          """{"action":"read","message_id":"a","around":-1}""", "around"
                          """{"action":"read","message_id":"a","query":"x"}""", "query"
                          """{"action":"read","message_id":"a","errors_only":false}""", "errors_only"
                          """{"action":"read","compact":1}""", "compact"
                          """{"action":"read","active_branch_only":1}""", "active_branch_only"
                          """{"action":"list","roots_only":"yes"}""", "roots_only"
                          """{"action":"read","errors_only":0}""", "errors_only"
                          """{"action":"list","since":"2026-01-02T00:00:00Z","until":"2026-01-01T00:00:00Z"}""", "since"
                          """{"action":"list","since":"01/02/2026"}""", "since"
                          """{"action":"search","query":"x","until":" "}""", "until"
                          """{"action":"inspect","compact":true}""", "compact" ] do
                        match parse arguments with
                        | Ok _ -> failtest arguments
                        | Error reason -> Expect.stringContains reason field arguments

                testCase "a compact transcript preserves all 2000 headers and safe previews"
                <| fun () ->
                    let long = String('x', 239) + "😀" + String('y', 9)
                    let messages = [ for i in 1..2000 -> message (string i) None (user long) ]
                    let skeleton = Transcript.formatMessages true None messages
                    Expect.equal (skeleton.Split("### [").Length - 1) 2000 "every header"

                    Expect.stringContains
                        skeleton
                        "… [11 chars omitted; read message_id=2000 for full content]"
                        "exact UTF-16 omission"

                    System.Text.UTF8Encoding(false, true).GetByteCount skeleton |> ignore

                    let options =
                        match SessionHistory.parse historySession """{"action":"read","compact":true}""" with
                        | Ok(SessionHistory.Request.Read options) -> options
                        | other -> failtestf "Expected compact options, got %A" other

                    let page =
                        SessionHistory.formatRead 1_000_000 options messages
                        |> Result.defaultWith failtest

                    Expect.stringContains
                        page
                        "### [2000] user"
                        "a sufficient character budget fits a single compact page"

                    let bounded =
                        SessionHistory.formatRead 2_000 options messages |> Result.defaultWith failtest

                    Expect.isLessThanOrEqual bounded.Length 2_000 "small budgets still hold"
                    Expect.stringContains bounded "Continue with offset" "compact pages resume"

                testCase "inspection caps the tree at 100 descendants even with character space left"
                <| fun () ->
                    let children =
                        [ for i in 1..101 ->
                              1,
                              { historySession with
                                  id = SessionId(string i) },
                              SessionState.Idle ]

                    let inspect children =
                        SessionHistory.formatInspect
                            100_000
                            historySession
                            SessionState.Idle
                            (0L, 0L)
                            0L
                            100L
                            children
                            []

                    let full = inspect children
                    Expect.stringContains full "  session_id=100 " "last included child"
                    Expect.isFalse (full.Contains("  session_id=101 ", StringComparison.Ordinal)) "first omitted child"
                    Expect.stringContains full "More descendants omitted after 100" "count cap noted"

                    Expect.isFalse
                        ((inspect children[..99]).Contains("omitted", StringComparison.Ordinal))
                        "exactly 100 fit"

                testCase "history read pages resume at the first line outside the character budget"
                <| fun () ->
                    let maxChars = 30_000

                    let body =
                        [ for index in 1..6 -> $"needle %d{index} " + String('x', 7_100) ]
                        |> String.concat "\n"

                    let source = message "paged" None (user body)
                    let lines = (Loop.formatTranscript [ source ]).Split '\n'
                    let header = "Showing 1 matching messages of 1:"

                    let rec read offset =
                        let page =
                            SessionHistory.formatRead
                                maxChars
                                { readOptions with
                                    selection =
                                        SessionHistory.ReadSelection.Filtered { filters with query = Some "needle" }
                                    offset = offset }
                                [ source ]
                            |> Result.defaultWith failtest

                        Expect.isLessThanOrEqual page.Length maxChars "page including header and footer"

                        let lines = page.Split '\n'
                        Expect.equal lines[0] header "query header is repeated"
                        let last = Array.last lines
                        let prefix = "(More lines follow. Continue with offset "

                        if last.StartsWith(prefix, StringComparison.Ordinal) then
                            let next =
                                Int64.Parse(last.Substring(prefix.Length, last.Length - prefix.Length - 2))

                            let numbered = lines[1 .. lines.Length - 2] |> Array.toList
                            Expect.equal next (offset + int64 numbered.Length) "offset advances through emitted lines"
                            Expect.isGreaterThan next offset "each page advances"
                            numbered @ read next
                        else
                            lines[1..] |> Array.toList

                    Expect.equal
                        (read 1L)
                        (lines
                         |> Array.mapi (fun index line -> $"%d{index + 1}\t%s{line}")
                         |> Array.toList)
                        "every original line appears once, in order"

                testCase "history read truncates a gigantic first line at a surrogate boundary and advances"
                <| fun () ->
                    let maxChars = 200
                    let marker = "… [line truncated to character limit]"
                    let footer = "\n(More lines follow. Continue with offset 3.)"

                    let beforePair = maxChars - 2 - marker.Length - footer.Length - 1

                    let prefix = String('x', beforePair)

                    let source =
                        message "giant" None (user (prefix + "😀" + String('x', 500_000) + "\nlast line"))

                    let read offset =
                        SessionHistory.formatRead maxChars { readOptions with offset = offset } [ source ]
                        |> Result.defaultWith failtest

                    let text = read 2L
                    Expect.isLessThanOrEqual text.Length maxChars "oversized line is bounded"
                    Expect.equal text ("2\t" + prefix + marker + footer) "surrogate pair is excluded in full"
                    Expect.equal (read 3L) "3\tlast line" "continues after the truncated line"

                testCase "list, inspect, and search bound the output at complete entries or lines"
                <| fun () ->
                    let maxChars = 30_000

                    let sessions =
                        [ for index in 1..50 ->
                              { historySession with
                                  id = SessionId(string index)
                                  settings =
                                      { settings with
                                          directory = "/work/" + String('d', 2_000) }
                                  title = Some(String('t', 200)) } ]

                    let summaries =
                        sessions
                        |> List.map (fun session ->
                            { session = session
                              firstUserParts = Some [ Part.Text "example input" ]
                              lastActivityAt = session.createdAt
                              unfinishedTasks = [] })

                    let listed =
                        SessionHistory.formatList
                            maxChars
                            session
                            Set.empty
                            { query = None
                              workdir = None
                              includeClosed = true
                              rootsOnly = false
                              since = None
                              until = None
                              limit = 100 }
                            summaries

                    let inspected =
                        SessionHistory.formatInspect
                            8_000
                            historySession
                            SessionState.Idle
                            (0L, 0L)
                            0L
                            100_000L
                            (sessions
                             |> List.replicate 4
                             |> List.concat
                             |> List.map (fun child -> 1, child, SessionState.Idle))
                            []

                    let source = message "matching" None (user "example input")
                    let hits = sessions |> List.map (fun session -> session, source, "example input")
                    let searched = SessionHistory.formatSearch maxChars session hits false

                    for text, footer in
                        [ listed, "(Session list truncated to character limit.)"
                          inspected, "(Session inspection truncated to character limit.)"
                          searched, "(More matches exist." ] do
                        Expect.isLessThanOrEqual text.Length maxChars "bounded output with note"
                        Expect.stringStarts (text.Split '\n' |> Array.last) footer "truncation note is a complete line"

                    let listLines = listed.Split '\n'
                    Expect.equal ((listLines.Length - 1) % 4) 0 "list preserves complete entries"
                    Expect.equal listLines[listLines.Length - 2] "  preview=example input" "last entry has its preview"

                    Expect.stringEnds
                        (inspected.Split '\n' |> Array.item (inspected.Split('\n').Length - 2))
                        "…"
                        "last child line ends with its complete clipped title"

                    let searchLines = searched.Split '\n'
                    Expect.equal ((searchLines.Length - 1) % 3) 0 "search preserves complete hits"
                    Expect.equal searchLines[searchLines.Length - 2] "  match=example input" "last hit has its snippet"

                    let hugeSession =
                        { historySession with
                            settings =
                                { settings with
                                    directory = String('x', 500_000) } }

                    let first =
                        SessionHistory.formatSearch maxChars session [ hugeSession, source, "example input" ] true

                    Expect.isLessThanOrEqual first.Length maxChars "an oversized first hit is bounded"

                    Expect.stringStarts
                        first
                        "session_id=s (current) message_id=matching at="
                        "the first hit keeps its IDs"

                    Expect.stringContains
                        first
                        "\n  match=example input\n(More matches exist."
                        "the first hit and footer remain complete"

                    Expect.equal
                        (SessionHistory.formatSearch maxChars session [] false)
                        "No matching messages found."
                        "empty search"

                testCase "history formatters bound headers, footers, and empty responses on small budgets"
                <| fun () ->
                    let body = "needle " + String('x', 500) + "\nlast line"
                    let source = message "small-budget" None (user body)
                    let log = [ source ]

                    let summary =
                        { session = historySession
                          firstUserParts = Some [ Part.Text body ]
                          lastActivityAt = historySession.createdAt
                          unfinishedTasks = [] }

                    let listOptions: SessionHistory.ListOptions =
                        { query = None
                          workdir = None
                          includeClosed = true
                          rootsOnly = false
                          since = None
                          until = None
                          limit = 20 }

                    let second =
                        { summary with
                            session =
                                { historySession with
                                    id = SessionId "second" } }

                    let limited =
                        SessionHistory.formatList
                            30_000
                            session
                            Set.empty
                            { listOptions with limit = 1 }
                            [ summary; second ]

                    Expect.stringContains limited "More Sessions matched" "a count limit is visible"
                    Expect.isFalse (limited.Contains "session_id=second") "only the requested number are shown"

                    let read maxChars options log =
                        SessionHistory.formatRead maxChars options log |> Result.defaultWith failtest

                    let matching =
                        { readOptions with
                            selection = SessionHistory.ReadSelection.Filtered { filters with query = Some "needle" } }

                    for maxChars in [ Int32.MinValue; 0; 1; 40; 60; 200; 1_000 ] do
                        for text, description in
                            [ SessionHistory.formatList maxChars session Set.empty listOptions [ summary ], "list"
                              SessionHistory.formatList maxChars session Set.empty listOptions [], "empty list"
                              SessionHistory.formatSearch maxChars session [ historySession, source, body ] true,
                              "search"
                              SessionHistory.formatSearch maxChars session [] false, "empty search"
                              SessionHistory.formatInspect
                                  maxChars
                                  historySession
                                  SessionState.Idle
                                  (1L, 0L)
                                  0L
                                  100L
                                  []
                                  [],
                              "inspect"
                              read maxChars matching log, "query read with continuation"
                              read maxChars { matching with offset = 100L } log, "read past the last line"
                              read maxChars matching [], "empty read" ] do
                            Expect.isLessThanOrEqual text.Length (max 0 maxChars) $"%s{description} at %d{maxChars}"

                    Expect.equal
                        (SessionHistory.boundOutcome 1 (Outcome.Failed "😀x"))
                        (Outcome.Failed "")
                        "a one-character budget does not split a surrogate pair"

                testCase "history search matches rendered punctuation, failures, and CJK with safe snippets"
                <| fun () ->
                    let filler = String.replicate 200 "😀"

                    let reason =
                        filler
                        + "\tSocketException (13)\n例外：原因"
                        + filler
                        + " SocketException (13) second"

                    let source =
                        message "failed" None (MessageBody.Result("call", TaskReply.Finished(Outcome.Failed reason)))

                    let snippet =
                        SessionHistory.tryMatchMessage "socketexception (13)" source
                        |> Option.defaultWith (fun () -> failtest "Expected punctuation and case-insensitive match.")

                    Expect.stringStarts snippet "…" "omitted prefix"
                    Expect.stringEnds snippet "…" "omitted suffix"
                    Expect.isLessThanOrEqual snippet.Length 240 "snippet limit includes ellipses"

                    Expect.stringContains
                        snippet
                        " SocketException (13) 例外：原因"
                        "first hit preserves visible text on one line"

                    System.Text.UTF8Encoding(false, true).GetByteCount snippet |> ignore
                    Expect.isSome (SessionHistory.tryMatchMessage "例外：原因" source) "CJK and exact punctuation"
                    Expect.isSome (SessionHistory.tryMatchMessage "[failed]" source) "rendered outcome label"

                    let serialized = Json.write source.body

                    for query in [ "\"Failed\""; "\\u4F8B"; "\\tSocketException" ] do
                        Expect.stringContains serialized query "the raw JSON contains the query"
                        Expect.isNone (SessionHistory.tryMatchMessage query source) query

                    Expect.isNone (SessionHistory.tryMatchMessage "SocketException (14)" source) "literal punctuation"

                testCase "session history returns at most 50 tasks and prioritizes unfinished tasks"
                <| fun () ->
                    let taskRecord index state time =
                        { id = TaskId(string index)
                          session = session
                          turn = MessageId "issuing-turn"
                          callId = string index
                          name = "test"
                          arguments = "{}"
                          state = state
                          output = FileRef "output"
                          startedAt = None
                          finishedAt = time }

                    let finished =
                        [ for index in 1..60 ->
                              taskRecord
                                  index
                                  (TaskState.Done Outcome.Cancelled)
                                  (Some(DateTimeOffset.UnixEpoch.AddSeconds(float index))) ]

                    let undated = taskRecord 0 (TaskState.Done(Outcome.Denied "blocked")) None
                    let pending = taskRecord 61 TaskState.Pending None
                    let selected = SessionHistory.recentTasks (undated :: finished @ [ pending ])

                    Expect.equal
                        (selected |> List.map _.id)
                        ([ 61..-1..12 ] |> List.map (string >> TaskId))
                        "unfinished first, then the latest 49 finished tasks"

                testCase "offered tools are sorted by ordinal name after selection and depth checks"
                <| fun () ->
                    let spec name : ToolSpec =
                        { name = name
                          description = ""
                          schema = "{}" }

                    let chosen =
                        { settings with
                            tools = Set.ofList [ "agent"; "A"; "a"; "z"; "é" ] }

                    let builtins = [ spec "agent"; spec "z" ]
                    let adapters = [ spec "é"; spec "a"; spec "omitted"; spec "A" ]

                    let names builtins adapters =
                        Loop.offered 2 2 builtins adapters chosen |> List.map _.name

                    Expect.equal (names builtins adapters) [ "A"; "a"; "z"; "é" ] "ordinal order"

                    Expect.equal
                        (names (List.rev builtins) (List.rev adapters))
                        (names builtins adapters)
                        "input order independent"

                testCase "recent files use valid path strings and the last mention of each path"
                <| fun () ->
                    let call name arguments : ToolCall =
                        { id = name
                          name = name
                          arguments = arguments }

                    let turn id calls =
                        match assistant 0L "" with
                        | MessageBody.Assistant assistant ->
                            message id None (MessageBody.Assistant { assistant with calls = calls })
                        | _ -> failtest "expected an assistant turn"

                    let path =
                        [ turn "a" [ call "read" """{"path":"one"}"""; call "write" """{"path":"two"}""" ]
                          turn
                              "b"
                              [ call "edit" """{"path":"one"}"""
                                call "read" """{"path":"three"}"""
                                call "write" """{"path":" "}"""
                                call "edit" """{"path":3}"""
                                call "read" "{"
                                call "shell" """{"path":"ignore"}""" ] ]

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

                    Expect.equal (Loop.recentTouchedFiles 2 target path) [ "three"; "one" ] "limit after deduplication" ] ]
