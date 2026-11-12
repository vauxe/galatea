module Galatea.Runtime.CommittedHistoryTests

open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private admission directory id text =
    { requestId = id
      selector = "test"
      requestedWorkdir = None
      binding =
        { binding directory [ "sum" ] with
            model = "scripted" }
      content = body text }

let private admittedTool (store: Store) directory name =
    let admitted =
        { admission directory "request" "run the tool" with
            binding =
                { (admission directory "request" "").binding with
                    tools = set [ name ] } }

    let receipt = store.AdmitMessage(limits, admitted) |> ok

    let decl =
        { declaration name with
            description = "sum"
            contractKey = "sum-v1" }

    let _, model =
        store.BeginModelStep(sessionRequest store receipt.session [ decl ], Instant 1L)
        |> ok

    let args = if name = "check" then """{"name":"artifact"}""" else "{}"

    let _, calls, _ =
        store.CommitTurn(limits, model.id, response [ toolCallArgs "native-tool" name args ], allowExec, Instant 2L)
        |> ok

    let call = List.exactlyOne calls
    let _, observation = store.StartTool(call.id, Instant 3L) |> ok
    receipt.session, call, observation

let tests =
    testList
        "committed history"
        [ testList
              "integration"
              [ storeCase
                    "history pages preserve mixed records and input ownership after payload retention"
                    (fun store directory ->
                        let earlier =
                            store.AdmitMessage(limits, admission directory "earlier" "earlier input") |> ok

                        let session, tool, observation = admittedTool store directory "sum"

                        store.CompleteTool(
                            limits,
                            observation.id,
                            CallOutcome.Returned(Some(body "result")),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        controlAt store session "pause" (Instant 5L) SessionControl.Pause |> ignore

                        let foreign =
                            store.AdmitMessage(
                                limits,
                                { admission directory "foreign" "private" with
                                    selector = "other" }
                            )
                            |> ok

                        let read () =
                            store.ConversationPage(session, None, None, None, None, 32) |> ok

                        let page = read ()

                        Expect.equal
                            (page.entries |> List.map _.kind |> Set.ofList)
                            (set
                                [ ConversationKind.Input
                                  ConversationKind.Control
                                  ConversationKind.Call
                                  ConversationKind.Observation ])
                            "all record kinds survive"

                        for record in page.entries do
                            Expect.equal
                                (store.ConversationRecord(
                                    ConversationKind.key record.kind + ":" + record.id,
                                    session = session
                                 )
                                 |> ok)
                                (Some record)
                                "page agrees with exact read"

                        Expect.isFalse
                            (page.entries |> List.exists (fun row -> row.id = EntryId.toText foreign.entry))
                            "Session boundary holds"

                        let parent = tool.parent |> Option.get

                        let model =
                            page.entries
                            |> List.find (fun row -> row.kind = ConversationKind.Call && row.id = CallId.toText parent)

                        Expect.equal model.includedInputs.Length 2 "model call owns both dispatched inputs"
                        Expect.equal model.includedInputs.Head earlier.entry "input association retains arrival order"

                        let child =
                            page.entries
                            |> List.find (fun row ->
                                row.kind = ConversationKind.Call && row.id = CallId.toText tool.id)

                        Expect.isEmpty child.includedInputs "tool does not inherit model inputs"

                        let related =
                            store.ConversationPage(session, None, None, Some(CallId.toText parent), None, 32)
                            |> ok

                        Expect.equal
                            (related.entries |> List.map (fun row -> row.kind, row.id) |> Set.ofList)
                            (set
                                [ ConversationKind.Call, CallId.toText parent
                                  ConversationKind.Observation, CallId.toText parent
                                  ConversationKind.Call, CallId.toText tool.id ])
                            "parent filter retains call observation and child"

                        store.Transact(fun tx ->
                            StoreRecords.execute
                                tx
                                "UPDATE observations SET payload = NULL WHERE id = @id;"
                                [ "@id", box (CallId.toText tool.id) ]
                            |> ignore)
                        |> ok

                        let retained =
                            (read ()).entries
                            |> List.find (fun row ->
                                row.kind = ConversationKind.Observation && row.id = CallId.toText tool.id)

                        Expect.equal
                            retained.payload
                            ConversationPayload.Unavailable
                            "missing outcome cannot fall back to call payload"

                        Expect.equal retained.call (Some tool) "call identity remains available")
                storeCase
                    "context-only input stays idle and visible reasoning survives committed history"
                    (fun store directory ->
                        let bounded = VisibleReasoningCapture(65_536)
                        bounded.Append(String.replicate 65_535 "x" + "😀")

                        Expect.equal
                            (bounded.Snapshot())
                            (String.replicate 65_535 "x")
                            "the cap never cuts a surrogate pair"

                        let emoji = "😀"
                        let split = VisibleReasoningCapture(6)
                        split.Append("abc" + emoji.Substring(0, 1))
                        split.Append(emoji.Substring(1) + "z")
                        Expect.equal (split.Snapshot()) "abc😀z" "a scalar split across deltas is retained atomically"

                        let splitAtCap = VisibleReasoningCapture(65_536)
                        splitAtCap.Append(String.replicate 65_535 "x" + emoji.Substring(0, 1))
                        splitAtCap.Append(emoji.Substring(1) + "z")

                        Expect.equal
                            (splitAtCap.Snapshot())
                            (String.replicate 65_535 "x")
                            "a split scalar at the cap stops the prefix"

                        let contextual =
                            store.AdmitMessage(
                                limits,
                                admission directory "shell" "captured output",
                                contextOnly = """{"command":"printf hi","exit_code":0}"""
                            )
                            |> ok

                        Expect.isFalse
                            (store.HasUsefulInput contextual.session |> ok)
                            "context-only text does not wake the model"

                        Expect.equal
                            (store.SessionState contextual.session |> ok)
                            SessionState.Idle
                            "new Session stays idle"

                        let guidance =
                            store.AdmitMessage(limits, admission directory "next" "continue") |> ok

                        Expect.equal
                            (store.PendingInputs guidance.session |> ok).Length
                            2
                            "context-only text queued for next turn"

                        let _, observation =
                            store.BeginModelStep(sessionRequest store guidance.session [], Instant 1L) |> ok

                        let returned =
                            { response [ ModelItem.Text(body "one"); ModelItem.Text(body "two") ] with
                                visibleReasoning = Some "visible summary" }

                        store.CommitTurn(
                            limits,
                            observation.id,
                            returned,
                            (fun _ _ -> failtest "unexpected tool"),
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        let page =
                            store.ConversationPage(guidance.session, None, None, None, None, 32) |> ok

                        Expect.isTrue
                            (page.entries
                             |> List.exists (fun record ->
                                 match record.payload with
                                 | ConversationPayload.Input input ->
                                     match input.kind with
                                     | InputKind.ContextOnly metadata -> metadata.Contains("printf hi")
                                     | _ -> false
                                 | _ -> false))
                            "context source metadata remains readable"

                        Expect.isTrue
                            (page.entries
                             |> List.exists (fun record ->
                                 match record.payload with
                                 | ConversationPayload.CallObservation stored ->
                                     match stored.outcome with
                                     | Some(CallOutcome.Returned(InvocationOutput.Model answer)) ->
                                         answer.visibleReasoning = Some "visible summary" && answer.items.Length = 2
                                     | _ -> false
                                 | _ -> false))
                            "summary and complete neutral text items are retained") ] ]
