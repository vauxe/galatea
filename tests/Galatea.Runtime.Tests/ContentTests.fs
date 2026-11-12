module Galatea.Runtime.ContentTests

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
    { maxParts = 2
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 512L }

let private body value = Content.text limits value |> ok

let private exact value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> ok

let private source = InputSource.User

let private request directory =
    { facts =
        { session = SessionId.derive [ "context-estimate" ] |> ok
          purpose = ModelPurpose.Respond
          imageDetailPolicy = ImageDetailPolicy.PerImage
          binding =
            { model = "scripted"
              dialect = "test"
              reasoningEffort = None
              workingDirectory = directory
              tools = Set.empty }
          prefix = body "instructions"
          prefixDigest = "prefix"
          tools = []
          inputs = [] }
      conversation = []
      envelopes = [] }

let private temporary action =
    let path =
        Path.Combine(Path.GetTempPath(), "galatea-content-" + Guid.NewGuid().ToString("N"))

    Directory.CreateDirectory path |> ignore

    try
        use store = Store.openDirectory path |> ok
        action path store
    finally
        Directory.Delete(path, true)

let private compactionFixture (store: Store) path id historyText =
    let template = request path

    let receipt =
        store.AdmitMessage(
            limits,
            { requestId = id
              selector = "test"
              requestedWorkdir = None
              binding = template.binding
              content = body historyText }
        )
        |> ok

    let first =
        { template with
            facts =
                { template.facts with
                    session = receipt.session
                    inputs = [ receipt.entry ] }
            conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs [] }

    let _, firstObservation = store.BeginModelStep(first, Instant 1L) |> ok

    let response =
        { items = [ ModelItem.Text(body "Done.") ]
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.Natural
          usage = ModelUsage.unknown }

    store.CommitTurn(limits, firstObservation.id, response, (fun _ _ -> Error "no tools"), Instant 2L)
    |> ok
    |> ignore

    let history, envelopes = store.Conversation(receipt.session, limits) |> ok

    let ordinary =
        { first with
            facts = { first.facts with inputs = [] }
            conversation = history
            envelopes = envelopes }

    let compact =
        store.CompactionRequest(ordinary, history.Length, 128_000L, 96_000L, limits)
        |> ok
        |> Option.get

    receipt.session, history, response, compact

