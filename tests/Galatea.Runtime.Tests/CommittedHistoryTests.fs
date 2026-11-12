module Galatea.Runtime.CommittedHistoryTests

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

let private admittedTool (store: Store) directory name =
    let admitted =
        { admission directory "request" "run the tool" with
            binding =
                { binding directory with
                    tools = set [ name ] } }

    let receipt = store.AdmitMessage(limits, admitted) |> ok
    let inputs = store.PendingInputs receipt.session |> ok

    let request =
        { facts =
            { session = receipt.session
              binding = admitted.binding
              prefix = body "instruction"
              purpose = ModelPurpose.Respond
              imageDetailPolicy = ImageDetailPolicy.PerImage
              prefixDigest = "prefix"
              tools = [ { declaration with name = name } ]
              inputs = inputs |> List.map _.id }
          conversation = Transcript.appendInputs [] inputs
          envelopes = [] }

    let _, model = store.BeginModelStep(request, Instant 1L) |> ok

    let _, calls, _ =
        store.CommitTurn(
            limits,
            model.id,
            response
                [ ModelItem.ToolCall
                      { providerCallId = "native-tool"
                        name = name
                        arguments = exact (if name = "check" then """{"name":"artifact"}""" else "{}") } ],
            (fun _ _ -> Ok(CallResources.execution None)),
            Instant 2L
        )
        |> ok

    let call = List.exactlyOne calls
    let _, observation = store.StartTool(call.id, Instant 3L) |> ok
    receipt.session, call, observation

let tests =
    testList
        "committed history"
        [ testList
              "integration"
              [ testCase "history pages preserve mixed records and input ownership after payload retention"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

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

                        store.ApplyControl(
                            limits,
                            session,
                            "pause",
                            InputSource.User,
                            SessionControl.Pause,
                            Instant 5L
                        )
                        |> ok
                        |> ignore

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
                testCase "context-only input stays idle and visible reasoning survives committed history"
                <| fun () ->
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

                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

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

                        let inputs = store.PendingInputs guidance.session |> ok
                        Expect.equal inputs.Length 2 "context-only text is queued for the next turn"

                        let request =
                            { facts =
                                { session = guidance.session
                                  binding = binding directory
                                  prefix = body "instruction"
                                  purpose = ModelPurpose.Respond
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  prefixDigest = "prefix"
                                  tools = []
                                  inputs = inputs |> List.map _.id }
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = [] }

                        let _, observation = store.BeginModelStep(request, Instant 1L) |> ok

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
