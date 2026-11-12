module Galatea.Runtime.ToolLoopTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private smallLimits =
    { maxParts = 16
      maxInlineUtf8Bytes = 4096L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private text value = Content.text smallLimits value |> ok

let private sumDecl =
    { declaration "sum" with
        contractKey = "sum-v1" }

let private admission directory id content =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      binding =
        { binding directory [ "sum" ] with
            model = "scripted" }
      content = text content }

let private textOf content =
    AgentContent.parts content
    |> List.choose (function
        | ContentPart.Text value -> Some(ExactText.value value)
        | _ -> None)
    |> String.concat ""

let private twoTurnModel (requests: ResizeArray<TurnRequest>) secondItems =
    modelTurn (fun _ req _ ->
        requests.Add req

        let items =
            if requests.Count = 1 then
                [ toolCallArgs "native-call" "sum" "{}" ]
            else
                secondItems

        Task.FromResult(CallOutcome.Returned(response items)))

let private loopSettings model tool notify =
    { execSettings [ tool ] model with
        contentLimits = smallLimits
        prefix = fun _ -> text "instruction"
        notify = notify
        clock = fun () -> Instant 10L
        operationTimeout = TimeSpan.FromSeconds 10.0
        inlineResultBytes = 2048L }

let tests =
    testList
        "tool loop"
        [ testList
              "e2e"
              [ storeTest
                    "native loop records intent before IO and pairs results before new guidance"
                    (fun store directory ->
                        task {
                            let first =
                                store.AdmitMessage(smallLimits, admission directory "first" "calculate") |> ok

                            let replies = ResizeArray<string>()
                            let requests = ResizeArray<TurnRequest>()
                            let mutable executions = 0

                            let model =
                                twoTurnModel
                                    requests
                                    [ ModelItem.Text(text "result "); ModelItem.Text(text "verified") ]

                            let tool =
                                toolAdapter sumDecl allowExec (fun context _ _ ->
                                    let recorded =
                                        store.Calls() |> ok |> List.find (fun (call, _) -> call.id = context.callId)

                                    Expect.equal (snd recorded) CallState.Running "intent is committed before IO"

                                    Expect.isTrue
                                        ((store.Observations() |> ok)
                                         |> List.exists (fun obs -> obs.id = context.callId && obs.completedAt.IsNone))
                                        "running observation is durable"

                                    executions <- executions + 1
                                    Task.FromResult(CallOutcome.Returned(Some(text "42"))))

                            let notify =
                                function
                                | RuntimeEvent.Reply(_, observation, bodies) ->
                                    Expect.isTrue
                                        ((store.Observations() |> ok) |> List.contains observation)
                                        "publication follows commit"

                                    replies.Add(bodies |> List.map Content.preview |> String.concat "")
                                | RuntimeEvent.CallChanged({ target = CallTarget.Tool _ }, _, CallState.Settled) ->
                                    store.AdmitMessage(smallLimits, admission directory "during" "additional guidance")
                                    |> ok
                                    |> ignore
                                | _ -> ()

                            do!
                                Execution(store, loopSettings model tool notify)
                                    .RunUntilIdle(first.session, CancellationToken.None)

                            Expect.equal executions 1 "tool runs once"
                            Expect.sequenceEqual replies [ "result verified" ] "reply is delivered"
                            Expect.equal requests.Count 2 "tool result drives the next turn"

                            match requests[1].conversation |> List.skip 2 with
                            | [ TranscriptItem.ToolResult("native-call", result); TranscriptItem.Input(_, guidance) ] ->
                                Expect.equal (Content.preview result) "42" "native result keeps its call identity"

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

                            Expect.isTrue
                                (store.Calls() |> ok |> List.forall (fun (_, state) -> state = CallState.Settled))
                                "all work settles"
                        })
                storeTest "an oversized tool refusal reason becomes a bounded notice" (fun store directory ->
                    task {
                        let first = store.AdmitMessage(smallLimits, admission directory "first" "go") |> ok
                        let requests = ResizeArray<TurnRequest>()
                        let model = twoTurnModel requests [ ModelItem.Text(text "done") ]

                        let tool =
                            { declaration = sumDecl
                              summarize = CallSummary.generic
                              prepare = fun _ _ -> Error(String.replicate 5000 "\u00e9") }

                        do!
                            Execution(store, loopSettings model tool ignore)
                                .RunUntilIdle(first.session, CancellationToken.None)

                        Expect.equal requests.Count 2 "the turn commits and the next turn runs"

                        let notices =
                            requests[1].conversation
                            |> List.choose (function
                                | TranscriptItem.ToolResult(_, result)
                                | TranscriptItem.Input(_, result) -> Some(textOf result)
                                | _ -> None)

                        let omitted = notices |> List.filter _.Contains("bytes]")
                        Expect.isNonEmpty omitted "the reason is shortened with a marker"
                        Expect.isTrue (omitted |> List.forall (fun s -> (Utf8.encode s).Length <= 4096)) "bounded"
                    })
                storeTest "a Call that can no longer be prepared is refused without running" (fun store directory ->
                    task {
                        let first = store.AdmitMessage(smallLimits, admission directory "first" "go") |> ok
                        let requests = ResizeArray<TurnRequest>()
                        let mutable preparations = 0
                        let model = twoTurnModel requests [ ModelItem.Text(text "done") ]

                        let tool =
                            { declaration = sumDecl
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

                        do!
                            Execution(store, loopSettings model tool ignore)
                                .RunUntilIdle(first.session, CancellationToken.None)

                        Expect.equal preparations 2 "admission and execution each prepare the Call"
                        Expect.equal requests.Count 2 "the refusal reaches the next turn"

                        let results =
                            requests[1].conversation
                            |> List.choose (function
                                | TranscriptItem.ToolResult(_, result) -> Some(textOf result)
                                | _ -> None)

                        Expect.exists
                            results
                            (fun s -> s.Contains "Tool access is denied by backend policy.")
                            "execution-time reason"

                        Expect.isTrue
                            (store.Calls() |> ok |> List.forall (fun (_, state) -> state = CallState.Settled))
                            "all work settles"
                    }) ] ]