let tests =
    testList
        "content"
        [ testList
              "unit"
              [ testCase "turn plans never send a request that cannot fit and never drop forced compaction"
                <| fun () ->
                    let policy =
                        { ContextPolicy.defaults with
                            windowTokens = 1000L
                            thresholdTokens = 600L }

                    let maxOutput = 200L

                    // Every boundary of the threshold and the window, with each flag combination.
                    for estimated in [ 0L; 599L; 600L; 601L; 799L; 800L; 801L; 2000L ] do
                        for compactRequested in [ false; true ] do
                            for rejected in [ false; true ] do
                                for available in [ false; true ] do
                                    let plan =
                                        Context.turnPlan policy maxOutput compactRequested rejected estimated available

                                    let fits = estimated + maxOutput <= policy.windowTokens

                                    let wanted =
                                        Context.wantsCompaction policy maxOutput compactRequested rejected estimated

                                    if plan = TurnPlan.Send then
                                        Expect.isTrue fits "a sent request reserves its output"

                                    if plan = TurnPlan.Compact then
                                        Expect.isTrue (wanted && available) "compaction needs a reason and a cut"

                                    if wanted && available then
                                        Expect.equal plan TurnPlan.Compact "an available cut is always used"

                                    if rejected && not available then
                                        Expect.equal
                                            plan
                                            TurnPlan.Refuse
                                            "a provider rejection requires a smaller request"
                                    elif compactRequested && not available then
                                        Expect.equal
                                            plan
                                            TurnPlan.Unchanged
                                            "manual compaction reports an unchanged context"

                                    if not wanted then
                                        Expect.equal plan TurnPlan.Send "small requests send unchanged"

                                    if wanted && not available && not compactRequested && not rejected then
                                        Expect.equal
                                            plan
                                            (if fits then TurnPlan.Send else TurnPlan.FitPending)
                                            "without a cut, fitting requests send and others defer messages"
                testCase "context estimates count original UTF-8 rather than storage escapes"
                <| fun () ->
                    let plain =
                        { request "/tmp" with
                            conversation = [ TranscriptItem.Input(source, body (String.replicate 400 "aaaaaa")) ] }

                    for value in [ "你好"; "\"\"\"\"\"\""; "\n\n\n\n\n\n" ] do
                        let escaped =
                            { plain with
                                conversation = [ TranscriptItem.Input(source, body (String.replicate 400 value)) ] }

                        Expect.equal
                            (Context.estimate escaped)
                            (Context.estimate plain)
                            "equal visible UTF-8 byte lengths have equal estimates"

                        Expect.isLessThan
                            (Context.estimate escaped)
                            (int64
                                (Serialization.encode (
                                    escaped.prefix,
                                    escaped.tools,
                                    escaped.conversation,
                                    escaped.envelopes
                                ))
                                    .Length)
                            "escaped storage records are not the model input"
                testCase "context estimates include schemas calls sources and opaque replay without ledger metadata"
                <| fun () ->
                    let original = request "/tmp"

                    let tool =
                        { name = "lookup"
                          description = "Look up a record"
                          inputSchema = exact "{}"
                          contractKey = "v1" }

                    let call =
                        { providerCallId = "call-1"
                          name = tool.name
                          arguments = exact "{}" }

                    let envelope =
                        { startIndex = 0
                          itemCount = 0
                          outputTokens = None
                          dialect = "test"
                          model = "scripted"
                          prefixDigest = "prefix"
                          predecessorsRemoved = false
                          content = exact "opaque replay" }

                    let complete =
                        { original with
                            facts = { original.facts with tools = [ tool ] }
                            conversation =
                                [ TranscriptItem.Input(source, body "question")
                                  TranscriptItem.ToolCall call
                                  TranscriptItem.ToolResult(call.providerCallId, body "result") ]
                            envelopes = [ envelope ] }

                    let metadata = String.replicate 1000 "internal"

                    let changedMetadata =
                        { complete with
                            facts =
                                { complete.facts with
                                    tools = [ { tool with contractKey = metadata } ] }
                            envelopes =
                                [ { envelope with
                                      prefixDigest = metadata
                                      model = metadata
                                      dialect = metadata } ] }

                    Expect.equal
                        (Context.estimate changedMetadata)
                        (Context.estimate complete)
                        "ledger metadata is excluded"

                    let expandedSchema =
                        { complete with
                            facts =
                                { complete.facts with
                                    tools =
                                        [ { tool with
                                              inputSchema = exact (String.replicate 1000 "s") } ] } }

                    let expandedCall =
                        { complete with
                            conversation =
                                complete.conversation
                                |> List.map (function
                                    | TranscriptItem.ToolCall value ->
                                        TranscriptItem.ToolCall
                                            { value with
                                                arguments = exact (String.replicate 1000 "a") }
                                    | item -> item) }

                    let expandedEnvelope =
                        { complete with
                            envelopes =
                                [ { envelope with
                                      content = exact (String.replicate 1000 "e") } ] }

                    for expanded in [ expandedSchema; expandedCall; expandedEnvelope ] do
                        Expect.isGreaterThan
                            (Context.estimate expanded)
                            (Context.estimate complete)
                            "each schema, argument and opaque replay payload is reserved"

                    let attributed =
                        { complete with
                            conversation = [ TranscriptItem.Input(InputSource.Runtime metadata, body "question") ] }

                    Expect.isGreaterThan
                        (Context.estimate attributed)
                        (Context.estimate complete)
                        "source attribution remains visible to the model"
                testCase "context estimates reserve images and count reference previews rather than object bytes"
                <| fun () ->
                    let reference =
                        ExactContentRef.tryCreate
                            (ContentDigest.compute [| 1uy |])
                            "image/png"
                            1_000_000L
                            (Some(exact "preview"))
                        |> ok

                    let withPart part =
                        { request "/tmp" with
                            conversation =
                                [ TranscriptItem.AssistantText(AgentContent.tryCreate limits [ part ] |> ok) ] }

                    let referred = withPart (ContentPart.Reference reference) |> Context.estimate
                    let image = withPart (ContentPart.Media reference) |> Context.estimate
                    Expect.equal (image - referred) 8192L "the existing image allowance is retained"
                    Expect.isLessThan referred 2000L "the referenced million-byte object is not inline content"
                testCase "reported response usage estimates replay once and keeps tool results separate"
                <| fun () ->
                    let envelope =
                        { startIndex = 1
                          itemCount = 2
                          outputTokens = Some 60L
                          dialect = "test"
                          model = "scripted"
                          prefixDigest = "prefix"
                          predecessorsRemoved = false
                          content = exact (String.replicate 5000 "e") }

                    let call =
                        { providerCallId = "call-1"
                          name = "lookup"
                          arguments = exact "{}" }

                    let replay text =
                        { request "/tmp" with
                            conversation =
                                [ TranscriptItem.Input(source, body "question")
                                  TranscriptItem.AssistantText(body text)
                                  TranscriptItem.ToolCall call
                                  TranscriptItem.ToolResult(call.providerCallId, body "result") ]
                            envelopes = [ envelope ] }

                    let small = replay "answer"
                    let large = replay (String.replicate 4000 "a")

                    Expect.equal
                        (Context.estimate large)
                        (Context.estimate small)
                        "the covered response uses its recorded usage"

                    Expect.equal
                        (Context.estimate
                            { large with
                                envelopes =
                                    [ { envelope with
                                          content = exact "short native replay" } ] })
                        (Context.estimate large)
                        "opaque transport size is not billed a second time"

                    Expect.equal
                        (Context.estimate
                            { large with
                                envelopes =
                                    [ { envelope with
                                          outputTokens = Some 100L } ] }
                         - Context.estimate large)
                        40L
                        "the estimate tracks reported response usage"

                    let withResult =
                        { large with
                            conversation =
                                large.conversation
                                |> List.map (function
                                    | TranscriptItem.ToolResult(id, _) ->
                                        TranscriptItem.ToolResult(id, body (String.replicate 4000 "r"))
                                    | item -> item) }

                    Expect.isGreaterThan
                        (Context.estimate withResult)
                        (Context.estimate large)
                        "tool results outside the response span are still reserved"

                    let separate =
                        { large with
                            envelopes =
                                [ { envelope with itemCount = 1 }
                                  { envelope with
                                      startIndex = 2
                                      itemCount = 1
                                      outputTokens = Some 20L } ] }

                    Expect.isLessThan
                        (Context.estimate separate)
                        (Context.estimate
                            { separate with
                                envelopes = separate.envelopes |> List.map (fun e -> { e with outputTokens = None }) })
                        "adjacent disjoint response spans both use their own measurements"
                testCase "unusable replay measurements retain conservative content estimates"
                <| fun () ->
                    let envelope =
                        { startIndex = 1
                          itemCount = 1
                          outputTokens = None
                          dialect = "test"
                          model = "scripted"
                          prefixDigest = "prefix"
                          predecessorsRemoved = false
                          content = exact (String.replicate 1000 "e") }

                    let baseline =
                        { request "/tmp" with
                            conversation =
                                [ TranscriptItem.Input(source, body "question")
                                  TranscriptItem.AssistantText(body (String.replicate 1000 "a"))
                                  TranscriptItem.ToolResult("call", body "result") ]
                            envelopes = [ envelope ] }

                    let measured =
                        { envelope with
                            outputTokens = Some 20L }

                    for invalid in
                        [ { measured with outputTokens = Some 0L }
                          { measured with model = "different" }
                          { measured with dialect = "different" }
                          { measured with startIndex = -1 }
                          { measured with startIndex = 4 }
                          { measured with itemCount = -1 }
                          { measured with
                              itemCount = Int32.MaxValue }
                          { measured with startIndex = 0 }
                          { measured with itemCount = 2 } ] do
                        Expect.equal
                            (Context.estimate
                                { baseline with
                                    envelopes = [ invalid ] })
                            (Context.estimate baseline)
                            "unknown, mismatched or unsafe spans cannot suppress content"

                    let overlap =
                        { baseline with
                            envelopes = [ measured; measured ] }

                    Expect.equal
                        (Context.estimate overlap)
                        (Context.estimate
                            { baseline with
                                envelopes = [ envelope; envelope ] })
                        "overlapping spans both retain their raw fallback"

                    let reasoningOnly =
                        { measured with
                            startIndex = baseline.conversation.Length
                            itemCount = 0 }

                    Expect.isGreaterThan
                        (Context.estimate
                            { baseline with
                                envelopes = [ reasoningOnly ] })
                        (Context.estimate { baseline with envelopes = [] })
                        "reasoning-only usage contributes without hiding a neutral item" ]
          testList
              "integration"
              [ testCase "result presentation preserves content identity when registration fails"
                <| fun () ->
                    temporary (fun _ store ->
                        store.Transact(fun transaction ->
                            StoreRecords.execute
                                transaction
                                "CREATE TEMP TRIGGER refuse_content BEFORE INSERT ON content_objects BEGIN SELECT RAISE(ABORT, 'injected registration failure'); END;"
                                []
                            |> ignore)
                        |> ok

                        let text = String.replicate 1000 "result"
                        let presented = store.PresentContent(limits, 10L, Content.resultText text) |> ok
                        let reference = AgentContent.references presented |> List.exactlyOne

                        Expect.equal
                            (ExactContentRef.digest reference)
                            (ContentDigest.compute (Utf8.encode text))
                            "known result retains its identity"

                        Expect.isNone
                            (store.ContentReference(ExactContentRef.digest reference) |> ok)
                            "unavailable content has no registered object")
                testCase "image policy controls pending fit and durable budget reservations"
                <| fun () ->
                    temporary (fun path store ->
                        let template = request path
                        let reference = store.RetainContent(32L, "image/png", None, [| 1uy |]) |> ok
                        let image = AgentContent.tryCreate limits [ ContentPart.Media reference ] |> ok

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                { requestId = "image-budget"
                                  selector = "test"
                                  requestedWorkdir = None
                                  binding = template.binding
                                  content = image }
                            )
                            |> ok

                        let pending = store.PendingInputs receipt.session |> ok

                        let turn =
                            { template with
                                facts =
                                    { template.facts with
                                        session = receipt.session
                                        imageDetailPolicy = ImageDetailPolicy.Original
                                        inputs = [ receipt.entry ] }
                                conversation = Transcript.appendInputs [] pending }

                        let output = ExecutionLimits.defaults.maxOutputTokens

                        let highBudget =
                            Context.estimate
                                { turn with
                                    facts =
                                        { turn.facts with
                                            imageDetailPolicy = ImageDetailPolicy.HighOnly } }
                            + output

                        let originalBudget = Context.estimate turn + output

                        Expect.isError
                            (Context.fitPending highBudget output turn pending)
                            "original images cannot use the high allowance"

                        let fitted = Context.fitPending originalBudget output turn pending |> ok
                        Expect.equal fitted turn "fitting pending input preserves the current policy and exact history"

                        let budget id value =
                            store.ApplyControl(
                                limits,
                                receipt.session,
                                id,
                                source,
                                SessionControl.Budget value,
                                Instant 1L
                            )
                            |> ok
                            |> ignore

                        budget "high-budget" highBudget

                        Expect.isError
                            (store.BeginModelStep(turn, Instant 2L))
                            "dispatch also refuses the insufficient budget"

                        Expect.equal (store.BudgetUsage receipt.session |> ok) 0L "refusal reserves no tokens"
                        budget "original-budget" originalBudget
                        store.BeginModelStep(turn, Instant 3L) |> ok |> ignore

                        Expect.equal
                            (store.BudgetUsage receipt.session |> ok)
                            originalBudget
                            "dispatch reserves the same effective tier")
                testCase "budget admits visible text without charging escaped persistence records"
                <| fun () ->
                    temporary (fun path store ->
                        let template = request path

                        let receipt =
                            store.AdmitMessage(
                                limits,
                                { requestId = "estimate"
                                  selector = "test"
                                  requestedWorkdir = None
                                  binding = template.binding
                                  content = body (String.replicate 2000 "你好") }
                            )
                            |> ok

                        let turn =
                            { template with
                                facts =
                                    { template.facts with
                                        session = receipt.session
                                        inputs = [ receipt.entry ] }
                                conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs [] }

                        let reservation = Context.estimate turn + ExecutionLimits.defaults.maxOutputTokens

                        let storedBytes =
                            int64
                                (Serialization.encode (turn.prefix, turn.tools, turn.conversation, turn.envelopes))
                                    .Length

                        Expect.isLessThan
                            reservation
                            (storedBytes + ExecutionLimits.defaults.maxOutputTokens)
                            "the old estimate would refuse this same budget"

                        store.ApplyControl(
                            limits,
                            receipt.session,
                            "budget",
                            source,
                            SessionControl.Budget reservation,
                            Instant 1L
                        )
                        |> ok
                        |> ignore

                        let _, observation = store.BeginModelStep(turn, Instant 2L) |> ok

                        Expect.equal
                            (store.BudgetUsage receipt.session |> ok)
                            reservation
                            "input and output are reserved atomically"

                        store.CommitTurn(
                            limits,
                            observation.id,
                            { items = []
                              envelope = None
                              visibleReasoning = None
                              stopReason = StopReason.Natural
                              usage =
                                { ModelUsage.unknown with
                                    inputTokens = Some 4000L
                                    outputTokens = Some 12L } },
                            (fun _ _ -> failtest "no tools requested"),
                            Instant 3L
                        )
                        |> ok
                        |> ignore

                        Expect.equal
                            (store.BudgetUsage receipt.session |> ok)
                            4012L
                            "observed usage replaces the estimate")
                testCase "compaction blocks a summary that grows the model request despite shrinking storage bytes"
                <| fun () ->
                    temporary (fun path store ->
                        let session, history, response, compact =
                            compactionFixture store path "escaped-history" (String.replicate 2000 "\"")

                        let cut =
                            match compact.purpose with
                            | ModelPurpose.Compact value -> value
                            | _ -> failtest "expected compaction"

                        let summary = String.replicate 3000 "a"
                        let call, observation = store.BeginCompaction(compact, Instant 3L) |> ok

                        let header =
                            $"Conversation summary through position %d{cut.position}. This summary may omit details. Read available files and retained content when necessary.\n"

                        let rebuilt =
                            TranscriptItem.Input((InputSource.Call call.id), body (header + summary))
                            :: (store.Conversation(session, limits) |> ok |> fst |> List.skip cut.itemCount)

                        Expect.isLessThan
                            (int64 (Serialization.encode rebuilt).LongLength)
                            (int64 (Serialization.encode history).LongLength)
                            "escaped storage bytes make the bad summary look smaller"

                        Expect.isGreaterThan
                            (Context.estimate
                                { request path with
                                    conversation = rebuilt })
                            cut.originalTokens
                            "the rebuilt model request actually grows"

                        store.CompleteCompaction(
                            limits,
                            observation.id,
                            CallOutcome.Returned(
                                { response with
                                    items = [ ModelItem.Text(body summary) ] }
                            ),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        Expect.equal (store.CallState call.id |> ok) CallState.Settled "summary failure is recorded"
                        Expect.isTrue (store.Controls session |> ok).paused "compaction refuses growth"
                        Expect.equal (store.Conversation(session, limits) |> ok |> fst) history "history remains")
                testCase "compaction commits a summary that reduces the model request"
                <| fun () ->
                    temporary (fun path store ->
                        let session, _, response, compact =
                            compactionFixture store path "long-history" (String.replicate 2000 "a")

                        let call, observation = store.BeginCompaction(compact, Instant 3L) |> ok

                        store.CompleteCompaction(
                            limits,
                            observation.id,
                            CallOutcome.Returned(
                                { response with
                                    items = [ ModelItem.Text(body "Brief summary.") ] }
                            ),
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        Expect.equal (store.CallState call.id |> ok) CallState.Settled "smaller summary commits"
                        let rebuilt, _ = store.Conversation(session, limits) |> ok
                        Expect.equal rebuilt.Length 1 "the summary replaces covered history")
                testCase "capture grants preserve bindings and evict only accepted replacements"
                <| fun () ->
                    temporary (fun _ store ->
                        let oldest = store.IssueCapture(None, "/work", "old", 32L * 1024L * 1024L) |> ok
                        let recent = store.IssueCapture(None, "/work", "recent", 32L * 1024L * 1024L) |> ok

                        for length in [ -1L; 64L * 1024L * 1024L + 1L ] do
                            Expect.isError
                                (store.IssueCapture(None, "/work", "rejected", length))
                                "invalid size refused before eviction"

                            Expect.equal
                                (store.RedeemCaptures(None, "/work", [ oldest ]))
                                (Ok [ "old" ])
                                "existing token survives"

                        Expect.equal
                            (store.RedeemCaptures(None, "/work", List.replicate 25_000 recent))
                            (Ok(List.replicate 25_000 "recent"))
                            "long bounded requests do not require recursive stack growth"

                        let next = store.IssueCapture(None, "/work", "next", 1L) |> ok
                        Expect.isError (store.RedeemCaptures(None, "/work", [ oldest ])) "oldest evicted"

                        for _ in 1..2 do
                            Expect.equal
                                (store.RedeemCaptures(None, "/work", [ recent; next ]))
                                (Ok [ "recent"; "next" ])
                                "redelivery preserves order"

                        Expect.isError (store.RedeemCaptures(None, "/other", [ recent ])) "directory remains bound"

                        Expect.isError
                            (store.RedeemCaptures(Some(SessionId.ofSelector "other" |> ok), "/work", [ recent ]))
                            "target remains bound")
                testCase "content capacity counts distinct available bytes and refuses before writing"
                <| fun () ->
                    temporary (fun path store ->
                        store.ConfigureContent(Some 5L)
                        let bytes = Utf8.encode "hello"
                        let reference = store.RetainContent(10L, "text/plain", None, bytes) |> ok
                        store.RetainContent(10L, "text/plain", None, bytes) |> ok |> ignore

                        let contentFiles () =
                            Directory.GetFiles(Path.Combine(path, "content")) |> Set.ofArray

                        let before = contentFiles ()

                        Expect.isError
                            (store.RetainContent(10L, "text/plain", None, Utf8.encode "new"))
                            "aggregate capacity refused"

                        Expect.equal (contentFiles ()) before "refused bytes never reach disk"
                        let small = { limits with maxInlineUtf8Bytes = 1L }

                        Expect.isError
                            (store.TextContent(small, "text/plain", "other"))
                            "transactional text uses the same capacity"

                        Expect.equal (contentFiles ()) before "transactional refusal leaves no orphan"
                        store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                        Expect.isNone
                            (store.ContentReference(ExactContentRef.digest reference) |> ok)
                            "unreferenced bytes reclaimed"

                        store.RetainContent(10L, "text/plain", None, Utf8.encode "new") |> ok |> ignore)
                testCase "capture scopes protect preparation and token eviction releases only unreferenced bytes"
                <| fun () ->
                    temporary (fun path store ->
                        let retain text =
                            store.RetainContent(1024L, "text/plain", None, Utf8.encode text) |> ok

                        let pending =
                            use preparation = store.BeginContentCapture()
                            use _overlapping = store.BeginContentCapture()
                            let reference = retain "pending"
                            preparation.Dispose()
                            store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                            Expect.isSome
                                (store.ContentReference(ExactContentRef.digest reference) |> ok)
                                "another preparation still protects bytes"

                            reference

                        store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                        Expect.isNone
                            (store.ContentReference(ExactContentRef.digest pending) |> ok)
                            "disposed preparation permits collection"

                        let captures =
                            [ for index in 0..128 do
                                  use _preparation = store.BeginContentCapture()
                                  let reference = retain (string index)
                                  let digest = ExactContentRef.digest reference |> ContentDigest.toText

                                  let token =
                                      store.IssueCapture(None, path, digest, ExactContentRef.byteLength reference)
                                      |> ok

                                  yield token, reference ]

                        let firstToken, first = List.head captures
                        Expect.isError (store.RedeemCaptures(None, path, [ firstToken ])) "old token evicted"
                        let report = store.CleanHistory(Int64.MaxValue, 128) |> ok
                        Expect.equal report.removedContent 1 "only the evicted object is collected"

                        Expect.isNone
                            (store.ContentReference(ExactContentRef.digest first) |> ok)
                            "evicted bytes unavailable"

                        for token, reference in List.tail captures do
                            Expect.isOk (store.RedeemCaptures(None, path, [ token ])) "live token survives collection"

                            Expect.isSome
                                (store.ContentReference(ExactContentRef.digest reference) |> ok)
                                "live token protects its bytes")
                testCase "content retention checks byte limits before writing"
                <| fun () ->
                    temporary (fun path store ->
                        let bytes = Utf8.encode "hello"
                        let directory = Path.Combine(path, "content")

                        let files () =
                            if Directory.Exists directory then
                                Directory.GetFiles directory |> Set.ofArray
                            else
                                Set.empty

                        let before = files ()

                        Expect.isError
                            (store.RetainContent(4L, "text/plain", None, bytes))
                            "oversized content is refused"

                        Expect.isError
                            (store.RetainContent(-1L, "text/plain", None, [||]))
                            "a negative limit is refused even for empty content"

                        Expect.equal (files ()) before "refused content leaves no files"

                        let reference = store.RetainContent(5L, "text/plain", None, bytes) |> ok

                        Expect.equal
                            (store.ReadContent(reference, 0L, 5, 5) |> ok)
                            bytes
                            "the exact boundary round trips"

                        let empty = store.RetainContent(0L, "text/plain", None, [||]) |> ok
                        Expect.equal (ExactContentRef.byteLength empty) 0L "zero bytes fit a zero limit")
                testCase "verified content ranges are independent and cache replacement preserves source bytes"
                <| fun () ->
                    temporary (fun _ store ->
                        let original = Array.init 20_000 (fun index -> byte (index % 251))

                        let reference =
                            store.RetainContent(limits.maxReferencedBytes, "application/octet-stream", None, original)
                            |> ok

                        let first = store.ReadContent(reference, 100L, 20, 1024) |> ok
                        first[0] <- 255uy

                        Expect.equal
                            (store.ReadContent(reference, 100L, 20, 1024) |> ok)
                            original[100..119]
                            "returned arrays cannot mutate retained content"

                        let other =
                            store.RetainContent(4L, "application/octet-stream", None, [| 1uy; 2uy; 3uy; 4uy |])
                            |> ok

                        store.ReadContent(other, 0L, 4, 1024) |> ok |> ignore

                        Expect.equal
                            (store.ReadContent(reference, 100L, 20, 1024) |> ok)
                            original[100..119]
                            "cache replacement preserves exact reads")

                testCase "exact ranges verify retained bytes and reject corruption"
                <| fun () ->
                    temporary (fun path store ->
                        let bytes = Array.init 20_000 (fun index -> byte (index % 251))

                        let reference =
                            store.RetainContent(limits.maxReferencedBytes, "application/octet-stream", None, bytes)
                            |> ok

                        Expect.equal
                            (store.ReadContent(reference, 8190L, 50, 1024) |> ok)
                            bytes[8190..8239]
                            "range crosses the hashing buffer boundary"

                        Expect.equal (store.ReadContent(reference, 20_000L, 50, 1024) |> ok) [||] "EOF is exact"

                        let file =
                            Path.Combine(path, "content", ContentDigest.toText (ExactContentRef.digest reference))

                        let changed = Array.copy bytes
                        changed[100] <- 255uy
                        let timestamp = File.GetLastWriteTimeUtc file
                        File.WriteAllBytes(file, changed)
                        File.SetLastWriteTimeUtc(file, timestamp.AddSeconds 1.)

                        Expect.isError
                            (store.ReadContent(reference, 8190L, 50, 1024))
                            "corruption outside the requested range is detected"

                        File.Delete file
                        Expect.isError (store.ReadContent(reference, 0L, 1, 1024)) "missing detail is unavailable")
                testCase "result retention failure preserves each reference at the part limit"
                <| fun () ->
                    temporary (fun path store ->
                        let values = [ String.replicate 2000 "汉"; String.replicate 2000 "字" ]

                        let content =
                            values
                            |> List.map (fun text ->
                                ContentPart.Text(ExactText.tryCreate limits.maxInlineUtf8Bytes text |> ok))
                            |> AgentContent.tryCreate limits
                            |> ok

                        File.WriteAllText(Path.Combine(path, "content"), "block content directory creation")
                        let presented = store.PresentContent(limits, 256L, content) |> ok
                        let references = AgentContent.references presented
                        Expect.equal references.Length 2 "failure adds no extra part and loses no reference"

                        List.zip references values
                        |> List.iter (fun (reference, text) ->
                            Expect.equal
                                (ExactContentRef.digest reference)
                                (ContentDigest.compute (Utf8.encode text))
                                "exact returned digest"

                            Expect.equal (ExactContentRef.byteLength reference) 6000L "exact returned length"

                            Expect.stringContains
                                (ExactContentRef.preview reference |> Option.get |> ExactText.value)
                                "unavailable"
                                "bounded storage problem"

                            Expect.isError
                                (store.ReadContent(reference, 0L, 100, 1024))
                                "failed retention does not claim content is available"))
                testCase "large UTF-8 results retain readable metadata and exact content"
                <| fun () ->
                    temporary (fun _ store ->
                        let text = String.replicate 6000 "你好"
                        let content = Content.text limits text |> ok
                        let presented = store.PresentContent(limits, 1024L, content) |> ok
                        let reference = AgentContent.references presented |> List.exactlyOne

                        Expect.stringContains
                            (Content.preview presented)
                            (ContentDigest.toText (ExactContentRef.digest reference))
                            "model can name the retained digest"

                        Expect.equal
                            (store.ReadContent(reference, 0L, 36_000, 65_536) |> ok |> Utf8.decode)
                            text
                            "full content remains exact"

                        Expect.isLessThanOrEqual
                            (ExactContentRef.preview reference |> Option.get |> ExactText.utf8ByteLength)
                            limits.maxPreviewUtf8Bytes
                            "preview obeys its byte limit") ] ]
