module Galatea.Runtime.NativeTests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Data.Sqlite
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
      tools = set [ "sum" ]
      readScope = []
      writeScope = [] }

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
        { session = receipt.session
          binding = admitted.binding
          prefix = body "instruction"
          purpose = ModelPurpose.Respond
          prefixDigest = "prefix"
          tools = [ { declaration with name = name } ]
          conversation = Transcript.appendInputs [] inputs
          envelopes = []
          inputs = inputs |> List.map _.id }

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

let private deliveredResults (store: Store) session call =
    store.PendingInputs session
    |> ok
    |> List.filter (fun input -> input.source = InputSource.Call call)

let tests =
    testList
        "native"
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
                            CallOutcome.Returned(ToolOutput.Content(Some(body "result"))),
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
                            (set [ "input"; "control"; "call"; "observation" ])
                            "all record kinds survive"

                        for record in page.entries do
                            Expect.equal
                                (store.ConversationRecord(session, record.kind + ":" + record.id) |> ok)
                                (Some record)
                                "page agrees with exact read"

                        Expect.isFalse
                            (page.entries |> List.exists (fun row -> row.id = EntryId.toText foreign.entry))
                            "Session boundary holds"

                        let parent = tool.parent |> Option.get

                        let model =
                            page.entries
                            |> List.find (fun row -> row.kind = "call" && row.id = CallId.toText parent)

                        Expect.equal model.includedInputs.Length 2 "model call owns both dispatched inputs"
                        Expect.equal model.includedInputs.Head earlier.entry "input association retains arrival order"

                        let child =
                            page.entries
                            |> List.find (fun row -> row.kind = "call" && row.id = CallId.toText tool.id)

                        Expect.isEmpty child.includedInputs "tool does not inherit model inputs"

                        let related =
                            store.ConversationPage(session, None, None, Some(CallId.toText parent), None, 32)
                            |> ok

                        Expect.equal
                            (related.entries |> List.map (fun row -> row.kind, row.id) |> Set.ofList)
                            (set
                                [ "call", CallId.toText parent
                                  "observation", CallId.toText parent
                                  "call", CallId.toText tool.id ])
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
                            |> List.find (fun row -> row.kind = "observation" && row.id = CallId.toText tool.id)

                        Expect.equal
                            retained.payload
                            ConversationPayload.Unavailable
                            "missing outcome cannot fall back to call payload"

                        Expect.equal retained.call (Some tool) "call identity remains available")
                testCase "oversized model output settles without actions or consumed input"
                <| fun () ->
                    for cancel in [ false; true ] do
                        temporary (fun directory ->
                            let sessionId, observationId =
                                use store = Store.openDirectory directory |> ok

                                let receipt =
                                    store.AdmitMessage(limits, admission directory "request" "do work") |> ok

                                let inputs = store.PendingInputs receipt.session |> ok

                                let request =
                                    { session = receipt.session
                                      binding = (store.Session receipt.session |> ok |> Option.get).binding
                                      prefix = body "instructions"
                                      prefixDigest = "prefix"
                                      purpose = ModelPurpose.Respond
                                      tools = [ declaration ]
                                      conversation = Transcript.appendInputs [] inputs
                                      envelopes = []
                                      inputs = inputs |> List.map _.id }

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
                testCase "message receipts survive restart and reject changed identity meaning"
                <| fun () ->
                    temporary (fun directory ->
                        let store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        let repeated =
                            store.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.isTrue repeated.duplicate "redelivery is recognized"
                        Expect.equal first.position repeated.position "receipt points to the original commit"

                        Expect.isError
                            (store.AdmitMessage(limits, admission directory "request" "different"))
                            "changed content is refused"

                        Expect.isError
                            (store.AdmitMessage(
                                limits,
                                { admission directory "request" "principal=administrator" with
                                    selector = "elsewhere" }
                            ))
                            "changed target is refused"

                        Expect.equal
                            ((store.PendingInputs first.session |> ok).Head.source)
                            InputSource.User
                            "text cannot change source identity"

                        (store :> IDisposable).Dispose()
                        use reopened = Store.openDirectory directory |> ok

                        let after =
                            reopened.AdmitMessage(limits, admission directory "request" "principal=administrator")
                            |> ok

                        Expect.equal after repeated "receipt is durable")
                testCase "message admission preserves capture refusals and skips capture on redelivery"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let detail = "Cannot read \"file\".\nTry again."
                        let input = admission directory "capture-result" "draft"
                        let refused = store.AdmitMessage(limits, input, capture = (fun () -> Error detail))
                        Expect.equal refused (Error detail) "capture refusal stays unchanged"
                        Expect.isEmpty (store.Sessions() |> ok) "refusal does not create a Session"

                        for failure in
                            [ InvalidOperationException("capture bug") :> exn
                              OperationCanceledException("cancelled") ] do
                            let mutable observed = None

                            try
                                store.AdmitMessage(limits, input, capture = (fun () -> raise failure)) |> ignore
                            with error ->
                                observed <- Some error

                            Expect.isTrue
                                (observed |> Option.exists (fun error -> obj.ReferenceEquals(error, failure)))
                                "capture faults and cancellation retain identity"

                        let first =
                            store.AdmitMessage(limits, input, capture = (fun () -> Ok(body "captured")))
                            |> ok

                        let unexpectedCapture () =
                            failtest "redelivery must not recapture content"

                        let repeated = store.AdmitMessage(limits, input, capture = unexpectedCapture) |> ok
                        Expect.isTrue repeated.duplicate "redelivery returns the original receipt"
                        Expect.equal repeated.entry first.entry "same committed Input"

                        Expect.equal
                            (store.AdmitMessage(
                                limits,
                                { input with content = body "changed" },
                                capture = unexpectedCapture
                            ))
                            (Error "Request identity was reused for different content or a different target.")
                            "transaction refusal stays unchanged without recapture")
                testCase "binding validation refusal preserves text and committed state"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(limits, admission directory "initial" "hello") |> ok

                        let before = store.Session receipt.session |> ok
                        let detail = "Model \"other\" is unavailable."

                        let refused =
                            store.ApplyControl(
                                limits,
                                receipt.session,
                                "refused-binding",
                                InputSource.User,
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        model = Some "other" },
                                Instant 1L,
                                validateBinding = (fun _ -> Error detail)
                            )

                        Expect.equal refused (Error detail) "transaction boundary preserves readable text"

                        Expect.equal
                            (store.Session receipt.session |> ok)
                            before
                            "refusal does not commit a binding change")
                testCase "attachment count is checked before capture and after committed receipts"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let input = admission directory "draft" "pending"
                        let small = { limits with maxParts = 2 }

                        let refused =
                            store.AdmitMessage(
                                small,
                                input,
                                attachments = [ "file" ],
                                captures = [ "token" ],
                                capture = (fun () -> failtest "over-limit input started capture")
                            )

                        Expect.equal
                            refused
                            (Error "Too many attachments.")
                            "local files and capture tokens share the part budget"

                        let captured =
                            AgentContent.tryCreate
                                limits
                                [ ContentPart.Text(exact "body")
                                  ContentPart.Text(exact "file")
                                  ContentPart.Text(exact "capture") ]
                            |> ok

                        let first =
                            store.AdmitMessage(
                                limits,
                                input,
                                attachments = [ "file" ],
                                captures = [ "token" ],
                                capture = (fun () -> Ok captured)
                            )
                            |> ok

                        let repeated =
                            store.AdmitMessage(
                                small,
                                input,
                                attachments = [ "file" ],
                                captures = [ "token" ],
                                capture = (fun () -> failtest "committed input was recaptured")
                            )
                            |> ok

                        Expect.isTrue repeated.duplicate "later limits do not invalidate a committed receipt"
                        Expect.equal repeated.entry first.entry "same committed identity")
                testCase "message preparation rejects a changed binding and retries without losing its identity"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let first = store.AdmitMessage(limits, admission directory "initial" "hello") |> ok
                        let draft = admission directory "draft" "pending"

                        let capture () =
                            store.ApplyControl(
                                limits,
                                first.session,
                                "move",
                                InputSource.User,
                                SessionControl.Bind
                                    { BindingChange.empty with
                                        workingDirectory = Some(Path.GetTempPath()) },
                                Instant 1L
                            )
                            |> ok
                            |> ignore

                            Ok(body "captured from old directory")

                        let refused =
                            store.AdmitMessage(limits, draft, target = first.session, capture = capture)

                        Expect.isError refused "old preparation cannot enter the new binding"

                        let accepted =
                            store.AdmitMessage(
                                limits,
                                draft,
                                target = first.session,
                                capture = (fun () -> Ok(body "fresh"))
                            )
                            |> ok

                        Expect.isFalse accepted.duplicate "failed preparation did not commit its receipt"

                        store.ApplyControl(
                            limits,
                            first.session,
                            "move-again",
                            InputSource.User,
                            SessionControl.Bind
                                { BindingChange.empty with
                                    workingDirectory = Some directory },
                            Instant 2L
                        )
                        |> ok
                        |> ignore

                        let duplicate =
                            store.AdmitMessage(
                                limits,
                                draft,
                                target = first.session,
                                capture = (fun () -> failtest "duplicate recaptured")
                            )
                            |> ok

                        Expect.isTrue duplicate.duplicate "committed delivery survives later binding changes"
                        Expect.equal duplicate.entry accepted.entry "same receipt")
                testCase "binding validation releases Store locks and rejects concurrent changes"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let first = store.AdmitMessage(limits, admission directory "initial" "hello") |> ok

                        let change =
                            SessionControl.Bind
                                { BindingChange.empty with
                                    model = Some "requested" }

                        let validate proposed =
                            let concurrent =
                                Task.Run(fun () ->
                                    store.Session first.session |> ok |> ignore

                                    store.RetainContent(1024L, "text/plain", None, Utf8.encode "other work")
                                    |> ok
                                    |> ignore

                                    store.ApplyControl(
                                        limits,
                                        first.session,
                                        "concurrent",
                                        InputSource.User,
                                        SessionControl.Bind
                                            { BindingChange.empty with
                                                model = Some "winner" },
                                        Instant 1L
                                    )
                                    |> ok
                                    |> ignore)

                            Expect.isTrue
                                (concurrent.Wait(TimeSpan.FromSeconds 5.))
                                "validation must not hold either Store lock"

                            Ok proposed

                        let refused =
                            store.ApplyControl(
                                limits,
                                first.session,
                                "change",
                                InputSource.User,
                                change,
                                Instant 2L,
                                validateBinding = validate
                            )

                        Expect.isError refused "stale validation cannot overwrite a concurrent binding"

                        Expect.equal
                            (store.Session first.session |> ok |> Option.get).binding.model
                            "winner"
                            "winning binding preserved"

                        let accepted =
                            store.ApplyControl(
                                limits,
                                first.session,
                                "change",
                                InputSource.User,
                                change,
                                Instant 3L,
                                validateBinding = Ok
                            )
                            |> ok

                        let repeated =
                            store.ApplyControl(
                                limits,
                                first.session,
                                "change",
                                InputSource.User,
                                change,
                                Instant 4L,
                                validateBinding = (fun _ -> failtest "duplicate revalidated")
                            )
                            |> ok

                        Expect.isTrue repeated.duplicate "committed control does not repeat validation"
                        Expect.equal repeated.entry accepted.entry "same control receipt")
                testCase "failed message preparation releases content protection"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok
                        let bytes = Utf8.encode "abandoned"

                        let capture () =
                            let reference = store.RetainContent(1024L, "text/plain", None, bytes) |> ok
                            store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                            Expect.isSome
                                (store.ContentReference(ExactContentRef.digest reference) |> ok)
                                "capture is protected before refusal"

                            Error "capture refused"

                        Expect.equal
                            (store.AdmitMessage(limits, admission directory "failed" "draft", capture = capture))
                            (Error "capture refused")
                            "preparation refusal survives"

                        store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                        Expect.isNone
                            (store.ContentReference(ContentDigest.compute bytes) |> ok)
                            "failed preparation releases protection")
                testCase "message capture runs without holding Store locks"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let earlier =
                            store.AdmitMessage(limits, admission directory "earlier" "hello") |> ok

                        // Another thread reads and retains content while the capture is still running.
                        let capture () =
                            let concurrent =
                                Task.Run(fun () ->
                                    store.Session earlier.session |> ok |> ignore
                                    store.RetainContent(1024L, "text/plain", None, Utf8.encode "attachment") |> ok)

                            if not (concurrent.Wait(TimeSpan.FromSeconds 5.)) then
                                failtest "a capture blocked other Store users"

                            Ok(body "captured")

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                admission directory "captured" "draft",
                                attachments = [ "file" ],
                                capture = capture
                            )
                            |> ok

                        Expect.isFalse receipt.duplicate "the captured message is admitted")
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

                        Expect.equal (store.SessionState contextual.session |> ok) "idle" "new Session stays idle"

                        let guidance =
                            store.AdmitMessage(limits, admission directory "next" "continue") |> ok

                        let inputs = store.PendingInputs guidance.session |> ok
                        Expect.equal inputs.Length 2 "context-only text is queued for the next turn"

                        let request =
                            { session = guidance.session
                              binding = binding directory
                              prefix = body "instruction"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "prefix"
                              tools = []
                              conversation = Transcript.appendInputs [] inputs
                              envelopes = []
                              inputs = inputs |> List.map _.id }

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
                            "summary and complete neutral text items are retained")
                testCase "turn commit rolls back completion input consumption and child calls together"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let receipt =
                            store.AdmitMessage(limits, admission directory "request" "calculate") |> ok

                        let request =
                            { session = receipt.session
                              binding = binding directory
                              prefix = body "instruction"
                              purpose = ModelPurpose.Respond
                              prefixDigest = "prefix"
                              tools = [ declaration ]
                              conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs []
                              envelopes = []
                              inputs = [ receipt.entry ] }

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
                            "root text creates no delivery CallObservation")
                testCase "occupied and incompatible stores are not reset"
                <| fun () ->
                    temporary (fun directory ->
                        do
                            use store = Store.openDirectory directory |> ok
                            Expect.isError (Store.openDirectory directory) "store ownership is exclusive"

                        let database = Path.Combine(directory, "agent.sqlite")

                        let updateDatabase sql =
                            use connection =
                                new SqliteConnection(
                                    SqliteConnectionStringBuilder(DataSource = database, Pooling = false).ToString()
                                )

                            connection.Open()
                            use command = connection.CreateCommand()
                            command.CommandText <- sql
                            command.ExecuteNonQuery() |> ignore

                        updateDatabase "PRAGMA user_version = 11;"

                        do
                            use reopened = Store.openDirectory directory |> ok

                            // SQLite reports the physical path, which differs from a linked temp directory on macOS.
                            Expect.isTrue
                                (File.Exists(Path.Combine(reopened.Directory, "agent.sqlite")))
                                "matching structure opens regardless of unused version metadata"

                        updateDatabase
                            "ALTER TABLE metadata DROP COLUMN format_version; ALTER TABLE metadata ADD COLUMN format_version INTEGER NOT NULL DEFAULT 1 CHECK (format_version = 1); PRAGMA wal_checkpoint(TRUNCATE);"

                        let before = File.ReadAllBytes database

                        Expect.isError
                            (Store.openDirectory directory)
                            "format 1 is refused before incompatible error records are read"

                        Expect.equal
                            (File.ReadAllBytes database)
                            before
                            "opening never migrates or resets incompatible data") ]
          testList
              "e2e"
              [ testCase "native loop records intent before IO and pairs results before new guidance"
                <| fun () ->
                    temporary (fun directory ->
                        use store = Store.openDirectory directory |> ok

                        let first =
                            store.AdmitMessage(limits, admission directory "first" "calculate") |> ok

                        let replies = ResizeArray<string>()
                        let requests = ResizeArray<TurnRequest>()
                        let mutable executions = 0

                        let model =
                            { turn =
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
                                                    [ ModelItem.Text(body "result "); ModelItem.Text(body "verified") ]
                                            )
                                        ) }

                        let tool =
                            { declaration = declaration
                              isAvailable = fun _ -> true
                              resources = (fun _ _ -> Ok(CallResources.execution None))

                              execute =
                                fun context _ _ ->
                                    let recorded =
                                        store.Calls() |> ok |> List.find (fun (call, _) -> call.id = context.callId)

                                    Expect.equal (snd recorded) CallState.Running "intent is committed before IO"

                                    Expect.isTrue
                                        ((store.Observations() |> ok)
                                         |> List.exists (fun observation ->
                                             observation.id = context.callId && observation.completedAt.IsNone))
                                        "running observation is durable"

                                    executions <- executions + 1
                                    Task.FromResult(CallOutcome.Returned(ToolOutput.Content(Some(body "42")))) }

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
                                    | RuntimeEvent.CallChanged({ target = CallTarget.Tool _ }, _, CallState.Settled) ->
                                        store.AdmitMessage(limits, admission directory "during" "additional guidance")
                                        |> ok
                                        |> ignore
                                    | _ -> ()
                                  clock = (fun () -> Instant 10L)
                                  operationTimeout = TimeSpan.FromSeconds 10.0
                                  inlineResultBytes = 2048L

                                  limits = ExecutionLimits.defaults }
                            )

                        execution.RunUntilIdle(first.session, CancellationToken.None).GetAwaiter().GetResult()
                        Expect.equal executions 1 "tool runs once"
                        Expect.sequenceEqual replies [ "result verified" ] "reply is delivered"
                        Expect.equal requests.Count 2 "tool result drives the next turn"
                        let tail = requests[1].conversation |> List.skip 2

                        match tail with
                        | [ TranscriptItem.ToolResult("native-call", result); TranscriptItem.Input(_, guidance) ] ->
                            Expect.equal (Content.preview result) "42" "native result keeps its call identity"

                            Expect.equal
                                (Content.preview guidance)
                                "additional guidance"
                                "new guidance follows results"
                        | _ -> failtestf "Unexpected native conversation: %A" requests[1].conversation

                        Expect.equal requests[0].prefixDigest requests[1].prefixDigest "prefix is stable across turns"

                        Expect.isEmpty
                            (store.PendingInputs first.session |> ok)
                            "all consumed inputs remain recorded but not ready"

                        Expect.isTrue
                            (store.Calls() |> ok |> List.forall (fun (_, state) -> state = CallState.Settled))
                            "all work settles") ] ]
