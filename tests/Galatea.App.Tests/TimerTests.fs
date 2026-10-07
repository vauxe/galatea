module Galatea.App.TimerTests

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

let private timerCompletes maximum () =
    let directory =
        Path.Combine(Path.GetTempPath(), "galatea-timer-" + Guid.NewGuid().ToString("N"))

    try
        use store = Store.openDirectory directory |> ok

        let limits =
            { maxParts = 16
              maxInlineUtf8Bytes = 65536L
              maxReferencedBytes = 1048576L
              maxPreviewUtf8Bytes = 1024L }

        let body text = Content.text limits text |> ok

        let timer =
            TimerTool.create
                { limits with
                    maxInlineUtf8Bytes = maximum }
                store

        let receipt =
            store.AdmitMessage(
                limits,
                { requestId = "request"
                  selector = "main"
                  requestedWorkdir = None
                  source =
                    { principal = "owner"
                      channel = "local"
                      origin = InputOrigin.Principal }
                  binding =
                    { model = "test"
                      dialect = "test"
                      reasoningEffort = None
                      workingDirectory = directory
                      tools = set [ "timer" ]
                      readScope = []
                      writeScope = [] }
                  content = body "remind me" }
            )
            |> ok

        let mutable time = 1000L
        let mutable turns = 0

        let model =
            { adapter = "model"
              turn =
                fun _ request _ ->
                    turns <- turns + 1

                    let items =
                        if turns = 1 then
                            [ ModelItem.ToolCall
                                  { providerCallId = "reminder"
                                    name = "timer"
                                    arguments =
                                      ExactText.tryCreate
                                          4096L
                                          """{"operation":"schedule","due":"1970-01-01T00:00:02Z","text":"check now"}"""
                                      |> ok } ]
                        else
                            Expect.isTrue
                                (request.conversation
                                 |> List.exists (function
                                     | TranscriptItem.Input(_, content) ->
                                         Content.preview content
                                         |> fun text -> text.Contains("check now") && text.Contains("is due")
                                     | _ -> false))
                                "due notice reaches the model"

                            [ ModelItem.Text(body "checked") ]

                    Task.FromResult(
                        CallOutcome.Returned
                            { items = items
                              envelope = None
                              visibleReasoning = None
                              stopReason = if turns = 1 then StopReason.ToolUse else StopReason.Natural
                              usage = ModelUsage.unknown }
                    ) }

        let execution =
            Execution(
                store,
                { context = ContextPolicy.defaults
                  contentLimits = limits
                  model = fun _ -> model
                  compactionModel = None
                  tools = [ timer ]
                  toolPublication = BuiltinTools.publication
                  prefix = fun _ -> body "instructions"
                  presentation = fun _ -> None
                  reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
                  notify = ignore
                  clock = fun () -> Instant time
                  attemptTimeout = TimeSpan.FromSeconds 3.
                  inlineResultBytes = maximum
                  resultWindow = TimeSpan.Zero
                  limits = ExecutionLimits.defaults }
            )

        execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
        Expect.equal turns 1 "pending reminder does not spin the model"

        let outcome =
            store.Attempts()
            |> ok
            |> List.choose _.outcome
            |> List.exists (function
                | CallOutcome.Returned(AttemptOutput.Content(Some _)) -> true
                | _ -> false)

        Expect.isTrue outcome "a scheduled timer has a returned outcome even when its receipt needs a reference"
        Expect.isEmpty (store.ActiveCalls() |> ok) "waiting occupies no execution slot"

        Expect.equal (store.DeferredResults receipt.session |> ok).Length 1 "future delivery remains owed"

        time <- 2000L
        execution.RunUntilIdle(receipt.session, CancellationToken.None).GetAwaiter().GetResult()
        Expect.equal turns 2 "due event wakes one turn"
        Expect.isEmpty (store.DeferredResults receipt.session |> ok) "delivery settled"
    finally
        if Directory.Exists directory then
            Directory.Delete(directory, true)

let tests =
    testList
        "timer"
        [ testList
              "unit"
              [ testCase "timer refuses non-ISO dates before scheduling"
                <| fun () ->
                    let directory =
                        Path.Combine(Path.GetTempPath(), "galatea-timer-format-" + Guid.NewGuid().ToString("N"))

                    try
                        use store = Store.openDirectory directory |> ok

                        let limits =
                            { maxParts = 16
                              maxInlineUtf8Bytes = 65536L
                              maxReferencedBytes = 1048576L
                              maxPreviewUtf8Bytes = 1024L }

                        let context: AttemptContext =
                            { session = SessionId.derive [ "timer-format" ] |> ok
                              binding =
                                { model = "test"
                                  dialect = "test"
                                  reasoningEffort = None
                                  workingDirectory = directory
                                  tools = set [ "timer" ]
                                  readScope = []
                                  writeScope = [] }
                              callId = CallId.derive [ "timer-format" ] |> ok
                              attemptId = AttemptId.derive [ "timer-format" ] |> ok
                              kind = AttemptKind.Execute
                              deadline = Instant Int64.MaxValue
                              stream = ignore
                              observeUsage = ignore }

                        let timer = TimerTool.create limits store

                        for due in [ "01/02/2030 03:04:05Z"; "January 2, 2030 03:04:05Z" ] do
                            let arguments =
                                System.Text.Json.JsonSerializer.Serialize
                                    {| operation = "schedule"
                                       due = due
                                       text = "later" |}

                            let request =
                                { name = "timer"
                                  arguments = ExactText.tryCreate 4096L arguments |> ok }

                            match
                                timer.execute context request CancellationToken.None
                                |> fun work -> work.GetAwaiter().GetResult()
                            with
                            | CallOutcome.Refused problem ->
                                Expect.stringContains
                                    (Content.preview problem.detail)
                                    "ISO 8601 UTC"
                                    "format failure precedes store access"
                            | other -> failtestf "Expected format refusal, got %A" other

                        Expect.isEmpty (store.Calls() |> ok) "invalid time creates no work"
                    finally
                        if Directory.Exists directory then
                            Directory.Delete(directory, true) ]
          testList
              "e2e"
              [ testCase "native timer releases capacity and wakes only when due" (timerCompletes 65536L)
                testCase "timer preserves success when its receipt exceeds the inline limit" (timerCompletes 100L) ] ]
