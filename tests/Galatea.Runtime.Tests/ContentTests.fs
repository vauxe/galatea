module Galatea.Runtime.ContentTests

open System
open System.IO
open Expecto
open Galatea.Core
open Galatea.Runtime
open Galatea.RuntimeFixture

let private limits =
    { maxParts = 2
      maxInlineUtf8Bytes = 65_536L
      maxReferencedBytes = 1_048_576L
      maxPreviewUtf8Bytes = 512L }

let private body value = Content.text limits value |> ok

let private exact value =
    ExactText.tryCreate limits.maxInlineUtf8Bytes value |> ok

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

let private admitBody (store: Store) binding id content =
    store.AdmitMessage(
        limits,
        { requestId = id
          selector = "test"
          requestedWorkdir = None
          binding = binding
          content = content }
    )
    |> ok

let private applyBudget (store: Store) session id at value =
    store.ApplyControl(limits, session, id, owner, SessionControl.Budget value, Instant at)
    |> ok
    |> ignore

let private compactionFixture (store: Store) path id historyText =
    let template = request path
    let receipt = admitBody store template.binding id (body historyText)

    let first =
        { template with
            facts =
                { template.facts with
                    session = receipt.session
                    inputs = [ receipt.entry ] }
            conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs [] }

    let _, firstObs = store.BeginModelStep(first, Instant 1L) |> ok
    let reply = response [ ModelItem.Text(body "Done.") ]

    store.CommitTurn(limits, firstObs.id, reply, noTools, Instant 2L)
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

    receipt.session, history, reply, compact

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
                testCase "pending fit preserves required inputs and the largest anchored message prefix"
                <| fun () ->
                    let template = request "/tmp"

                    let history =
                        [ TranscriptItem.Input(InputSource.User, body "previous request")
                          TranscriptItem.ToolCall
                              { providerCallId = "work-1"
                                name = "work"
                                arguments = exact "{}" } ]

                    let inputs =
                        [ for position in 1L .. 128L do
                              let kind, content =
                                  match position with
                                  | 63L -> InputKind.ToolResult "work-1", body "required result"
                                  | 128L -> InputKind.Presentation, body "required presentation"
                                  | _ -> InputKind.Message, body (String.replicate 256 "abcd")

                              { id = EntryId.derive [ "pending-fit"; string<int64> position ] |> ok
                                session = template.session
                                position = position
                                source = InputSource.User
                                kind = kind
                                content = content } ]

                    let compose (selected: Input list) =
                        { template with
                            facts =
                                { template.facts with
                                    inputs = selected |> List.map _.id }
                            conversation = Transcript.appendInputs history selected
                            envelopes =
                                [ { startIndex = 1
                                    itemCount = 1
                                    outputTokens = Some 128L
                                    dialect = template.binding.dialect
                                    model = template.binding.model
                                    prefixDigest = template.prefixDigest
                                    predecessorsRemoved = false
                                    content = exact "native tool call" } ] }

                    let anchor =
                        Some
                            { prefix = template.prefix
                              prefixDigest = template.prefixDigest
                              model = template.binding.model
                              dialect = template.binding.dialect
                              imageDetailPolicy = template.imageDetailPolicy
                              tools = template.tools
                              coveredItems = 1
                              inputTokens = 1_000L }

                    let output = 128L
                    let full = compose inputs

                    let expected =
                        inputs |> List.filter (fun input -> input.position <> 127L) |> compose

                    let usedAnchor, estimate = Context.breakdownWith anchor expected
                    let window = estimate.total + output

                    Expect.isTrue usedAnchor "the retained prefix is measured by the provider"
                    Expect.equal (Context.fitPendingWith anchor window output full inputs |> ok) expected "exact fit"

                    let oneTokenLess =
                        inputs
                        |> List.filter (fun input -> input.position <> 126L && input.position <> 127L)
                        |> compose

                    Expect.equal
                        (Context.fitPendingWith anchor (window - 1L) output full inputs |> ok)
                        oneTokenLess
                        "the next message waits and required inputs remain in provider order"
                testCase "context estimates calibrate character classes without charging storage escapes"
                <| fun () ->
                    let plain =
                        { request "/tmp" with
                            conversation = [ TranscriptItem.Input(owner, body (String.replicate 400 "aaaaaa")) ] }

                    let punctuated =
                        { plain with
                            conversation = [ TranscriptItem.Input(owner, body (String.replicate 400 "\"\"\"\"\"\"")) ] }

                    let cjk =
                        { plain with
                            conversation = [ TranscriptItem.Input(owner, body (String.replicate 400 "你好")) ] }

                    Expect.isGreaterThan
                        (Context.estimate punctuated)
                        (Context.estimate plain)
                        "structural ASCII punctuation reserves denser token weight than prose letters"

                    Expect.isLessThan
                        (Context.estimate cjk)
                        (int64 (Utf8.byteCount (String.replicate 400 "你好")))
                        "multibyte text does not charge one token per UTF-8 byte"

                    for value in [ "你好"; "\"\"\"\"\"\""; "\n\n\n\n\n\n" ] do
                        let escaped =
                            { plain with
                                conversation = [ TranscriptItem.Input(owner, body (String.replicate 400 value)) ] }

                        let encoded =
                            Serialization.encode (
                                escaped.prefix,
                                escaped.tools,
                                escaped.conversation,
                                escaped.envelopes
                            )

                        Expect.isLessThan
                            (Context.estimate escaped)
                            (int64 encoded.Length)
                            "escaped storage records are not the model input"
                testCase "context estimates include schemas calls sources and opaque replay without ledger metadata"
                <| fun () ->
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
                        { (request "/tmp" |> withFacts (fun f -> { f with tools = [ tool ] })) with
                            conversation =
                                [ TranscriptItem.Input(owner, body "question")
                                  TranscriptItem.ToolCall call
                                  TranscriptItem.ToolResult(call.providerCallId, body "result") ]
                            envelopes = [ envelope ] }

                    let metadata = String.replicate 1000 "internal"

                    let changedMetadata =
                        { (complete
                           |> withFacts (fun f ->
                               { f with
                                   tools = [ { tool with contractKey = metadata } ] })) with
                            envelopes =
                                [ { envelope with
                                      prefixDigest = metadata
                                      model = metadata
                                      dialect = metadata } ] }

                    Expect.equal
                        (Context.estimate changedMetadata)
                        (Context.estimate complete)
                        "ledger metadata is excluded"

                    let big = exact (String.replicate 1000 "x")

                    let expandedSchema =
                        complete
                        |> withFacts (fun f ->
                            { f with
                                tools = [ { tool with inputSchema = big } ] })

                    let expandedCall =
                        { complete with
                            conversation =
                                complete.conversation
                                |> List.map (function
                                    | TranscriptItem.ToolCall v -> TranscriptItem.ToolCall { v with arguments = big }
                                    | item -> item) }

                    let expandedEnvelope =
                        { complete with
                            envelopes = [ { envelope with content = big } ] }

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

                    let estimatePart part =
                        { request "/tmp" with
                            conversation =
                                [ TranscriptItem.AssistantText(AgentContent.tryCreate limits [ part ] |> ok) ] }
                        |> Context.estimate

                    let referred = estimatePart (ContentPart.Reference reference)
                    let image = estimatePart (ContentPart.Media reference)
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
                                [ TranscriptItem.Input(owner, body "question")
                                  TranscriptItem.AssistantText(body text)
                                  TranscriptItem.ToolCall call
                                  TranscriptItem.ToolResult(call.providerCallId, body "result") ]
                            envelopes = [ envelope ] }

                    let small = replay "answer"
                    let large = replay (String.replicate 4000 "a")
                    let baseEstimate = Context.estimate large

                    Expect.equal baseEstimate (Context.estimate small) "the covered response uses its recorded usage"

                    Expect.equal
                        (Context.estimate
                            { large with
                                envelopes =
                                    [ { envelope with
                                          content = exact "short native replay" } ] })
                        baseEstimate
                        "opaque transport size is not billed a second time"

                    Expect.equal
                        (Context.estimate
                            { large with
                                envelopes =
                                    [ { envelope with
                                          outputTokens = Some 100L } ] }
                         - baseEstimate)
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
                        baseEstimate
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
                                [ TranscriptItem.Input(owner, body "question")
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

                    Expect.equal
                        (Context.estimate
                            { baseline with
                                envelopes = [ measured; measured ] })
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
              [ storeCase "result presentation preserves content identity when retention is refused"
                <| fun store _ ->
                    store.ConfigureContent(Some 0L)

                    let text = String.replicate 1000 "result"
                    let presented = store.PresentContent(limits, 10L, Content.resultText text) |> ok
                    let reference = AgentContent.references presented |> List.exactlyOne

                    Expect.equal
                        (ExactContentRef.digest reference)
                        (ContentDigest.compute (Utf8.encode text))
                        "known result retains its identity"

                    Expect.isNone
                        (store.ContentReference(ExactContentRef.digest reference) |> ok)
                        "unavailable content has no registered object"
                storeCase "image policy controls pending fit and durable budget reservations"
                <| fun store path ->
                    let template = request path
                    let reference = store.RetainContent(32L, "image/png", None, [| 1uy |]) |> ok
                    let image = AgentContent.tryCreate limits [ ContentPart.Media reference ] |> ok
                    let receipt = admitBody store template.binding "image-budget" image
                    let pending = store.PendingInputs receipt.session |> ok

                    let turn =
                        { (template
                           |> withFacts (fun f ->
                               { f with
                                   session = receipt.session
                                   imageDetailPolicy = ImageDetailPolicy.Original
                                   inputs = [ receipt.entry ] })) with
                            conversation = Transcript.appendInputs [] pending }

                    let output = ExecutionLimits.defaults.maxOutputTokens

                    let highBudget =
                        Context.estimate (
                            turn
                            |> withFacts (fun f ->
                                { f with
                                    imageDetailPolicy = ImageDetailPolicy.HighOnly })
                        )
                        + output

                    let originalBudget = Context.estimate turn + output

                    Expect.isError
                        (Context.fitPending highBudget output turn pending)
                        "original images cannot use the high allowance"

                    let fitted = Context.fitPending originalBudget output turn pending |> ok
                    Expect.equal fitted turn "fitting pending input preserves the current policy and exact history"

                    applyBudget store receipt.session "high-budget" 1L highBudget

                    Expect.isError
                        (store.BeginModelStep(turn, Instant 2L))
                        "dispatch also refuses the insufficient budget"

                    Expect.equal (store.BudgetUsage receipt.session |> ok) 0L "refusal reserves no tokens"
                    applyBudget store receipt.session "original-budget" 1L originalBudget
                    store.BeginModelStep(turn, Instant 3L) |> ok |> ignore

                    Expect.equal
                        (store.BudgetUsage receipt.session |> ok)
                        originalBudget
                        "dispatch reserves the same effective tier"
                storeCase "budget admits visible text without charging escaped persistence records"
                <| fun store path ->
                    let template = request path

                    let receipt =
                        admitBody store template.binding "estimate" (body (String.replicate 2000 "你好"))

                    let turn =
                        { (template
                           |> withFacts (fun f ->
                               { f with
                                   session = receipt.session
                                   inputs = [ receipt.entry ] })) with
                            conversation = store.PendingInputs receipt.session |> ok |> Transcript.appendInputs [] }

                    let reservation = Context.estimate turn + ExecutionLimits.defaults.maxOutputTokens

                    let storedBytes =
                        int64 (Serialization.encode (turn.prefix, turn.tools, turn.conversation, turn.envelopes)).Length

                    Expect.isLessThan
                        reservation
                        (storedBytes + ExecutionLimits.defaults.maxOutputTokens)
                        "the old estimate would refuse this same budget"

                    applyBudget store receipt.session "budget" 1L reservation
                    let _, observation = store.BeginModelStep(turn, Instant 2L) |> ok

                    Expect.equal
                        (store.BudgetUsage receipt.session |> ok)
                        reservation
                        "input and output are reserved atomically"

                    store.CommitTurn(
                        limits,
                        observation.id,
                        billedResponse 4000L 12L [],
                        (fun _ _ -> failtest "no tools requested"),
                        Instant 3L
                    )
                    |> ok
                    |> ignore

                    Expect.equal (store.BudgetUsage receipt.session |> ok) 4012L "observed usage replaces the estimate"
                storeCase "compaction blocks a summary that grows the model request despite shrinking storage bytes"
                <| fun store path ->
                    let session, history, reply, compact =
                        compactionFixture store path "escaped-history" (String.replicate 2500 "\n")

                    let cut =
                        match compact.purpose with
                        | ModelPurpose.Compact value -> value
                        | _ -> failtest "expected compaction"

                    let summary = String.replicate 3600 "a"
                    let call, observation = store.BeginCompaction(compact, Instant 3L) |> ok

                    let header =
                        $"Conversation summary through position %d{cut.position}. This summary may omit details. Read available files and retained content when necessary.\n"

                    let rebuilt =
                        TranscriptItem.Input((InputSource.Call call.id), body (header + summary))
                        :: (store.Conversation(session, limits) |> ok |> fst |> List.skip cut.itemCount)

                    Expect.isLessThan
                        (Serialization.encode rebuilt).LongLength
                        (Serialization.encode history).LongLength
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
                            { reply with
                                items = [ ModelItem.Text(body summary) ] }
                        ),
                        Instant 4L
                    )
                    |> ok
                    |> ignore

                    Expect.equal (store.CallState call.id |> ok) CallState.Settled "summary failure is recorded"
                    Expect.isTrue (store.Controls session |> ok).paused "compaction refuses growth"
                    Expect.equal (store.Conversation(session, limits) |> ok |> fst) history "history remains"
                storeCase
                    "provider input usage anchors subsequent turn estimates and invalidates on prefix or model change"
                <| fun store path ->
                    let template = request path

                    let firstMsg =
                        admitBody store template.binding "turn-1" (body (String.replicate 1600 "abcd"))

                    let firstTurn =
                        { (template
                           |> withFacts (fun f ->
                               { f with
                                   session = firstMsg.session
                                   inputs = [ firstMsg.entry ] })) with
                            conversation = store.PendingInputs firstMsg.session |> ok |> Transcript.appendInputs [] }

                    let firstHeuristic = Context.estimate firstTurn
                    // Report actual provider input usage 30% above the heuristic baseline.
                    let actualProviderInput = (firstHeuristic * 130L) / 100L
                    let firstCall, firstObs = store.BeginModelStep(firstTurn, Instant 10L) |> ok

                    let firstDiag =
                        (store.ModelDiagnostics(firstMsg.session, Some firstCall.id) |> ok).dispatch_estimate
                        |> Option.get

                    Expect.equal
                        (firstDiag.GetProperty("estimator").GetString())
                        Context.estimatorName
                        "first turn uses calibrated heuristic"

                    store.CommitTurn(
                        limits,
                        firstObs.id,
                        billedResponse actualProviderInput 25L [ ModelItem.Text(body "Acknowledged.") ],
                        noTools,
                        Instant 11L
                    )
                    |> ok
                    |> ignore

                    admitBody store template.binding "turn-2" (body "next question") |> ignore
                    let currentSession = store.Session firstMsg.session |> ok |> Option.get

                    let inputs, history, envelopes, _, anchor =
                        store.RequestContext currentSession |> ok

                    Expect.isSome anchor "committed respond turn with plausible usage establishes an anchor"

                    let secondTurn =
                        { (template
                           |> withFacts (fun f ->
                               { f with
                                   session = firstMsg.session
                                   inputs = inputs |> List.map _.id })) with
                            conversation = Transcript.appendInputs history inputs
                            envelopes = envelopes }

                    let usedAnchor, anchoredBreakdown = Context.breakdownWith anchor secondTurn
                    Expect.isTrue usedAnchor "matching prefix and model apply the usage anchor"

                    let unanchoredTotal = Context.estimate secondTurn

                    Expect.isGreaterThan
                        anchoredBreakdown.total
                        unanchoredTotal
                        "upward provider tokenization delta propagates into the next turn estimate"

                    let changedPrefix =
                        secondTurn
                        |> withFacts (fun f ->
                            { f with
                                prefixDigest = "changed-prefix" })

                    Expect.isFalse
                        (fst (Context.breakdownWith anchor changedPrefix))
                        "prefix change invalidates the anchor"

                    let changedModel =
                        secondTurn
                        |> withFacts (fun f ->
                            { f with
                                binding = { f.binding with model = "other-model" } })

                    Expect.isFalse
                        (fst (Context.breakdownWith anchor changedModel))
                        "model change invalidates the anchor"

                    let secondCall, _ = store.BeginModelStep(secondTurn, Instant 12L) |> ok

                    let secondDiag =
                        (store.ModelDiagnostics(firstMsg.session, Some secondCall.id) |> ok).dispatch_estimate
                        |> Option.get

                    Expect.equal
                        (secondDiag.GetProperty("estimator").GetString())
                        Context.anchoredEstimatorName
                        "dispatch diagnostics record anchored estimation"

                    Expect.equal
                        (secondDiag.GetProperty("input").GetProperty("total").GetInt64())
                        anchoredBreakdown.total
                        "dispatch reservation matches the anchored breakdown"
                testCase "reopening the store resets provider usage anchoring"
                <| fun () ->
                    temporarySync (fun path ->
                        let anchor (store: Store) session =
                            let current = store.Session session |> ok |> Option.get
                            let _, _, _, _, anchor = store.RequestContext current |> ok
                            anchor

                        let session =
                            use store = Store.openDirectory path |> ok
                            let receipt = admit store path "before-reopen" "first turn"
                            let first = sessionRequest store receipt.session []
                            let _, observation = store.BeginModelStep(first, Instant 1L) |> ok

                            store.CommitTurn(
                                limits,
                                observation.id,
                                billedResponse 1_024L 10L [ ModelItem.Text(body "First provider reply.") ],
                                noTools,
                                Instant 2L
                            )
                            |> ok
                            |> ignore

                            admit store path "across-reopen" "second turn" |> ignore

                            Expect.isSome (anchor store receipt.session) "the old provider had a usable anchor"
                            receipt.session

                        use store = Store.openDirectory path |> ok
                        Expect.isNone (anchor store session) "the old usage does not anchor the restarted scheduler"

                        let second = sessionRequest store session []
                        let call, observation = store.BeginModelStep(second, Instant 3L) |> ok
                        Expect.equal call.position store.StartupPosition "the first call can take the startup position"

                        let estimator callId =
                            (store.ModelDiagnostics(session, Some callId) |> ok).dispatch_estimate
                            |> Option.get
                            |> fun details -> details.GetProperty("estimator").GetString()

                        Expect.equal
                            (estimator call.id)
                            Context.estimatorName
                            "the first dispatch uses a fresh estimate"

                        store.CommitTurn(
                            limits,
                            observation.id,
                            billedResponse 512L 10L [ ModelItem.Text(body "Replacement provider reply.") ],
                            noTools,
                            Instant 4L
                        )
                        |> ok
                        |> ignore

                        admit store path "after-reopen" "third turn" |> ignore
                        let current = anchor store session |> Option.get
                        Expect.equal current.inputTokens 512L "the replacement provider supplies the anchor"

                        let third = sessionRequest store session []
                        let call, _ = store.BeginModelStep(third, Instant 5L) |> ok

                        Expect.equal
                            (estimator call.id)
                            Context.anchoredEstimatorName
                            "the next dispatch uses new usage")
                storeCase
                    "usage anchor invalidates on image detail policy switch and saturates safely at Int64.MaxValue"
                <| fun store path ->
                    let imageBytes = Utf8.encode "fake-png-payload"

                    let imageRef = store.RetainContent(1024L, "image/png", None, imageBytes) |> ok

                    let imageContent =
                        AgentContent.tryCreate limits [ ContentPart.Image(imageRef, ImageDetail.Original) ]
                        |> Result.defaultWith (fun err -> failtest err.Message)

                    let highTemplate =
                        request path
                        |> withFacts (fun f ->
                            { f with
                                imageDetailPolicy = ImageDetailPolicy.HighOnly })

                    let imgMsg = admitBody store highTemplate.binding "img-1" imageContent

                    let highTurn =
                        { (highTemplate
                           |> withFacts (fun f ->
                               { f with
                                   session = imgMsg.session
                                   inputs = [ imgMsg.entry ] })) with
                            conversation = store.PendingInputs imgMsg.session |> ok |> Transcript.appendInputs [] }

                    let _, highObs = store.BeginModelStep(highTurn, Instant 20L) |> ok

                    store.CommitTurn(
                        limits,
                        highObs.id,
                        billedResponse 25_000L 20L [ ModelItem.Text(body "inspected high") ],
                        noTools,
                        Instant 21L
                    )
                    |> ok
                    |> ignore

                    admitBody store highTemplate.binding "img-2" (body "re-check with original detail")
                    |> ignore

                    let imgSession = store.Session imgMsg.session |> ok |> Option.get

                    let nextInputs, nextHistory, nextEnvelopes, _, imgAnchor =
                        store.RequestContext imgSession |> ok

                    let switchedToOriginal =
                        { (highTemplate
                           |> withFacts (fun f ->
                               { f with
                                   session = imgMsg.session
                                   imageDetailPolicy = ImageDetailPolicy.Original
                                   inputs = nextInputs |> List.map _.id })) with
                            conversation = Transcript.appendInputs nextHistory nextInputs
                            envelopes = nextEnvelopes }

                    let usedOnOriginal, originalBreakdown =
                        Context.breakdownWith imgAnchor switchedToOriginal

                    Expect.isFalse
                        usedOnOriginal
                        "switching HighOnly to Original invalidates the stale HighOnly image usage anchor"

                    Expect.isGreaterThan
                        originalBreakdown.total
                        32_768L
                        "re-estimation applies Original 32,768-token image allowance instead of stale 25,000 usage"
                storeCase "Int64.MaxValue usage anchor saturates safely without bypassing window checks or StoreFailure"
                <| fun store path ->
                    let highTemplate =
                        request path
                        |> withFacts (fun f ->
                            { f with
                                imageDetailPolicy = ImageDetailPolicy.HighOnly })

                    let maxMsg = admitBody store highTemplate.binding "max-1" (body "overflow probe")

                    let maxTurn1 =
                        { (highTemplate
                           |> withFacts (fun f ->
                               { f with
                                   session = maxMsg.session
                                   inputs = [ maxMsg.entry ] })) with
                            conversation = store.PendingInputs maxMsg.session |> ok |> Transcript.appendInputs [] }

                    let _, maxObs1 = store.BeginModelStep(maxTurn1, Instant 30L) |> ok

                    store.CommitTurn(
                        limits,
                        maxObs1.id,
                        billedResponse Int64.MaxValue 10L [ ModelItem.Text(body "huge usage") ],
                        noTools,
                        Instant 31L
                    )
                    |> ok
                    |> ignore

                    Expect.equal
                        (store.BudgetUsage maxMsg.session |> ok)
                        Int64.MaxValue
                        "reported usage saturates even when it arrives only on completion"

                    let tailMsg = admitBody store highTemplate.binding "max-2" (body "additional tail")
                    let maxSession = store.Session maxMsg.session |> ok |> Option.get

                    let maxInputs, maxHistory, maxEnvelopes, _, maxAnchor =
                        store.RequestContext maxSession |> ok

                    let maxTurn2 =
                        { (highTemplate
                           |> withFacts (fun f ->
                               { f with
                                   session = maxMsg.session
                                   inputs = maxInputs |> List.map _.id })) with
                            conversation = Transcript.appendInputs maxHistory maxInputs
                            envelopes = maxEnvelopes }

                    let maxUsed, maxBreakdown = Context.breakdownWith maxAnchor maxTurn2
                    Expect.isTrue maxUsed "Int64.MaxValue usage anchor is recognized"
                    Expect.equal maxBreakdown.total Int64.MaxValue "anchored total saturates at Int64.MaxValue"

                    Expect.isError
                        (Context.fitPendingWith maxAnchor Int64.MaxValue 1024L maxTurn2 maxInputs)
                        "saturated usage fails window fit instead of wrapping negative"

                    let largestWindow =
                        { windowTokens = Int64.MaxValue
                          thresholdTokens = Int64.MaxValue - 1024L }

                    Expect.equal
                        (Context.turnPlan largestWindow 1024L false false maxBreakdown.total false)
                        TurnPlan.FitPending
                        "even the largest window cannot fit a saturated input and a positive output reservation"

                    Expect.equal
                        (Context.turnPlan largestWindow 1024L false false (Int64.MaxValue - 1024L) false)
                        TurnPlan.Send
                        "an input and output totaling exactly the window still fit"

                    // Direct BeginModelStep saturates reservation cleanly without throwing StoreFailure,
                    // and a subsequent BeginModelStep after completion does not overflow SQLite SUM(charge).
                    let maxCall2, maxObs2 = store.BeginModelStep(maxTurn2, Instant 32L) |> ok
                    Expect.equal maxObs2.id maxCall2.id "saturated reservation commits cleanly without StoreFailure"

                    store.CommitTurn(
                        limits,
                        maxObs2.id,
                        billedResponse Int64.MaxValue 10L [ ModelItem.Text(body "still huge") ],
                        noTools,
                        Instant 33L
                    )
                    |> ok
                    |> ignore

                    let tailMsg2 = admitBody store highTemplate.binding "max-3" (body "third turn")
                    let maxSession3 = store.Session maxMsg.session |> ok |> Option.get

                    let inputs3, history3, envelopes3, _, _ = store.RequestContext maxSession3 |> ok

                    let maxTurn3 =
                        { (highTemplate
                           |> withFacts (fun f ->
                               { f with
                                   session = maxMsg.session
                                   inputs = inputs3 |> List.map _.id })) with
                            conversation = Transcript.appendInputs history3 inputs3
                            envelopes = envelopes3 }

                    let maxCall3, maxObs3 = store.BeginModelStep(maxTurn3, Instant 34L) |> ok
                    Expect.equal maxObs3.id maxCall3.id "saturated history does not block uncapped admission"

                    Expect.equal
                        (store.BudgetUsage maxMsg.session |> ok)
                        Int64.MaxValue
                        "multiple Int64.MaxValue charges saturate without overflowing SQLite SUM(charge)"

                    Expect.isNotEmpty (EntryId.toText tailMsg.entry) "tail input tracked"
                    Expect.isNotEmpty (EntryId.toText tailMsg2.entry) "second tail input tracked"
                storeCase "a saturated reservation cannot use the largest token budget"
                <| fun store path ->
                    store.Configure
                        { ExecutionLimits.defaults with
                            maxOutputTokens = Int64.MaxValue - 1L }

                    let receipt = admit store path "budget-overflow" "work"
                    let turn = sessionRequest store receipt.session []
                    applyBudget store receipt.session "largest-budget" 1L Int64.MaxValue

                    Expect.equal
                        (store.BeginModelStep(turn, Instant 2L))
                        (Error DispatchError.BudgetInsufficient)
                        "input and output above the budget cannot be reserved"

                    Expect.isEmpty (store.Observations() |> ok) "a refused reservation leaves no observation"
                storeCase "compaction commits a summary that reduces the model request"
                <| fun store path ->
                    let session, _, reply, compact =
                        compactionFixture store path "long-history" (String.replicate 2000 "a")

                    let call, observation = store.BeginCompaction(compact, Instant 3L) |> ok

                    store.CompleteCompaction(
                        limits,
                        observation.id,
                        CallOutcome.Returned(
                            { reply with
                                items = [ ModelItem.Text(body "Brief summary.") ] }
                        ),
                        Instant 4L
                    )
                    |> ok
                    |> ignore

                    Expect.equal (store.CallState call.id |> ok) CallState.Settled "smaller summary commits"
                    let rebuilt, _ = store.Conversation(session, limits) |> ok
                    Expect.equal rebuilt.Length 1 "the summary replaces covered history"
                storeCase "capture grants preserve bindings and evict only accepted replacements"
                <| fun store _ ->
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
                        "target remains bound"
                storeCase "content capacity counts distinct available bytes and refuses before writing"
                <| fun store path ->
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

                    Expect.isError
                        (store.TextContent({ limits with maxInlineUtf8Bytes = 1L }, "text/plain", "other"))
                        "transactional text uses the same capacity"

                    Expect.equal (contentFiles ()) before "transactional refusal leaves no orphan"
                    store.CleanHistory(Int64.MaxValue, 128) |> ok |> ignore

                    Expect.isNone
                        (store.ContentReference(ExactContentRef.digest reference) |> ok)
                        "unreferenced bytes reclaimed"

                    store.RetainContent(10L, "text/plain", None, Utf8.encode "new") |> ok |> ignore
                storeCase "capture scopes protect preparation and token eviction releases only unreferenced bytes"
                <| fun store path ->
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

                              token, reference ]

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
                            "live token protects its bytes"
                storeCase "content retention checks byte limits before writing"
                <| fun store path ->
                    let bytes = Utf8.encode "hello"
                    let directory = Path.Combine(path, "content")

                    let files () =
                        if Directory.Exists directory then
                            Directory.GetFiles directory |> Set.ofArray
                        else
                            Set.empty

                    let before = files ()
                    Expect.isError (store.RetainContent(4L, "text/plain", None, bytes)) "oversized content is refused"

                    Expect.isError
                        (store.RetainContent(-1L, "text/plain", None, [||]))
                        "a negative limit is refused even for empty content"

                    Expect.equal (files ()) before "refused content leaves no files"
                    let reference = store.RetainContent(5L, "text/plain", None, bytes) |> ok
                    Expect.equal (store.ReadContent(reference, 0L, 5, 5) |> ok) bytes "the exact boundary round trips"
                    let empty = store.RetainContent(0L, "text/plain", None, [||]) |> ok
                    Expect.equal (ExactContentRef.byteLength empty) 0L "zero bytes fit a zero limit"
                storeCase "verified content ranges are independent and cache replacement preserves source bytes"
                <| fun store _ ->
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
                        "cache replacement preserves exact reads"
                storeCase "exact ranges verify retained bytes and reject corruption"
                <| fun store path ->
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
                    Expect.isError (store.ReadContent(reference, 0L, 1, 1024)) "missing detail is unavailable"
                for presenting in [ false; true ] do
                    storeCase (
                        if presenting then
                            "presented content preserves fatal store failures"
                        else
                            "captured content preserves fatal store failures"
                    )
                    <| fun store _ ->
                        store.Transact(fun tx ->
                            StoreRecords.execute
                                tx
                                "CREATE TEMP TRIGGER refuse_content BEFORE INSERT ON content_objects BEGIN SELECT RAISE(ABORT, 'injected content failure'); END;"
                                []
                            |> ignore)
                        |> ok

                        Expect.throwsT<StoreFailure>
                            (fun () ->
                                if presenting then
                                    store.PresentContent(limits, 1L, body "retained result") |> ignore
                                else
                                    store.CaptureContent(limits, "text/plain", Utf8.encode "retained result")
                                    |> ignore)
                            "database failure cannot become an unavailable reference"
                storeCase "result retention failure preserves each reference at the part limit"
                <| fun store path ->
                    let values = [ String.replicate 2000 "汉"; String.replicate 2000 "字" ]

                    let content =
                        values
                        |> List.map (fun text -> ContentPart.Text(exact text))
                        |> AgentContent.tryCreate limits
                        |> ok

                    File.WriteAllText(Path.Combine(path, "content"), "block content directory creation")
                    let presented = store.PresentContent(limits, 256L, content) |> ok
                    let references = AgentContent.references presented
                    Expect.equal references.Length 2 "failure adds no extra part and loses no reference"

                    for reference, text in List.zip references values do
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
                            "failed retention does not claim content is available"
                storeCase "large UTF-8 results retain readable metadata and exact content"
                <| fun store _ ->
                    let text = String.replicate 6000 "你好"
                    let presented = store.PresentContent(limits, 1024L, body text) |> ok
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
                        "preview obeys its byte limit" ] ]
