module Galatea.Runtime.TurnCommitTests

open System
open System.IO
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

let tests =
    testList
        "turn commit"
        [ testList
              "integration"
              [ testCase "oversized model output settles without actions or consumed input"
                <| fun () ->
                    for cancel in [ false; true ] do
                        temporary (fun directory ->
                            let sessionId, observationId =
                                use store = Store.openDirectory directory |> ok

                                let receipt =
                                    store.AdmitMessage(limits, admission directory "request" "do work") |> ok

                                let inputs = store.PendingInputs receipt.session |> ok

                                let request =
                                    { facts =
                                        { session = receipt.session
                                          binding = (store.Session receipt.session |> ok |> Option.get).binding
                                          prefix = body "instructions"
                                          prefixDigest = "prefix"
                                          purpose = ModelPurpose.Respond
                                          imageDetailPolicy = ImageDetailPolicy.PerImage
                                          tools = [ declaration ]
                                          inputs = inputs |> List.map _.id }
                                      conversation = Transcript.appendInputs [] inputs
                                      envelopes = [] }

                                let _, observation = store.BeginModelStep(request, Instant 1L) |> ok

                                if cancel then
                                    store.ApplyControl(
                                        limits,
                                        receipt.session,
                                        "cancel",
                                        InputSource.User,
                                        SessionControl.Cancel,
                                        Instant 2L
                                    )
                                    |> ok
                                    |> ignore

                                    store.AdmitMessage(limits, admission directory "fresh" "new guidance")
                                    |> ok
                                    |> ignore

                                let before = store.PendingInputs receipt.session |> ok

                                let output =
                                    { response
                                          [ ModelItem.ToolCall
                                                { name = "sum"
                                                  providerCallId = "call"
                                                  arguments = exact "{}" }
                                            ModelItem.Text(body (String.replicate 3000 "a"))
                                            ModelItem.Text(body (String.replicate 3000 "b")) ] with
                                        usage =
                                            { ModelUsage.unknown with
                                                inputTokens = Some 50000L } }

                                if not cancel then
                                    let charged = store.BudgetUsage receipt.session |> ok

                                    let trigger sql =
                                        store.Transact(fun transaction ->
                                            StoreRecords.execute transaction sql [] |> ignore)
                                        |> ok

                                    trigger
                                        "CREATE TRIGGER refuse_rejection BEFORE UPDATE OF completed ON observations WHEN NEW.completed = 1 BEGIN SELECT RAISE(ABORT, 'injected settlement failure'); END;"

                                    Expect.throwsT<StoreFailure>
                                        (fun () ->
                                            store.CommitTurn(
                                                limits,
                                                observation.id,
                                                output,
                                                (fun _ _ -> Ok(CallResources.execution None)),
                                                Instant 3L
                                            )
                                            |> ignore)
                                        "failed rejection commits no partial state"

                                    Expect.equal
                                        (store.BudgetUsage receipt.session |> ok)
                                        charged
                                        "usage write rolls back with settlement"

                                    Expect.equal
                                        (store.Observations() |> ok |> List.exactlyOne).usage
                                        ModelUsage.unknown
                                        "response usage is atomic"

                                    Expect.isFalse (store.Controls receipt.session |> ok).paused "pause rolls back"
                                    trigger "DROP TRIGGER refuse_rejection;"

                                let completed, tools, replies =
                                    store.CommitTurn(
                                        limits,
                                        observation.id,
                                        output,
                                        (fun _ _ -> Ok(CallResources.execution None)),
                                        Instant 3L
                                    )
                                    |> ok

                                Expect.isEmpty tools "no partial dispatch"
                                Expect.isEmpty replies "no partial reply"
                                Expect.equal (store.PendingInputs receipt.session |> ok) before "inputs are unchanged"

                                Expect.isEmpty
                                    (store.Conversation(receipt.session, limits) |> ok |> fst)
                                    "no context is appended"

                                Expect.equal (store.Calls() |> ok |> List.length) 1 "no tool invocation is saved"

                                Expect.equal
                                    (store.Controls receipt.session |> ok).paused
                                    (not cancel)
                                    "stale output cannot pause current work"

                                Expect.isFalse
                                    (store.Controls receipt.session |> ok).compactRequested
                                    "output size does not request input compaction"

                                Expect.equal completed.usage output.usage "usage survives payload rejection"

                                Expect.isGreaterThanOrEqual
                                    (store.BudgetUsage receipt.session |> ok)
                                    50000L
                                    "observed consumption remains charged"

                                match completed.outcome with
                                | Some(CallOutcome.Failed problem) ->
                                    Expect.equal problem.kind ProblemKind.ContentLimit "bounded output failure"
                                | other -> failtestf "Expected an output failure: %A" other

                                Expect.isLessThan
                                    (Serialization.encode completed).Length
                                    4096
                                    "oversized output is not retained"

                                receipt.session, observation.id

                            use reopened = Store.openDirectory directory |> ok

                            let saved =
                                reopened.Observations()
                                |> ok
                                |> List.find (fun value -> value.id = observationId)

                            Expect.isSome saved.completedAt "settlement survives restart"

                            Expect.equal
                                (reopened.Controls sessionId |> ok).paused
                                (not cancel)
                                "stored pause is preserved")
                testCase "turn commit rolls back completion input consumption and child calls together"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(limits, admission directory "request" "calculate") |> ok

                        let request =
                            { facts =
                                { session = receipt.session
                                  binding = binding directory
                                  prefix = body "instruction"
                                  purpose = ModelPurpose.Respond
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  prefixDigest = "prefix"
                                  tools = [ declaration ]
                                  inputs = [ receipt.entry ] }
                              conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs []
                              envelopes = [] }

                        let call, observation = store.BeginModelStep(request, Instant 1L) |> ok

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
                                    observation.id,
                                    returned,
                                    (fun _ _ -> invalidOp "injected failure"),
                                    Instant 2L
                                )
                                |> ignore)
                            "failure after a child insert rolls back"

                        Expect.equal (store.Observations() |> ok) [ observation ] "observation completion rolls back"
                        Expect.equal (store.Calls() |> ok) [ call, CallState.Running ] "no child call survives"

                        Expect.equal
                            ((store.PendingInputs receipt.session |> ok).Length)
                            1
                            "input consumption rolls back"

                        let completed, children, replies =
                            store.CommitTurn(
                                limits,
                                observation.id,
                                returned,
                                (fun _ _ -> Ok(CallResources.execution None)),
                                Instant 2L
                            )
                            |> ok

                        Expect.isGreaterThan
                            completed.position
                            observation.position
                            "outcome receives a completion position"

                        Expect.isLessThan
                            completed.position
                            children.Head.position
                            "model outcome precedes its actions"

                        Expect.isEmpty (store.PendingInputs receipt.session |> ok) "input is consumed only on success"
                        Expect.equal replies [ body "progress" ] "committed text is returned for publication"
                        Expect.equal children.Length 1 "only the external tool requires a new Call"

                        Expect.equal
                            (store.Observations() |> ok).Length
                            1
                            "root text creates no delivery CallObservation") ] ]
