module Galatea.Runtime.TurnCommitTests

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

let private buildRequest (store: Store) (receipt: EntryReceipt) =
    let inputs = store.PendingInputs receipt.session |> ok

    { facts =
        { session = receipt.session
          binding = (store.Session receipt.session |> ok |> Option.get).binding
          prefix = text "instructions"
          prefixDigest = "prefix"
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          tools = [ sumDecl ]
          inputs = inputs |> List.map _.id }
      conversation = Transcript.appendInputs [] inputs
      envelopes = [] }

let tests =
    testList
        "turn commit"
        [ testList
              "integration"
              [ testCase "oversized model output settles without actions or consumed input" (fun () ->
                    for cancel in [ false; true ] do
                        temporarySync (fun directory ->
                            let sessionId, observationId =
                                use store = Store.openDirectory directory |> ok

                                let receipt =
                                    store.AdmitMessage(smallLimits, admission directory "request" "do work") |> ok

                                let _, observation =
                                    store.BeginModelStep(buildRequest store receipt, Instant 1L) |> ok

                                if cancel then
                                    store.ApplyControl(
                                        smallLimits,
                                        receipt.session,
                                        "cancel",
                                        owner,
                                        SessionControl.Cancel,
                                        Instant 2L
                                    )
                                    |> ok
                                    |> ignore

                                    store.AdmitMessage(smallLimits, admission directory "fresh" "new guidance")
                                    |> ok
                                    |> ignore

                                let before = store.PendingInputs receipt.session |> ok

                                let output =
                                    { response
                                          [ toolCallArgs "call" "sum" "{}"
                                            ModelItem.Text(text (String.replicate 3000 "a"))
                                            ModelItem.Text(text (String.replicate 3000 "b")) ] with
                                        usage =
                                            { ModelUsage.unknown with
                                                inputTokens = Some 50000L } }

                                if not cancel then
                                    let charged = store.BudgetUsage receipt.session |> ok

                                    let trigger sql =
                                        store.Transact(fun tx -> StoreRecords.execute tx sql [] |> ignore) |> ok

                                    trigger
                                        "CREATE TRIGGER refuse_rejection BEFORE UPDATE OF completed ON observations WHEN NEW.completed = 1 BEGIN SELECT RAISE(ABORT, 'injected settlement failure'); END;"

                                    Expect.throwsT<StoreFailure>
                                        (fun () ->
                                            store.CommitTurn(
                                                smallLimits,
                                                observation.id,
                                                output,
                                                allowExec,
                                                Instant 3L
                                            )
                                            |> ignore)
                                        "failed rejection commits no partial state"

                                    Expect.equal
                                        (store.BudgetUsage receipt.session |> ok)
                                        charged
                                        "usage write rolls back"

                                    Expect.equal
                                        (store.Observations() |> ok |> List.exactlyOne).usage
                                        ModelUsage.unknown
                                        "usage is atomic"

                                    Expect.isFalse (store.Controls receipt.session |> ok).paused "pause rolls back"
                                    trigger "DROP TRIGGER refuse_rejection;"

                                let completed, tools, replies =
                                    store.CommitTurn(smallLimits, observation.id, output, allowExec, Instant 3L)
                                    |> ok

                                Expect.isEmpty tools "no partial dispatch"
                                Expect.isEmpty replies "no partial reply"
                                Expect.equal (store.PendingInputs receipt.session |> ok) before "inputs are unchanged"

                                Expect.isEmpty
                                    (store.Conversation(receipt.session, smallLimits) |> ok |> fst)
                                    "no context is appended"

                                Expect.equal (store.Calls() |> ok |> List.length) 1 "no tool invocation is saved"

                                Expect.equal
                                    (store.Controls receipt.session |> ok).paused
                                    (not cancel)
                                    "stale output cannot pause work"

                                Expect.isFalse
                                    (store.Controls receipt.session |> ok).compactRequested
                                    "output size does not request compaction"

                                Expect.equal completed.usage output.usage "usage survives payload rejection"

                                Expect.isGreaterThanOrEqual
                                    (store.BudgetUsage receipt.session |> ok)
                                    50000L
                                    "consumption stays charged"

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
                                "stored pause is preserved"))
                storeCase
                    "turn commit rolls back completion input consumption and child calls together"
                    (fun store directory ->
                        let receipt =
                            store.AdmitMessage(smallLimits, admission directory "request" "calculate") |> ok

                        let call, observation =
                            store.BeginModelStep(buildRequest store receipt, Instant 1L) |> ok

                        let returned =
                            response [ ModelItem.Text(text "progress"); toolCallArgs "t" "sum" "{}" ]

                        Expect.throwsT<StoreFailure>
                            (fun () ->
                                store.CommitTurn(
                                    smallLimits,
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
                            (store.PendingInputs receipt.session |> ok).Length
                            1
                            "input consumption rolls back"

                        let completed, children, replies =
                            store.CommitTurn(smallLimits, observation.id, returned, allowExec, Instant 2L)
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
                        Expect.equal replies [ text "progress" ] "committed text is returned for publication"
                        Expect.equal children.Length 1 "only the external tool requires a new Call"

                        Expect.equal
                            (store.Observations() |> ok).Length
                            1
                            "root text creates no delivery CallObservation") ] ]
