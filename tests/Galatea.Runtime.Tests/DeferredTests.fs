module Galatea.Runtime.DeferredTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%A" detail

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65536L
      maxReferencedBytes = 1048576L
      maxPreviewUtf8Bytes = 1024L }

let private body text = Content.text limits text |> ok
let private exact text = ExactText.tryCreate 65536L text |> ok

let private source =
    { principal = "owner"
      channel = "local"
      origin = InputOrigin.Principal }

let private temporary action =
    let root =
        Path.Combine(Path.GetTempPath(), "galatea-deferred-" + Guid.NewGuid().ToString("N"))

    try
        action root
    finally
        if Directory.Exists root then
            Directory.Delete(root, true)

let private timer (store: Store) selector identity =
    let binding =
        { model = "test"
          dialect = "test"
          reasoningEffort = None
          workingDirectory = "/tmp"
          tools = set [ "timer" ]
          readScope = []
          writeScope = [] }

    let receipt =
        store.AdmitMessage(
            limits,
            { requestId = identity
              selector = selector
              requestedWorkdir = None
              source = source
              binding = binding
              content = body "remind me" }
        )
        |> ok

    let inputs = store.PendingInputs receipt.session |> ok
    let history, envelopes = store.Conversation(receipt.session, limits) |> ok

    let declaration =
        { name = "timer"
          description = "timer"
          inputSchema = exact "{}"
          contractKey = "timer" }

    let request =
        { session = receipt.session
          purpose = ModelPurpose.Respond
          binding = binding
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = [ declaration ]
          conversation = Transcript.appendInputs history inputs
          envelopes = envelopes
          inputs = inputs |> List.map _.id }

    let _, attempt = store.ClaimTurn(request, "model", Instant 1L) |> ok

    let response =
        { items =
            [ ModelItem.ToolCall
                  { providerCallId = identity
                    name = "timer"
                    arguments = exact "{}" } ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

    let _, calls, _ =
        store.CommitTurn(
            limits,
            attempt.id,
            response,
            (fun _ _ -> Ok("timer", ReplayPolicy.Repeatable, None)),
            Instant 2L
        )
        |> ok

    let call = calls.Head
    let _, execution = store.ClaimCall(limits, call.id, Instant 3L) |> ok
    receipt.session, call, execution

let private settle (store: Store) attempt =
    store.CompleteCall(
        limits,
        attempt,
        CallOutcome.Returned(ToolOutput.Content(Some(body "pending reminder"))),
        Instant 4L
    )
    |> ok
    |> ignore

let private executionSettings =
    { context = ContextPolicy.defaults
      contentLimits = limits
      model =
        fun _ ->
            { adapter = "model"
              turn = fun _ _ _ -> failtest "No model work expected" }
      compactionModel = None
      tools = []
      toolPublication = ToolPublicationPolicy.empty
      prefix = fun _ -> body "instructions"
      presentation = fun _ -> None
      reply = fun _ _ _ _ -> failtest "No reply expected"
      notify = ignore
      clock = fun () -> Instant 10L
      attemptTimeout = TimeSpan.FromSeconds 3.
      inlineResultBytes = 4096L
      resultWindow = TimeSpan.Zero
      limits = ExecutionLimits.defaults }

let tests =
    testList
        "deferred results"
        [ testList
              "integration"
              [ testCase "host sleeps until a commit or timer deadline"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, call, attempt = timer store "main" "start"

                        let now () =
                            Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

                        let due = Instant(DateTimeOffset.UtcNow.AddSeconds(1.).ToUnixTimeMilliseconds())
                        store.ScheduleTimer(limits, call.id, due, body "wake probe") |> ok
                        settle store attempt.id

                        let gate () =
                            System.Threading.Tasks.TaskCompletionSource<unit>(
                                System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                            )

                        let visited, admitted, delivered = gate (), gate (), gate ()
                        let mutable notices = 0

                        let model =
                            { adapter = "model"
                              turn =
                                fun _ request _ ->
                                    for item in request.conversation do
                                        match item with
                                        | TranscriptItem.Input(_, content) ->
                                            let text = Content.preview content

                                            if text.Contains "new input" then
                                                admitted.TrySetResult() |> ignore

                                            if text.Contains "is due." then
                                                delivered.TrySetResult() |> ignore
                                        | _ -> ()

                                    System.Threading.Tasks.Task.FromResult(
                                        CallOutcome.Returned
                                            { items = []
                                              envelope = None
                                              visibleReasoning = None
                                              stopReason = StopReason.Natural
                                              usage = ModelUsage.unknown }
                                    ) }

                        let configuration =
                            { executionSettings with
                                clock = now
                                model = fun _ -> model
                                notify =
                                    fun event ->
                                        match event with
                                        | RuntimeEvent.SessionChanged _ ->
                                            System.Threading.Interlocked.Increment(&notices) |> ignore
                                            visited.TrySetResult() |> ignore
                                        | _ -> () }

                        let execution = Execution(store, configuration)
                        use cancel = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds 5.)
                        let running = execution.Run cancel.Token

                        let await (work: System.Threading.Tasks.Task) =
                            work.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()

                        try
                            await visited.Task
                            System.Threading.Thread.Sleep 100
                            let before = System.Threading.Volatile.Read(&notices)
                            System.Threading.Thread.Sleep 100

                            Expect.equal
                                (System.Threading.Volatile.Read(&notices))
                                before
                                "waiting has no polling notifications"

                            let binding = (store.Session session |> ok |> Option.get).binding

                            store.AdmitMessage(
                                limits,
                                { requestId = "new"
                                  selector = "main"
                                  requestedWorkdir = None
                                  source = source
                                  binding = binding
                                  content = body "new input" }
                            )
                            |> ok
                            |> ignore

                            await admitted.Task
                            await delivered.Task
                        finally
                            cancel.Cancel()
                            await running)
                testCase "host liveness includes an owed timer even when its Session is paused"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, call, attempt = timer store "main" "start"
                        store.ScheduleTimer(limits, call.id, Instant 100L, body "wake later") |> ok
                        settle store attempt.id

                        let execution = Execution(store, executionSettings)
                        Expect.isTrue execution.HasPendingWork "future timer completion remains owed"
                        Expect.isFalse execution.IsBusy "a future timer has no immediate work"

                        store.ApplyControl(limits, session, "pause", source, SessionControl.Pause, Instant 5L)
                        |> ok
                        |> ignore

                        Expect.isTrue execution.HasPendingWork "pause does not cancel a timer"

                        store.ApplyControl(limits, session, "cancel", source, SessionControl.Cancel, Instant 6L)
                        |> ok
                        |> ignore

                        Expect.isFalse execution.HasPendingWork "cancel removes the timer obligation")
                testCase "timer acknowledgement does not wake the model and due delivery survives restart exactly once"
                <| fun () ->
                    temporary (fun root ->
                        let session, call =
                            use store = Store.openDirectory root |> ok
                            let session, call, attempt = timer store "main" "start"
                            store.ScheduleTimer(limits, call.id, Instant 100L, body "time to check") |> ok
                            store.ScheduleTimer(limits, call.id, Instant 100L, body "time to check") |> ok

                            Expect.isError
                                (store.ScheduleTimer(limits, call.id, Instant 101L, body "other"))
                                "same Call cannot schedule different work"

                            settle store attempt.id

                            Expect.equal
                                (store.SessionState session |> ok)
                                "idle"
                                "pending acknowledgement is not useful input"

                            Expect.equal (store.DeliverDueTimers(session, Instant 99L) |> ok) 0 "not early"
                            session, call.id

                        use reopened = Store.openDirectory root |> ok

                        Expect.isTrue
                            (Execution(reopened, executionSettings).HasPendingWork)
                            "the owed timer keeps a restarted host alive"

                        Expect.equal (reopened.DeliverDueTimers(session, Instant 100L) |> ok) 1 "due notice commits"

                        Expect.equal
                            (reopened.DeliverDueTimers(session, Instant 200L) |> ok)
                            0
                            "notice cannot duplicate"

                        let inputs = reopened.PendingInputs session |> ok
                        Expect.equal inputs.Length 2 "one native acknowledgement and one later completion"
                        Expect.equal inputs[0].kind (InputKind.PendingResult "start") "native pair remains unique"
                        Expect.equal inputs[1].kind InputKind.Completion "later result is a sourced user item"

                        Expect.equal
                            inputs[1].source.origin
                            (InputOrigin.Call call)
                            "Call attribution survives restart"

                        Expect.stringContains
                            (Content.preview inputs[1].content)
                            "time to check"
                            "exact reminder retained"

                        Expect.equal
                            (reopened.SessionState session |> ok)
                            "runnable"
                            "due notification wakes the conversation")
                testCase "cancel boundary cancels owed timer notices"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, call, attempt = timer store "main" "start"
                        store.ScheduleTimer(limits, call.id, Instant 100L, body "old work") |> ok
                        settle store attempt.id

                        store.ApplyControl(limits, session, "cancel", source, SessionControl.Cancel, Instant 10L)
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.DeliverDueTimers(session, Instant 200L) |> ok)
                            0
                            "cancelled reminder cannot arrive"

                        Expect.isEmpty (store.DeferredResults session |> ok) "no delivery remains owed"

                        Expect.isFalse
                            (store.PendingInputs session
                             |> ok
                             |> List.exists (fun input -> input.kind = InputKind.Completion))
                            "no old result wakes new work")
                testCase "timer cancellation is idempotent and scoped to its Session"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, call, attempt = timer store "main" "start"
                        store.ScheduleTimer(limits, call.id, Instant 100L, body "old work") |> ok
                        settle store attempt.id
                        let _, outsider, _ = timer store "other" "outsider"

                        Expect.isError
                            (store.CancelTimer(outsider.id, call.id))
                            "another Session cannot cancel this reminder"

                        let _, cancel, _ = timer store "main" "cancel"
                        Expect.equal (store.CancelTimer(cancel.id, call.id) |> ok) "cancelled" "cancellation recorded"
                        Expect.equal (store.CancelTimer(cancel.id, call.id) |> ok) "cancelled" "retry preserves result"

                        Expect.equal
                            (store.DeliverDueTimers(session, Instant 200L) |> ok)
                            0
                            "cancelled reminders are not delivered")
                testCase "retention protects settled Calls and content while a timer notice is still owed"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory root |> ok
                        let session, call, attempt = timer store "main" "start"

                        let reference =
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode "deferred evidence")
                            |> ok

                        let content =
                            AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                        store.ScheduleTimer(limits, call.id, Instant 100L, content) |> ok
                        settle store attempt.id
                        let _, _, following = timer store "main" "next"
                        settle store following.id
                        let history, envelopes = store.Conversation(session, limits) |> ok
                        let inputs = store.PendingInputs session |> ok
                        let binding = (store.Session session |> ok |> Option.get).binding

                        let request =
                            { session = session
                              purpose = ModelPurpose.Respond
                              binding = binding
                              prefix = body "instructions"
                              prefixDigest = "prefix"
                              tools = []
                              conversation = Transcript.appendInputs history inputs
                              envelopes = envelopes
                              inputs = inputs |> List.map _.id }

                        let compact =
                            store.CompactionRequest(request, history.Length, 128000L, 0, limits)
                            |> ok
                            |> Option.get

                        let _, summary = store.ClaimCompaction(compact, "model", Instant 10L) |> ok

                        store.CompleteCompaction(
                            limits,
                            4096L,
                            summary.id,
                            CallOutcome.Returned
                                { items = [ ModelItem.Text(body "Waiting for timer.") ]
                                  envelope = None
                                  visibleReasoning = None
                                  stopReason = StopReason.Natural
                                  usage = ModelUsage.unknown },
                            Instant 11L
                        )
                        |> ok
                        |> ignore

                        store.CleanHistory(0L, 1024) |> ok |> ignore
                        Expect.equal (store.Call call.id |> ok).id call.id "settled source Call survives"

                        Expect.equal
                            (store.ReadContent(reference, 0L, 100, 100) |> ok |> Utf8.decode)
                            "deferred evidence"
                            "future result retains its content"

                        Expect.equal
                            (store.DeliverDueTimers(session, Instant 100L) |> ok)
                            1
                            "cleanup cannot lose the owed notice")
                testCase "portable backup preserves owed timer content and paused delivery"
                <| fun () ->
                    temporary (fun root ->
                        use store = Store.openDirectory (Path.Combine(root, "source", "store")) |> ok
                        let session, call, attempt = timer store "main" "start"

                        let reference =
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode "evidence") |> ok

                        let content =
                            AgentContent.tryCreate limits [ ContentPart.Reference reference ] |> ok

                        store.ScheduleTimer(limits, call.id, Instant 100L, content) |> ok
                        settle store attempt.id
                        let archive = Path.Combine(root, "archive")
                        Backup.create store (Path.Combine(root, "source", "notes")) archive |> ok
                        let target = Path.Combine(root, "restored")
                        Backup.restore limits archive target |> ok
                        use restored = Store.openDirectory (Path.Combine(target, "store")) |> ok

                        Expect.equal
                            (restored.DeliverDueTimers(session, Instant 100L) |> ok)
                            1
                            "timer survives restore"

                        Expect.equal
                            (restored.SessionState session |> ok)
                            "paused"
                            "delivery does not override restored pause"

                        Expect.equal
                            (restored.ReadContent(reference, 0L, 100, 100) |> ok |> Utf8.decode)
                            "evidence"
                            "deferred reference survived snapshot"

                        Expect.isTrue
                            (restored.CanReadContent(session, ExactContentRef.digest reference) |> ok)
                            "delivered content becomes accessible") ] ]
