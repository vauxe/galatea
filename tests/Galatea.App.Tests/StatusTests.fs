module Galatea.App.StatusTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let tests =
    testList
        "status"
        [ testList
              "e2e"
              [ testCase "the model receives budget capacity binding and effective tool publication"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-status-" + Guid.NewGuid().ToString("N"))

                    try
                        use store = Store.openDirectory root |> ok

                        let limits =
                            { maxParts = 32
                              maxInlineUtf8Bytes = 65536L
                              maxReferencedBytes = 1048576L
                              maxPreviewUtf8Bytes = 1024L }

                        let body value = Content.text limits value |> ok
                        let exact value = ExactText.tryCreate 65536L value |> ok

                        let now () =
                            Instant(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())

                        let source =
                            { principal = "owner"
                              channel = "test"
                              origin = InputOrigin.Principal }

                        let mutable catalog = []

                        let writer =
                            { declaration = BuiltinTools.declaration "writer" "Writer" "{}"
                              isAvailable = fun session -> ToolAdapter.writable session.binding
                              bind = ToolAdapter.binding "writer" ReplayPolicy.AtMostOnce (fun _ _ -> Ok None)
                              reconcile = None
                              execute = fun _ _ _ -> failtest "read-only session cannot execute writer" }

                        catalog <- BuiltinTools.create limits store (fun () -> catalog) @ [ writer ]

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                { requestId = "first"
                                  selector = "main"
                                  requestedWorkdir = None
                                  source = source
                                  binding =
                                    { model = "fixture"
                                      dialect = "test"
                                      reasoningEffort = None
                                      workingDirectory = root
                                      tools = set [ "status"; "writer" ]
                                      readScope = [ root ]
                                      writeScope = [] }
                                  content = body "Inspect status." }
                            )
                            |> ok

                        store.ApplyControl(
                            limits,
                            receipt.session,
                            "budget",
                            source,
                            SessionControl.Budget 100000L,
                            now ()
                        )
                        |> ok
                        |> ignore

                        let mutable turns = 0
                        let mutable observed = None

                        let adapter =
                            { adapter = "fixture"
                              turn =
                                fun _ request _ ->
                                    turns <- turns + 1

                                    for item in request.conversation do
                                        match item with
                                        | TranscriptItem.ToolResult(_, value)
                                        | TranscriptItem.Input({ origin = InputOrigin.Call _ }, value) ->
                                            let raw = Content.preview value

                                            if raw.StartsWith("{", StringComparison.Ordinal) then
                                                use document = JsonDocument.Parse raw

                                                if document.RootElement.TryGetProperty("offered_tools") |> fst then
                                                    observed <- Some(document.RootElement.Clone())
                                        | _ -> ()

                                    Task.FromResult(
                                        CallOutcome.Returned
                                            { items =
                                                if turns = 1 then
                                                    [ ModelItem.ToolCall
                                                          { providerCallId = "status"
                                                            name = "status"
                                                            arguments = exact "{}" } ]
                                                else
                                                    []
                                              envelope = None
                                              visibleReasoning = None
                                              stopReason = StopReason.Natural
                                              usage =
                                                { ModelUsage.unknown with
                                                    inputTokens = Some 1L
                                                    outputTokens = Some 1L } }
                                    ) }

                        let settings =
                            { context = ContextPolicy.defaults
                              contentLimits = limits
                              model = fun _ -> adapter
                              compactionModel = None
                              tools = catalog
                              toolPublication = BuiltinTools.publication
                              prefix = fun _ -> body "Instructions."
                              presentation = fun _ -> None
                              reply = fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None)
                              notify = ignore
                              clock = now
                              attemptTimeout = TimeSpan.FromSeconds 5.
                              inlineResultBytes = 16384L
                              resultWindow = TimeSpan.Zero
                              limits = ExecutionLimits.defaults }

                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                        Execution(store, settings).RunUntilIdle(receipt.session, timeout.Token).GetAwaiter().GetResult()
                        Expect.isSome observed "status reached the model through a real tool result"
                        let snapshot = observed.Value

                        Expect.equal
                            (snapshot.GetProperty("balance").GetInt64())
                            99998L
                            "root usage charged before status"

                        Expect.equal (snapshot.GetProperty("tokens_charged").GetInt64()) 2L "known model charge"

                        Expect.isTrue
                            (snapshot.GetProperty("binding").GetProperty("tools").GetRawText().Contains "writer")
                            "grant retained"

                        Expect.equal
                            (snapshot.GetProperty("offered_tools").EnumerateArray()
                             |> Seq.map _.GetString()
                             |> Seq.toList)
                            [ "status" ]
                            "write tool withheld"

                        Expect.isGreaterThan
                            (snapshot.GetProperty("capacity").GetProperty("calls").GetProperty("used").GetInt64())
                            0L
                            "status execution occupies capacity"
                    finally
                        if Directory.Exists root then
                            Directory.Delete(root, true) ] ]
