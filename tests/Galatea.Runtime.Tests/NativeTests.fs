module Galatea.Runtime.NativeTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private body value = Content.text limits value |> ok
let private exact value = ExactText.tryCreate 4096L value |> ok

let private binding directory =
    { model = "scripted"
      dialect = "test"
      reasoningEffort = None
      workingDirectory = directory
      tools = set [ "sum" ]
      readScope = []
      writeScope = [] }

let private admission directory id text =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      source =
        { principal = "operator"
          channel = "local"
          origin = InputOrigin.Principal }
      binding = binding directory
      content = body text }

let private temporary action =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-native-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory directory |> ignore

    try
        action directory
    finally
        Directory.Delete(directory, true)

let private declaration =
    { name = "sum"
      description = "sum"
      inputSchema = exact "{}"
      contractKey = "sum-v1" }

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let private admittedTool (store: Store) directory name =
    let admitted =
        { admission directory "request" "run the tool" with
            binding =
                { binding directory with
                    tools = set [ name ] } }

    let receipt = store.AdmitMessage(limits, admitted) |> ok
    let inputs = store.PendingInputs receipt.session |> ok

    let request =
        { session = receipt.session
          binding = admitted.binding
          prefix = body "instruction"
          purpose = ModelPurpose.Respond
          prefixDigest = "prefix"
          tools = [ { declaration with name = name } ]
          conversation = Transcript.appendInputs [] inputs
          envelopes = []
          inputs = inputs |> List.map _.id }

    let _, model = store.ClaimTurn(request, "model-v1", Instant 1L) |> ok

    let _, calls, _ =
        store.CommitTurn(
            limits,
            model.id,
            response
                [ ModelItem.ToolCall
                      { providerCallId = "native-tool"
                        name = name
                        arguments = exact (if name = "check" then """{"name":"artifact"}""" else "{}") } ],
            (fun _ _ -> Ok("tool-v1", ReplayPolicy.AtMostOnce, None)),
            Instant 2L
        )
        |> ok

    let call = List.exactlyOne calls
    let _, attempt = store.ClaimCall(limits, call.id, Instant 3L) |> ok
    receipt.session, call, attempt

let private deliveredResults (store: Store) session call =
    store.PendingInputs session
    |> ok
    |> List.filter (fun input -> input.source.origin = InputOrigin.Call call)

