module Galatea.App.ToolDiscoveryTests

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

let private limits =
    { maxParts = 16
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 4096L }

let private body value = Content.text limits value |> ok

let tests =
    testList
        "tool discovery"
        [ testList
              "e2e"
              [ testCase "large catalogs publish only selected contracts on following turns"
                <| fun () ->
                    let root =
                        Path.Combine(Path.GetTempPath(), "galatea-tool-selection-" + Guid.NewGuid().ToString("N"))

                    try
                        let mutable session = None

                        let selected =
                            use store = Store.openDirectory root |> ok

                            let tools =
                                [ 1..40 ]
                                |> List.map (fun index ->
                                    { declaration =
                                        BuiltinTools.declaration
                                            ("tool_" + string index)
                                            "Fixture tool"
                                            "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"
                                      isAvailable = fun _ -> true
                                      bind =
                                        ToolAdapter.binding ("fixture") ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                                      reconcile = None
                                      execute = fun _ _ _ -> failtest "Discovery does not execute selected tools." })

                            let selected = tools[39].declaration
                            let tools = tools @ [ ToolDiscovery.create limits store tools ]

                            let binding =
                                { model = "fixture"
                                  dialect = "test"
                                  reasoningEffort = None
                                  workingDirectory = root
                                  readScope = []
                                  writeScope = []
                                  tools = tools |> List.map _.declaration.name |> Set.ofList }

                            let receipt =
                                store.AdmitMessage(
                                    limits,
                                    { requestId = "start"
                                      selector = "main"
                                      requestedWorkdir = None
                                      source =
                                        { principal = "owner"
                                          channel = "test"
                                          origin = InputOrigin.Principal }
                                      binding = binding
                                      content = body "select one" }
                                )
                                |> ok

                            session <- Some receipt.session
                            let mutable turns = 0

                            let model =
                                { adapter = "fixture"
                                  turn =
                                    fun _ request _ ->
                                        turns <- turns + 1

                                        let items =
                                            if turns = 1 then
                                                Expect.equal
                                                    (request.tools |> List.map _.name)
                                                    [ "tools" ]
                                                    "large catalog starts with discovery"

                                                [ ModelItem.ToolCall
                                                      { providerCallId = "select"
                                                        name = "tools"
                                                        arguments =
                                                          ExactText.tryCreate
                                                              4096L
                                                              (JsonSerializer.Serialize
                                                                  {| select = [ selected.contractKey ] |})
                                                          |> ok } ]
                                            else
                                                Expect.equal
                                                    (request.tools |> List.map _.name |> Set.ofList)
                                                    (set [ "tools"; "tool_40" ])
                                                    "only the chosen contract is added"

                                                []

                                        Task.FromResult(
                                            CallOutcome.Returned
                                                { items = items
                                                  envelope = None
                                                  visibleReasoning = None
                                                  stopReason = StopReason.Natural
                                                  usage = ModelUsage.unknown }
                                        ) }

                            let execution =
                                Execution(
                                    store,
                                    { context = ContextPolicy.defaults
                                      contentLimits = limits
                                      model = fun _ -> model
                                      compactionModel = None
                                      tools = tools
                                      prefix = (fun _ -> body "test")
                                      presentation = fun _ -> None
                                      reply = (fun _ _ _ _ -> Task.FromResult(CallOutcome.Returned None))
                                      notify = ignore
                                      clock = (fun () -> Instant 1L)
                                      attemptTimeout = TimeSpan.FromSeconds 5.0
                                      inlineResultBytes = 8192L
                                      resultWindow = TimeSpan.FromSeconds 1.0
                                      limits = ExecutionLimits.defaults }
                                )

                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 5.0)
                            execution.RunUntilIdle(receipt.session, deadline.Token).GetAwaiter().GetResult()
                            Expect.equal turns 2 "selection result wakes one following turn"
                            selected.contractKey

                        use store = Store.openDirectory root |> ok

                        Expect.equal
                            (store.ToolSelection(Option.get session) |> ok)
                            (Some [ selected ])
                            "selection survives process storage reopening"
                    finally
                        if Directory.Exists root then
                            Directory.Delete(root, true) ] ]
