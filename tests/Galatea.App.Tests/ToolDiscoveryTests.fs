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

let private native name providerId arguments =
    ModelItem.ToolCall
        { providerCallId = providerId
          name = name
          arguments = ExactText.tryCreate 4096L arguments |> ok }

let tests =
    testList
        "tool discovery"
        [ testList
              "unit"
              [ testCase "publication policy supports renamed discovery without granting authority"
                <| fun () ->
                    let adapters =
                        [ "catalog"; "inspect"; "status"; "tools" ]
                        @ [ for index in 1..40 -> "operation_" + string index ]
                        |> List.map (fun name ->
                            { declaration = BuiltinTools.declaration name "Fixture" "{}"
                              isAvailable = fun _ -> true
                              bind = ToolAdapter.binding name ReplayPolicy.Repeatable (fun _ _ -> Ok None)
                              reconcile = None
                              execute = fun _ _ _ -> failtest "Publication must not execute tools." })

                    let binding =
                        { model = "fixture"
                          dialect = "test"
                          reasoningEffort = None
                          workingDirectory = "/workspace"
                          readScope = []
                          writeScope = []
                          tools = adapters |> List.map _.declaration.name |> Set.ofList }

                    let policy =
                        { alwaysOffered = set [ "inspect"; "ungranted" ]
                          discoveryTool = Some "catalog" }

                    let offered hasGoal selection binding =
                        let session =
                            { id = SessionId.derive [ "publication" ] |> ok
                              principal = "owner"
                              channel = "test"
                              selector = "main"
                              title = None
                              preview = None
                              binding = binding
                              assignment = None }

                        ToolAdapter.offered policy hasGoal selection session adapters
                        |> List.map _.name
                        |> Set.ofList

                    Expect.equal
                        (offered false None binding)
                        (set [ "catalog"; "inspect" ])
                        "large catalogs retain App-selected discovery and mandatory tools"

                    let selected =
                        adapters |> List.find (fun tool -> tool.declaration.name = "operation_40")

                    Expect.equal
                        (offered true (Some [ selected.declaration.contractKey ]) binding)
                        (set [ "catalog"; "inspect"; "operation_40"; "goal_decide" ])
                        "selection preserves the native goal contract without special-casing App names"

                    let restricted =
                        { binding with
                            tools = Set.remove "inspect" binding.tools }

                    Expect.equal
                        (offered false (Some []) restricted)
                        (set [ "catalog" ])
                        "mandatory publication cannot restore a revoked grant"

                    Expect.throws
                        (fun () ->
                            offered
                                false
                                None
                                { binding with
                                    tools = Set.remove "catalog" binding.tools }
                            |> ignore)
                        "large catalogs require authorized discovery" ]
          testList
              "e2e"
              [ testCase "status and model requests share the selected catalog with and without a goal"
                <| fun () ->
                    for hasGoal in [ false; true ] do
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
                                            ToolAdapter.binding ("fixture") ReplayPolicy.Repeatable (fun _ _ ->
                                                Ok None)
                                          reconcile = None
                                          execute = fun _ _ _ -> failtest "Discovery does not execute selected tools." })

                                let selected = tools[39].declaration
                                let discovery = ToolDiscovery.create limits store tools
                                let mutable catalog = []
                                catalog <- tools @ [ discovery ] @ BuiltinTools.create limits store (fun () -> catalog)
                                let tools = catalog

                                let owner =
                                    { principal = "owner"
                                      channel = "test"
                                      origin = InputOrigin.Principal }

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
                                          source = owner
                                          binding = binding
                                          content = body "select one" }
                                    )
                                    |> ok

                                session <- Some receipt.session

                                if hasGoal then
                                    store.ApplyControl(
                                        limits,
                                        receipt.session,
                                        "goal",
                                        owner,
                                        SessionControl.Goal(
                                            Some
                                                { objective =
                                                    ExactText.tryCreate 4096L "Inspect the selected tools." |> ok
                                                  requiredChecks = Set.empty
                                                  deadline = None }
                                        ),
                                        Instant 1L
                                    )
                                    |> ok
                                    |> ignore

                                let mandatory =
                                    if hasGoal then
                                        [ "goal_decide"; "tools"; "status" ]
                                    else
                                        [ "tools"; "status" ]

                                let mutable turns = 0

                                let model =
                                    { adapter = "fixture"
                                      turn =
                                        fun _ request _ ->
                                            turns <- turns + 1

                                            let offered = request.tools |> List.map _.name |> Set.ofList

                                            let expected =
                                                if turns = 1 then
                                                    set mandatory
                                                else
                                                    Set.add "tool_40" (set mandatory)

                                            Expect.equal offered expected "discovery and goal tools stay available"

                                            let items =
                                                match turns with
                                                | 1 ->
                                                    [ native
                                                          "tools"
                                                          "select"
                                                          (JsonSerializer.Serialize
                                                              {| select = [ selected.contractKey ] |}) ]
                                                | 2 -> [ native "status" "inspect" "{}" ]
                                                | 3 ->
                                                    let status =
                                                        request.conversation
                                                        |> List.pick (function
                                                            | TranscriptItem.ToolResult("inspect", content) ->
                                                                Some(Content.preview content)
                                                            | _ -> None)

                                                    use status = JsonDocument.Parse status

                                                    let reported =
                                                        status.RootElement.GetProperty("offered_tools").EnumerateArray()
                                                        |> Seq.map _.GetString()
                                                        |> Set.ofSeq

                                                    Expect.equal
                                                        reported
                                                        offered
                                                        "status reports the actual model catalog"

                                                    if hasGoal then
                                                        [ native
                                                              "goal_decide"
                                                              "wait"
                                                              """{"action":"wait","reason":"Wait for further guidance now that the selected tools are known.","calls":[]}""" ]
                                                    else
                                                        []
                                                | _ -> failtest "Status inspection must not trigger extra turns."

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
                                          toolPublication = BuiltinTools.publication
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
                                Expect.equal turns 3 "selection and status each wake one following turn"
                                selected.contractKey

                            use store = Store.openDirectory root |> ok

                            Expect.equal
                                (store.ToolSelection(Option.get session) |> ok)
                                (Some [ selected ])
                                "selection survives process storage reopening"
                        finally
                            if Directory.Exists root then
                                Directory.Delete(root, true) ] ]
