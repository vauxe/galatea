module Galatea.Runtime.ToolLoopTests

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
      tools = set [ "sum" ] }

let private admission directory id text =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      binding = binding directory
      content = body text }

let private temporary action =
    task {
        let directory =
            Path.Combine(Path.GetTempPath(), "galatea-native-" + Guid.NewGuid().ToString("N"))

        Directory.CreateDirectory directory |> ignore

        try
            return! action directory
        finally
            Directory.Delete(directory, true)
    }

let private declaration =
    { name = "sum"
      description = "sum"
      inputSchema = exact "{}"
      contractKey = "sum-v1" }

let private textOf content =
    AgentContent.parts content
    |> List.choose (function
        | ContentPart.Text text -> Some(ExactText.value text)
        | _ -> None)
    |> String.concat ""

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.Natural
      usage = ModelUsage.unknown }

let tests =
    testList
        "tool loop"
        [ testList
              "e2e"
              [ testCaseTask "native loop records intent before IO and pairs results before new guidance"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok

                                    let first =
                                        store.AdmitMessage(limits, admission directory "first" "calculate") |> ok

                                    let replies = ResizeArray<string>()
                                    let requests = ResizeArray<TurnRequest>()
                                    let mutable executions = 0

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                                                [ ModelItem.Text(body "result ")
                                                                  ModelItem.Text(body "verified") ]
                                                        )
                                                    ) }

                                    let tool =
                                        { declaration = declaration
                                          summarize = CallSummary.generic
                                          prepare =
                                            fun _ _ ->
                                                Ok
                                                    { resources = CallResources.execution None
                                                      run =
                                                        fun context _ ->
                                                            let recorded =
                                                                store.Calls()
                                                                |> ok
                                                                |> List.find (fun (call, _) ->
                                                                    call.id = context.callId)

                                                            Expect.equal
                                                                (snd recorded)
                                                                CallState.Running
                                                                "intent is committed before IO"

                                                            Expect.isTrue
                                                                ((store.Observations() |> ok)
                                                                 |> List.exists (fun observation ->
                                                                     observation.id = context.callId
                                                                     && observation.completedAt.IsNone))
                                                                "running observation is durable"

                                                            executions <- executions + 1
                                                            Task.FromResult(CallOutcome.Returned(Some(body "42"))) } }

                                    let execution =
                                        Execution(
                                            store,
                                            { context = ContextPolicy.defaults
                                              contentLimits = limits
                                              model = fun _ -> model

                                              tools = [ tool ]
                                              prefix = fun _ -> body "instruction"

                                              notify =
                                                function
                                                | RuntimeEvent.Reply(_, observation, bodies) ->
                                                    Expect.isTrue
                                                        ((store.Observations() |> ok) |> List.contains observation)
                                                        "publication follows durable commit"

                                                    replies.Add(bodies |> List.map Content.preview |> String.concat "")
                                                | RuntimeEvent.CallChanged({ target = CallTarget.Tool _ },
                                                                           _,
                                                                           CallState.Settled) ->
                                                    store.AdmitMessage(
                                                        limits,
                                                        admission directory "during" "additional guidance"
                                                    )
                                                    |> ok
                                                    |> ignore
                                                | _ -> ()
                                              clock = (fun () -> Instant 10L)
                                              operationTimeout = TimeSpan.FromSeconds 10.0
                                              inlineResultBytes = 2048L

                                              limits = ExecutionLimits.defaults }
                                        )

                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
                                    Expect.equal executions 1 "tool runs once"
                                    Expect.sequenceEqual replies [ "result verified" ] "reply is delivered"
                                    Expect.equal requests.Count 2 "tool result drives the next turn"
                                    let tail = requests[1].conversation |> List.skip 2

                                    match tail with
                                    | [ TranscriptItem.ToolResult("native-call", result)
                                        TranscriptItem.Input(_, guidance) ] ->
                                        Expect.equal
                                            (Content.preview result)
                                            "42"
                                            "native result keeps its call identity"

                                        Expect.equal
                                            (Content.preview guidance)
                                            "additional guidance"
                                            "new guidance follows results"
                                    | _ -> failtestf "Unexpected native conversation: %A" requests[1].conversation

                                    Expect.equal
                                        requests[0].prefixDigest
                                        requests[1].prefixDigest
                                        "prefix is stable across turns"

                                    Expect.isEmpty
                                        (store.PendingInputs first.session |> ok)
                                        "all consumed inputs remain recorded but not ready"

                                    return
                                        Expect.isTrue
                                            (store.Calls()
                                             |> ok
                                             |> List.forall (fun (_, state) -> state = CallState.Settled))
                                            "all work settles"
                                })

                    }

                testCaseTask "an oversized tool refusal reason becomes a bounded notice"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let first = store.AdmitMessage(limits, admission directory "first" "go") |> ok
                                    let requests = ResizeArray<TurnRequest>()
                                    let huge = String.replicate 5000 "\u00e9"

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                                        CallOutcome.Returned(response [ ModelItem.Text(body "done") ])
                                                    ) }

                                    let tool =
                                        { declaration = declaration
                                          summarize = CallSummary.generic
                                          prepare = fun _ _ -> Error huge }

                                    let execution =
                                        Execution(
                                            store,
                                            { context = ContextPolicy.defaults
                                              contentLimits = limits
                                              model = fun _ -> model
                                              tools = [ tool ]
                                              prefix = fun _ -> body "instruction"
                                              notify = ignore
                                              clock = (fun () -> Instant 10L)
                                              operationTimeout = TimeSpan.FromSeconds 10.0
                                              inlineResultBytes = 2048L
                                              limits = ExecutionLimits.defaults }
                                        )

                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
                                    Expect.equal requests.Count 2 "the turn commits and the next turn runs"

                                    let notices =
                                        requests[1].conversation
                                        |> List.choose (function
                                            | TranscriptItem.ToolResult(_, result) -> Some(textOf result)
                                            | TranscriptItem.Input(_, result) -> Some(textOf result)
                                            | _ -> None)

                                    let omitted = notices |> List.filter _.Contains("bytes]")
                                    Expect.isNonEmpty omitted "the reason is shortened with a marker"

                                    return
                                        Expect.isTrue
                                            (omitted
                                             |> List.forall (fun text -> Utf8.encode text |> Array.length <= 4096))
                                            "bounded"
                                })

                    }

                testCaseTask "a Call that can no longer be prepared is refused without running"
                <| fun () ->
                    task {
                        do!
                            temporary (fun directory ->
                                task {
                                    use store = Store.openDirectory directory |> ok
                                    let first = store.AdmitMessage(limits, admission directory "first" "go") |> ok
                                    let requests = ResizeArray<TurnRequest>()
                                    let mutable preparations = 0

                                    let model =
                                        { imageDetailPolicy = ImageDetailPolicy.PerImage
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
                                                        CallOutcome.Returned(response [ ModelItem.Text(body "done") ])
                                                    ) }

                                    let tool =
                                        { declaration = declaration
                                          summarize = CallSummary.generic
                                          prepare =
                                            fun _ _ ->
                                                preparations <- preparations + 1

                                                if preparations = 1 then
                                                    Ok
                                                        { resources = CallResources.execution None
                                                          run = fun _ _ -> failtest "A refused Call must not run." }
                                                else
                                                    Error "Tool access is denied by backend policy." }

                                    let execution =
                                        Execution(
                                            store,
                                            { context = ContextPolicy.defaults
                                              contentLimits = limits
                                              model = fun _ -> model
                                              tools = [ tool ]
                                              prefix = fun _ -> body "instruction"
                                              notify = ignore
                                              clock = (fun () -> Instant 10L)
                                              operationTimeout = TimeSpan.FromSeconds 10.0
                                              inlineResultBytes = 2048L
                                              limits = ExecutionLimits.defaults }
                                        )

                                    do! execution.RunUntilIdle(first.session, CancellationToken.None)
                                    Expect.equal preparations 2 "admission and execution each prepare the Call"
                                    Expect.equal requests.Count 2 "the refusal reaches the next turn"

                                    let results =
                                        requests[1].conversation
                                        |> List.choose (function
                                            | TranscriptItem.ToolResult(_, result) -> Some(textOf result)
                                            | _ -> None)

                                    Expect.exists
                                        results
                                        (fun text -> text.Contains "Tool access is denied by backend policy.")
                                        "the execution-time reason is the tool result"

                                    return
                                        Expect.isTrue
                                            (store.Calls()
                                             |> ok
                                             |> List.forall (fun (_, state) -> state = CallState.Settled))
                                            "all work settles"
                                })

                    } ] ]
