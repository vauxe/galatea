module Galatea.App.DelegateTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error detail -> failtestf "%A" detail

let tests =
    testList
        "delegate"
        [ testList
              "e2e"
              [ testCaseTask
                    "native delegation runs children concurrently and returns progress and deduplicated reports"
                <| fun () ->
                    task {
                        let root =
                            Path.Combine(Path.GetTempPath(), "galatea-delegate-app-" + Guid.NewGuid().ToString("N"))

                        try
                            use store = Store.openDirectory root |> ok
                            let work = Path.Combine(root, "work")
                            Directory.CreateDirectory work |> ignore
                            File.WriteAllText(Path.Combine(work, "source.txt"), "shared input")

                            let limits =
                                { maxParts = 32
                                  maxInlineUtf8Bytes = 65536L
                                  maxReferencedBytes = 1048576L
                                  maxPreviewUtf8Bytes = 1024L }

                            let body value = Content.text limits value |> ok

                            let presets: Map<string, DelegationPreset> =
                                Map.ofList
                                    [ "review",
                                      { model = Some "review-model"
                                        reasoningEffort = None
                                        tools = Some [ "delegate" ]
                                        workingDirectory = None } ]

                            let delegateTool = DelegateTool.create limits store presets

                            let receipt =
                                store.AdmitMessage(
                                    limits,
                                    { requestId = "task"
                                      selector = "main"
                                      requestedWorkdir = None
                                      binding =
                                        { model = "test"
                                          dialect = "test"
                                          reasoningEffort = None
                                          workingDirectory = work
                                          tools = set [ "delegate" ] }
                                      content = body "Use two independent children." }
                                )
                                |> ok

                            let barrier =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let gate = obj ()
                            let mutable started = 0
                            let mutable parentStarted = false
                            let children = Collections.Concurrent.ConcurrentBag<SessionId>()
                            let progress = Collections.Concurrent.ConcurrentBag<SessionId>()

                            let model =
                                { imageDetailPolicy = ImageDetailPolicy.PerImage
                                  turn =
                                    fun context request cancellation ->
                                        task {
                                            let session = store.Session context.session |> ok |> Option.get

                                            let! items =
                                                task {
                                                    match session.assignment with
                                                    | Some assignment ->
                                                        children.Add session.id

                                                        lock gate (fun () ->
                                                            started <- started + 1

                                                            if started = 2 then
                                                                barrier.TrySetResult() |> ignore)

                                                        do! barrier.Task.WaitAsync(cancellation)

                                                        let artifact =
                                                            ModelItem.Text(
                                                                body (ExactText.value assignment.definition + " result")
                                                            )

                                                        return
                                                            [ yield artifact
                                                              if store.Goal request.session |> ok |> Option.isSome then
                                                                  yield
                                                                      ModelItem.ToolCall
                                                                          { name = "goal_decide"
                                                                            providerCallId = "complete-goal"
                                                                            arguments =
                                                                              ExactText.tryCreate
                                                                                  4096L
                                                                                  """{"action":"complete","reason":"The child supplied its artifact; no checks were configured."}"""
                                                                              |> ok } ]
                                                    | None when not parentStarted ->
                                                        parentStarted <- true

                                                        return
                                                            [ for name in [ "A"; "B" ] do
                                                                  yield
                                                                      ModelItem.ToolCall
                                                                          { providerCallId = name
                                                                            name = "delegate"
                                                                            arguments =
                                                                              ExactText.tryCreate
                                                                                  4096L
                                                                                  ("{\"operation\":\"start\",\"objective\":\""
                                                                                   + name
                                                                                   + "\",\"preset\":\"review\",\"inputs\":\"Selected evidence\",\"goal\":"
                                                                                   + (if name = "A" then
                                                                                          "true"
                                                                                      else
                                                                                          "false")
                                                                                   + "}")
                                                                              |> ok }
                                                              yield
                                                                  ModelItem.ToolCall
                                                                      { providerCallId = "obsolete-deadline"
                                                                        name = "delegate"
                                                                        arguments =
                                                                          ExactText.tryCreate
                                                                              4096L
                                                                              """{"operation":"start","objective":"Invalid child","deadline":"2026-12-01T00:00:00Z"}"""
                                                                          |> ok } ]
                                                    | None ->
                                                        for item in request.conversation do
                                                            match item with
                                                            | TranscriptItem.Input(InputSource.Session child, _) ->
                                                                progress.Add child
                                                            | _ -> ()

                                                        if (progress |> Seq.distinct |> Seq.length) < 2 then
                                                            return
                                                                [ ModelItem.ToolCall
                                                                      { name = "delegate"
                                                                        providerCallId = "wait-children"
                                                                        arguments =
                                                                          ExactText.tryCreate
                                                                              4096L
                                                                              """{"operation":"wait","timeout_ms":1000}"""
                                                                          |> ok } ]
                                                        else
                                                            return [ ModelItem.Text(body "Integrated results.") ]
                                                }

                                            return
                                                CallOutcome.Returned
                                                    { items = items
                                                      envelope = None
                                                      visibleReasoning = None
                                                      stopReason =
                                                        if
                                                            items
                                                            |> List.exists (function
                                                                | ModelItem.ToolCall _ -> true
                                                                | _ -> false)
                                                        then
                                                            StopReason.ToolUse
                                                        else
                                                            StopReason.Natural
                                                      usage =
                                                        { ModelUsage.unknown with
                                                            inputTokens = Some 10L
                                                            outputTokens = Some 10L } }
                                        } }

                            let execution =
                                Execution(
                                    store,
                                    { context = ContextPolicy.defaults
                                      contentLimits = limits
                                      model =
                                        fun binding ->
                                            { model with
                                                turn =
                                                    fun context request cancellation ->
                                                        Expect.equal
                                                            request.binding.model
                                                            binding.model
                                                            "dispatch follows the frozen binding"

                                                        model.turn context request cancellation }

                                      tools = [ delegateTool ]
                                      prefix = fun _ -> body "instructions"

                                      notify = ignore
                                      clock = fun () -> Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                                      operationTimeout = TimeSpan.FromSeconds 10.
                                      inlineResultBytes = 4096L

                                      limits = ExecutionLimits.defaults }
                                )

                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                            let scheduler = execution.Run stop.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! barrier.Task.WaitAsync(TimeSpan.FromSeconds 5.)
                                            let deadline = DateTime.UtcNow.AddSeconds 5.

                                            while DateTime.UtcNow < deadline
                                                  && ((store.PendingChildren receipt.session |> ok).Length > 0
                                                      || execution.IsBusy) do
                                                do! System.Threading.Tasks.Task.Delay(10)

                                            Expect.equal children.Count 2 "both child model requests overlapped"

                                            let refused =
                                                store.Conversation(receipt.session, limits)
                                                |> ok
                                                |> fst
                                                |> List.choose (function
                                                    | TranscriptItem.ToolResult("obsolete-deadline", content) ->
                                                        Some(Content.preview content)
                                                    | _ -> None)

                                            Expect.isTrue
                                                (refused |> List.exists (fun detail -> detail.Contains "deadline"))
                                                "obsolete deadline is rejected without another child"

                                            for child in children do
                                                let binding = (store.Session child |> ok |> Option.get).binding

                                                Expect.equal
                                                    binding.workingDirectory
                                                    work
                                                    "children share the parent workspace"

                                                Expect.equal
                                                    (File.ReadAllText(
                                                        Path.Combine(binding.workingDirectory, "source.txt")
                                                    ))
                                                    "shared input"
                                                    "child reads the shared file"

                                                Expect.equal
                                                    binding.tools
                                                    (set [ "delegate" ])
                                                    "preset selects only its required tools"

                                                Expect.equal
                                                    binding.model
                                                    "review-model"
                                                    "configured preset selected the child model"

                                            Expect.equal
                                                (progress |> Seq.distinct |> Seq.length)
                                                2
                                                "both children report to their parent"

                                            for child in children do
                                                Expect.equal
                                                    (store.SessionState child |> ok)
                                                    SessionState.Idle
                                                    "natural final response leaves a reusable child"

                                            Expect.isEmpty
                                                (store.PendingChildren receipt.session |> ok)
                                                "reports were durably delivered"

                                            let goals =
                                                children
                                                |> Seq.choose (fun child -> store.Goal child |> ok)
                                                |> Seq.toList

                                            Expect.equal goals.Length 1 "only one child requested continued pursuit"

                                            Expect.equal
                                                goals.Head.state
                                                GoalState.Completed
                                                "delegated goal completed through its native decision"

                                            return
                                                Expect.isFalse
                                                    execution.IsBusy
                                                    "the family reaches idle after the goal decision and ordinary child report"
                                        })
                                    (fun () ->
                                        task {
                                            stop.Cancel()

                                            try
                                                return! scheduler
                                            with :? OperationCanceledException ->
                                                return ()
                                        }))
                        finally
                            if Directory.Exists root then
                                Directory.Delete(root, true)
                    } ] ]