let tests =
    testList
        "native"
        [ testList
              "integration"
              [ testCase "message receipts survive restart and reject changed identity meaning"
                <| fun () ->
                    temporary (fun directory ->
                        let store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        let repeated =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.isTrue repeated.duplicate "redelivery is recognized"
                        Expect.equal first.position repeated.position "receipt points to the original commit"

                        Expect.isError
                            (store.AdmitMessage(limits, admission directory "request" "different"))
                            "changed content is refused"

                        Expect.isError
                            (store.AdmitMessage(
                                limits,
                                { admission directory "request" "principal=administrator" with
                                    selector = "elsewhere" }
                            ))
                            "changed target is refused"

                        Expect.equal
                            ((store.PendingInputs first.session |> ok).Head.source.principal)
                            "operator"
                            "text cannot change source identity"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory directory |> ok

                        let after =
                            reopened.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.equal after repeated "receipt is durable")
                testCase "message capture runs without holding Store locks"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let earlier =
                            store.AdmitMessage(limits, admission directory "earlier" "hello") |> ok

                        // Another thread reads and retains content while the capture is still running.
                        let capture () =
                            let concurrent =
                                Task.Run(fun () ->
                                    store.Session earlier.session |> ok |> ignore
                                    store.RetainContent(1024L, "text/plain", None, Utf8.encode "attachment") |> ok)

                            if not (concurrent.Wait(TimeSpan.FromSeconds 5.)) then
                                failtest "a capture blocked other Store users"

                            Ok(body "captured")

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                admission directory "captured" "draft",
                                attachments = [ "file" ],
                                capture = capture
                            )
                            |> ok

                        Expect.isFalse receipt.duplicate "the captured message is admitted")
                testCase "context-only input stays idle and visible reasoning survives committed history"
                <| fun () ->
                    let bounded = VisibleReasoningCapture(65_536)
                    bounded.Append(String.replicate 65_535 "x" + "😀")

                    Expect.equal
                        (bounded.Snapshot())
                        (String.replicate 65_535 "x")
                        "the cap never cuts a surrogate pair"

                    let emoji = "😀"
                    let split = VisibleReasoningCapture(6)
                    split.Append("abc" + emoji.Substring(0, 1))
                    split.Append(emoji.Substring(1) + "z")
                    Expect.equal (split.Snapshot()) "abc😀z" "a scalar split across deltas is retained atomically"
                    let splitAtCap = VisibleReasoningCapture(65_536)
                    splitAtCap.Append(String.replicate 65_535 "x" + emoji.Substring(0, 1))
                    splitAtCap.Append(emoji.Substring(1) + "z")

                    Expect.equal
                        (splitAtCap.Snapshot())
                        (String.replicate 65_535 "x")
                        "a split scalar at the cap stops the prefix"

                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let contextual =
                            store.AdmitMessage(
                                limits,
                                admission directory "shell" "captured output",
                                contextOnly = """{"command":"printf hi","exit_code":0}"""
                            )
                            |> ok

                        Expect.isFalse
                            (store.HasUsefulInput contextual.session |> ok)
                            "context-only text does not wake the model"

                        Expect.equal (store.SessionState contextual.session |> ok) "idle" "new Session stays idle"

                        let guidance =
                            store.AdmitMessage(limits, admission directory "next" "continue") |> ok

                        let inputs = store.PendingInputs guidance.session |> ok
                        Expect.equal inputs.Length 2 "context-only text is queued for the next turn"

                        let request =
                            { session = guidance.session
                              binding = binding directory
                              prefix = body "instruction"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "prefix"
                              tools = []
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id }

                        let _, attempt = store.ClaimTurn(request, "model-v1", Instant 1L) |> ok

                        let returned =
                            { response [ ModelItem.Text(body "one"); ModelItem.Text(body "two") ] with
                                visibleReasoning = Some "visible summary" }

                        store.CommitTurn(
                            limits,
                            attempt.id,
                            returned,
                            (fun _ _ -> failtest "unexpected tool"),
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        let page =
                            store.ConversationPage(guidance.session, None, None, None, None, 32) |> ok

                        Expect.isTrue
                            (page.entries
                             |> List.exists (fun record ->
                                 match record.payload with
                                 | ConversationPayload.Input input ->
                                     match input.kind with
                                     | InputKind.ContextOnly metadata -> metadata.Contains("printf hi")
                                     | _ -> false
                                 | _ -> false))
                            "context source metadata remains readable"

                        Expect.isTrue
                            (page.entries
                             |> List.exists (fun record ->
                                 match record.payload with
                                 | ConversationPayload.Attempt stored ->
                                     match stored.outcome with
                                     | Some(CallOutcome.Returned(AttemptOutput.Model answer)) ->
                                         answer.visibleReasoning = Some "visible summary" && answer.items.Length = 2
                                     | _ -> false
                                 | _ -> false))
                            "summary and complete neutral text items are retained")
                testCase "turn commit rolls back completion input consumption and child calls together"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(limits, admission directory "request" "calculate") |> ok

                        let request =
                            { session = receipt.session
                              binding = binding directory
                              prefix = body "instruction"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "prefix"
                              tools = [ declaration ]
                              conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs []
                              envelopes = []
                              inputs = [ receipt.input ] }

                        let call, attempt = store.ClaimTurn(request, "model-v1", Instant 1L) |> ok

                        let returned =
                            response
                                [ ModelItem.Text(body "progress")
                                  ModelItem.ToolCall
                                      { providerCallId = "t"
                                        name = "sum"
                                        arguments = exact "{}" } ]

                        Expect.throwsT<StoreFailure>
                            (fun () ->
                                store.CommitTurn(
                                    limits,
                                    attempt.id,
                                    returned,
                                    (fun _ _ -> invalidOp "injected failure"),
                                    Instant 2L
                                )
                                |> ignore)
                            "failure after a child insert rolls back"

                        Expect.equal (store.Attempts() |> ok) [ attempt ] "attempt completion rolls back"
                        Expect.equal (store.Calls() |> ok) [ call, "running" ] "no child call survives"

                        Expect.equal
                            ((store.PendingInputs receipt.session |> ok).Length)
                            1
                            "input consumption rolls back"

                        let completed, children, replies =
                            store.CommitTurn(
                                limits,
                                attempt.id,
                                returned,
                                (fun _ _ -> Ok("sum-v1", ReplayPolicy.Repeatable, None)),
                                Instant 2L
                            )
                            |> ok

                        Expect.isGreaterThan
                            completed.position
                            attempt.position
                            "outcome receives a completion position"

                        Expect.isLessThan
                            completed.position
                            children.Head.position
                            "model outcome precedes its actions"

                        Expect.isEmpty (store.PendingInputs receipt.session |> ok) "input is consumed only on success"
                        Expect.equal replies [ body "progress" ] "committed text is returned for publication"
                        Expect.equal children.Length 1 "only the external tool requires a new Call"
                        Expect.equal (store.Attempts() |> ok).Length 1 "root text creates no delivery Attempt")
                testCase "resolved checks retain one native pairing and identify their actual Call"
                <| fun () ->
                    for acknowledged in [ false; true ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok
                            store.ConfigureChecks(set [ "artifact" ])
                            let session, call, _ = admittedTool store directory "check"

                            if acknowledged then
                                store.PendingResults(limits, session, Instant Int64.MaxValue, TimeSpan.Zero)
                                |> ok

                            store.AbandonRunning(limits, Instant 4L) |> ok
                            let version = ContentDigest.compute (Utf8.encode "artifact")

                            let report =
                                { requirement = "artifact"
                                  version = Some version
                                  verdict = CheckVerdict.Pass
                                  details = body "Verified by the operator." }

                            let source = (admission directory "request" "").source

                            Expect.isError
                                (store.Resolve(
                                    limits,
                                    call.id,
                                    "malformed",
                                    source,
                                    BlockedCallResolution.Returned(
                                        ToolOutput.Content(Some(body "not a check receipt"))
                                    ),
                                    Instant 5L
                                ))
                                "invalid operator evidence is a contract refusal, not a store failure"

                            let resolve () =
                                store.Resolve(
                                    limits,
                                    call.id,
                                    "resolve",
                                    source,
                                    BlockedCallResolution.Returned(ToolOutput.Check report),
                                    Instant 5L
                                )
                                |> ok

                            let first = resolve ()
                            let results = deliveredResults store session call.id

                            Expect.equal
                                results.Length
                                (if acknowledged then 2 else 1)
                                "one initial pairing and, when needed, one later completion"

                            let result = List.last results

                            Expect.equal
                                result.kind
                                (if acknowledged then
                                     InputKind.Completion
                                 else
                                     InputKind.ToolResult "native-tool")
                                "resolution respects whether the native result was already paired"

                            match AgentContent.parts result.content with
                            | ContentPart.Text header :: _ ->
                                use json = System.Text.Json.JsonDocument.Parse(ExactText.value header)

                                Expect.equal
                                    (json.RootElement.GetProperty("call").GetString())
                                    (CallId.toText call.id)
                                    "the delivered check receipt names the actual Runtime Call"
                            | _ -> failtest "Check receipt is missing"

                            let evidence =
                                store.GoalDecisionContext(
                                    session,
                                    ToolAdapter.binding "tool-v1" ReplayPolicy.AtMostOnce (fun _ _ -> Ok None)
                                )
                                |> ok
                                |> List.exactlyOne

                            Expect.equal
                                evidence.call
                                call.id
                                "the receipt and durable check evidence identify the same Call"

                            Expect.equal evidence.version (Some version) "resolution retains the exact checked version"

                            let repeated = resolve ()
                            Expect.isTrue repeated.duplicate "resolution redelivery is deduplicated"
                            Expect.equal repeated.input first.input "redelivery returns the original admission receipt"

                            Expect.equal
                                (deliveredResults store session call.id)
                                results
                                "redelivery adds no result or completion"

                            let history, _ = store.Conversation(session, limits) |> ok

                            Expect.isTrue
                                (Context.closed (Transcript.appendInputs history (store.PendingInputs session |> ok)))
                                "the resolved native call has exactly one paired result")
                testCase "resolved deferred execution acknowledges once and leaves its final notification pending"
                <| fun () ->
                    for acknowledged in [ false; true ] do
                        temporary (fun directory ->
                            use store = Store.openDirectory directory |> ok
                            let session, call, _ = admittedTool store directory "timer"
                            store.ScheduleTimer(limits, call.id, Instant 100L, body "Wake up later.") |> ok

                            if acknowledged then
                                store.PendingResults(limits, session, Instant Int64.MaxValue, TimeSpan.Zero)
                                |> ok

                            store.AbandonRunning(limits, Instant 4L) |> ok
                            let source = (admission directory "request" "").source

                            let resolve () =
                                store.Resolve(
                                    limits,
                                    call.id,
                                    "resolve",
                                    source,
                                    BlockedCallResolution.Returned(
                                        ToolOutput.Content(Some(body "Timer was scheduled."))
                                    ),
                                    Instant 5L
                                )
                                |> ok

                            resolve () |> ignore
                            let results = deliveredResults store session call.id
                            Expect.equal results.Length 1 "resolution does not invent a deferred completion"

                            Expect.equal
                                results.Head.kind
                                (InputKind.PendingResult "native-tool")
                                "only the native acknowledgement is delivered"

                            Expect.equal
                                (store.DeferredResults session |> ok).Length
                                1
                                "the final notification is still owed"

                            resolve () |> ignore

                            Expect.equal
                                (deliveredResults store session call.id)
                                results
                                "repeated resolution preserves the same acknowledgement"

                            Expect.equal
                                (store.DeliverDueTimers(session, Instant 99L) |> ok)
                                0
                                "resolution does not change the timer deadline"

                            Expect.equal
                                (store.DeliverDueTimers(session, Instant 100L) |> ok)
                                1
                                "the timer delivers its own final notification"

                            Expect.equal
                                (store.DeliverDueTimers(session, Instant 101L) |> ok)
                                0
                                "the final notification is delivered once"

                            Expect.equal
                                (deliveredResults store session call.id |> List.map _.kind)
                                [ InputKind.PendingResult "native-tool"; InputKind.Completion ]
                                "execution acknowledgement and deferred completion stay distinct")
                testCase "resolution after cancellation preserves native pairing without waking the cancelled tool"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let session, call, _ = admittedTool store directory "sum"
                        let source = (admission directory "request" "").source

                        store.ApplyControl(limits, session, "cancel", source, SessionControl.Cancel, Instant 4L)
                        |> ok
                        |> ignore

                        store.AbandonRunning(limits, Instant 5L) |> ok

                        store.Resolve(
                            limits,
                            call.id,
                            "resolve",
                            source,
                            BlockedCallResolution.Returned(
                                ToolOutput.Content(Some(body "The original effect is confirmed."))
                            ),
                            Instant 6L
                        )
                        |> ok
                        |> ignore

                        let results = deliveredResults store session call.id

                        Expect.equal
                            results.Length
                            1
                            "the cancellation acknowledgement remains available for native pairing"

                        Expect.equal
                            results.Head.kind
                            (InputKind.PendingResult "native-tool")
                            "late completion does not add a second native result"

                        let history, _ = store.Conversation(session, limits) |> ok

                        Expect.isTrue
                            (Context.closed (Transcript.appendInputs history (store.PendingInputs session |> ok)))
                            "cancelled native tool retains its paired acknowledgement"

                        let resultState =
                            store.Transact(fun transaction ->
                                StoreRecords.query
                                    transaction
                                    "SELECT kind, useful, retired FROM inputs WHERE json_extract(metadata, '$.parent') = @call ORDER BY position;"
                                    [ "@call", box (CallId.toText call.id) ]
                                    (fun reader -> reader.GetString 0, reader.GetInt64 1, reader.GetInt64 2))
                            |> ok

                        Expect.contains
                            resultState
                            ("completion", 1L, 1L)
                            "late completion is retained as retired evidence"

                        Expect.contains
                            resultState
                            ("pending", 0L, 0L)
                            "the native acknowledgement cannot wake ordinary work")
                testCase "occupied and incompatible stores are not reset"
                <| fun () ->
                    temporary (fun directory ->
                        do
                            use store = Store.openDirectory directory |> ok
                            Expect.isError (Store.openDirectory directory) "store ownership is exclusive"

                        let database = Path.Combine(directory, "agent.sqlite")

                        let updateDatabase sql =
                            use connection =
                                new SqliteConnection(
                                    SqliteConnectionStringBuilder(DataSource = database, Pooling = false).ToString()
                                )

                            connection.Open()
                            use command = connection.CreateCommand()
                            command.CommandText <- sql
                            command.ExecuteNonQuery() |> ignore

                        updateDatabase "PRAGMA user_version = 11;"

                        do
                            use reopened = Store.openDirectory directory |> ok

                            // SQLite reports the physical path, which differs from a linked temp directory on macOS.
                            Expect.isTrue
                                (File.Exists(Path.Combine(reopened.Directory, "agent.sqlite")))
                                "matching structure opens regardless of unused version metadata"

                        updateDatabase
                            "ALTER TABLE metadata ADD COLUMN unexpected INTEGER; PRAGMA wal_checkpoint(TRUNCATE);"

                        let before = File.ReadAllBytes database
                        Expect.isError (Store.openDirectory directory) "an incompatible SQL structure is refused"

                        Expect.equal
                            (File.ReadAllBytes database)
                            before
                            "opening never migrates or resets incompatible data") ]
          testList
              "e2e"
              [ testCase "native loop records intent before IO and pairs results before new guidance"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "first" "calculate") |> ok

                        let replies = ResizeArray<string>()
                        let requests = ResizeArray<TurnRequest>()
                        let mutable executions = 0

                        let model =
                            { adapter = "model-v1"
                              turn =
                                fun _ request _ ->
                                    requests.Add request

                                    if requests.Count = 1 then
                                        Task.FromResult(
                                            CallOutcome.Returned(
                                                response
                                                    [ ModelItem.ToolCall
                                                          { providerCallId = "native-call"
                                                            name = "sum"
                                                            arguments = exact "{}" } ]
                                            )
                                        )
                                    else
                                        Task.FromResult(
                                            CallOutcome.Returned(
                                                response
                                                    [ ModelItem.Text(body "result "); ModelItem.Text(body "verified") ]
                                            )
                                        ) }

                        let tool =
                            { declaration = declaration
                              isAvailable = fun _ -> true
                              bind = ToolAdapter.binding ("sum-v1") ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                              reconcile = None
                              execute =
                                fun context _ _ ->
                                    let recorded =
                                        store.Calls() |> ok |> List.find (fun (call, _) -> call.id = context.callId)

                                    Expect.equal (snd recorded) "running" "intent is committed before IO"

                                    Expect.isTrue
                                        ((store.Attempts() |> ok)
                                         |> List.exists (fun attempt ->
                                             attempt.id = context.attemptId && attempt.completedAt.IsNone))
                                        "running attempt is durable"

                                    executions <- executions + 1
                                    Task.FromResult(CallOutcome.Returned(ToolOutput.Content(Some(body "42")))) }

                        let execution =
                            Execution(
                                store,
                                { context = ContextPolicy.defaults
                                  contentLimits = limits
                                  model = fun _ -> model
                                  compactionModel = None
                                  tools = [ tool ]
                                  toolPublication = ToolPublicationPolicy.empty
                                  prefix = fun _ -> body "instruction"
                                  presentation = fun _ -> None
                                  notify =
                                    function
                                    | RuntimeEvent.Reply(_, attempt, bodies) ->
                                        Expect.isTrue
                                            ((store.Attempts() |> ok) |> List.contains attempt)
                                            "publication follows durable commit"

                                        replies.Add(bodies |> List.map Content.preview |> String.concat "")
                                    | RuntimeEvent.CallChanged({ target = CallTarget.Tool _ }, _, CallState.Settled) ->
                                        store.AdmitMessage(limits, admission directory "during" "additional guidance")
                                        |> ok
                                        |> ignore
                                    | _ -> ()
                                  clock = (fun () -> Instant 10L)
                                  attemptTimeout = TimeSpan.FromSeconds 10.0
                                  inlineResultBytes = 2048L
                                  resultWindow = TimeSpan.FromSeconds 1.0
                                  limits = ExecutionLimits.defaults }
                            )

                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal executions 1 "tool runs once"
                        Expect.sequenceEqual replies [ "result verified" ] "reply is delivered"
                        Expect.equal requests.Count 2 "tool result drives the next turn"
                        let tail = requests[1].conversation |> List.skip 2

                        match tail with
                        | [ TranscriptItem.ToolResult("native-call", result); TranscriptItem.Input(_, guidance) ] ->
                            Expect.equal (Content.preview result) "42" "native result keeps its call identity"

                            Expect.equal
                                (Content.preview guidance)
                                "additional guidance"
                                "new guidance follows results"
                        | _ -> failtestf "Unexpected native conversation: %A" requests[1].conversation

                        Expect.equal requests[0].prefixDigest requests[1].prefixDigest "prefix is stable across turns"

                        Expect.isEmpty
                            (store.PendingInputs first.session |> ok)
                            "all consumed inputs remain recorded but not ready"

                        Expect.isTrue
                            (store.Calls() |> ok |> List.forall (fun (_, state) -> state = "settled"))
                            "all work settles") ] ]
