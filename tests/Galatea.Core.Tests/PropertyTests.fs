module Galatea.Core.PropertyTests

open Expecto
open FsCheck
open Galatea.Runtime

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(150).WithEndSize(60).WithQuietOnSuccess(true)

let private admit calls =
    Admission.items
        coreLimits
        [ sumDecl ]
        { response (List.map ModelItem.ToolCall calls) with
            stopReason = StopReason.ToolUse }

let private interleave (schedule: byte list) calls =
    // Append every call so shrinking the schedule cannot remove the scenario.
    (schedule
     |> List.map (fun index -> List.item (int index % List.length calls) calls))
    @ calls

let private executable admissions =
    admissions
    |> List.choose (function
        | ItemAdmission.Tool(_, call) -> Some call
        | _ -> None)

let tests =
    testList
        "properties"
        [ testList
              "unit"
              [ testCase "native replay estimates agree with pairwise span validity" (fun () ->
                    Check.One(
                        config,
                        fun (size: byte) (specs: (int16 * int16 * bool * byte) list) ->
                            let textBody = body "text"

                            let items =
                                [ for index in 0 .. int size % 24 ->
                                      if index % 5 = 0 then
                                          TranscriptItem.Input(owner, textBody)
                                      else
                                          TranscriptItem.AssistantText textBody ]

                            let envelopes =
                                specs
                                |> List.truncate 40
                                |> List.map (fun (start, count, sameModel, usage) ->
                                    { startIndex = int start % 32
                                      itemCount = int count % 32
                                      outputTokens =
                                        if usage % 3uy = 0uy then
                                            None
                                        else
                                            Some(int64 (usage % 3uy) * 7L)
                                      dialect = "test"
                                      model = if sameModel then "test" else "other"
                                      prefixDigest = "prefix"
                                      predecessorsRemoved = false
                                      content = exact "native" })

                            let valid (span: NativeEnvelope) =
                                span.startIndex >= 0
                                && span.itemCount >= 0
                                && int64 span.startIndex + int64 span.itemCount <= int64 items.Length

                            let indexed = List.indexed envelopes

                            let measured index span =
                                valid span
                                && span.model = "test"
                                && (span.outputTokens |> Option.exists (fun tokens -> tokens > 0L))
                                && (indexed
                                    |> List.forall (fun (other, candidate) ->
                                        other = index
                                        || not (
                                            valid candidate
                                            && candidate.itemCount > 0
                                            && span.itemCount > 0
                                            && span.startIndex < candidate.startIndex + candidate.itemCount
                                            && candidate.startIndex < span.startIndex + span.itemCount
                                        )))
                                && (items
                                    |> List.skip span.startIndex
                                    |> List.truncate span.itemCount
                                    |> List.forall (function
                                        | TranscriptItem.AssistantText _ -> true
                                        | _ -> false))

                            let reusable = indexed |> List.filter (fun (index, span) -> measured index span)

                            let nativeCost =
                                indexed
                                |> List.sumBy (fun (index, span) ->
                                    if measured index span then
                                        span.outputTokens.Value + Context.itemFraming * (1L + int64 span.itemCount)
                                    else
                                        Context.textTokens (ExactText.value span.content))

                            let neutralCost =
                                items
                                |> List.mapi (fun index item ->
                                    if
                                        reusable
                                        |> List.exists (fun (_, span) ->
                                            index >= span.startIndex && index < span.startIndex + span.itemCount)
                                    then
                                        0L
                                    else
                                        Context.estimateItem ImageDetailPolicy.PerImage item)
                                |> List.sum

                            let actual =
                                Context.breakdown
                                    { facts =
                                        { session = SessionId.derive [ "estimate" ] |> ok
                                          purpose = ModelPurpose.Respond
                                          binding =
                                            { model = "test"
                                              dialect = "test"
                                              reasoningEffort = None
                                              workingDirectory = "/"
                                              tools = Set.empty }
                                          imageDetailPolicy = ImageDetailPolicy.PerImage
                                          prefix = textBody
                                          prefixDigest = "prefix"
                                          tools = []
                                          inputs = [] }
                                      conversation = items
                                      envelopes = envelopes }

                            actual.nativeContinuity = nativeCost && actual.conversation = neutralCost
                    ))
                testCase "calibrated text estimator is monotonic and bounded across scripts" (fun () ->
                    Check.One(
                        config,
                        fun (left: byte list) (right: byte list) ->
                            let tokens = [| "a"; " "; "{"; "\""; "界"; "😀"; "\n" |]

                            let build (bytes: byte list) =
                                bytes
                                |> List.truncate 64
                                |> List.map (fun b -> tokens[int b % tokens.Length])
                                |> String.concat ""

                            let a = build left
                            let b = build right
                            let ta = Context.textTokens a
                            let tb = Context.textTokens b
                            let tab = Context.textTokens (a + b)

                            let cjk = String.replicate (1 + (left.Length % 32)) "你好世界"

                            ta >= 0L
                            && tb >= 0L
                            && tab >= max ta tb
                            && tab <= ta + tb
                            && Context.textTokens cjk < int64 (Utf8.byteCount cjk)
                    ))
                testCase "usage-anchored breakdowns preserve nonnegativity and exact total conservation" (fun () ->
                    Check.One(
                        config,
                        fun (count: byte) (coveredRaw: byte) (scalePct: byte) ->
                            let totalItems = 1 + int (count % 12uy)
                            let coveredCount = int coveredRaw % (totalItems + 1)

                            let items =
                                [ for i in 1..totalItems ->
                                      TranscriptItem.Input(owner, body (sprintf "message-%d-payload" i)) ]

                            let req =
                                { facts =
                                    { session = SessionId.derive [ "anchor-prop" ] |> ok
                                      purpose = ModelPurpose.Respond
                                      binding =
                                        { model = "test"
                                          dialect = "test"
                                          reasoningEffort = None
                                          workingDirectory = "/"
                                          tools = Set.empty }
                                      imageDetailPolicy = ImageDetailPolicy.PerImage
                                      prefix = body "system instructions"
                                      prefixDigest = "prefix-v1"
                                      tools = [ sumDecl ]
                                      inputs = [] }
                                  conversation = items
                                  envelopes = [] }

                            let prefixOnly =
                                Context.estimate
                                    { req with
                                        conversation = items |> List.take coveredCount }

                            let tailExpected =
                                items
                                |> List.skip coveredCount
                                |> List.sumBy (Context.estimateItem ImageDetailPolicy.PerImage)

                            // Span from 60% to 180% of heuristic prefix estimate.
                            let factor = 60L + int64 (scalePct % 121uy)
                            let anchoredInput = max 1L ((prefixOnly * factor) / 100L)

                            let anchor =
                                { prefix = body "system instructions"
                                  prefixDigest = "prefix-v1"
                                  model = "test"
                                  dialect = "test"
                                  imageDetailPolicy = ImageDetailPolicy.PerImage
                                  tools = [ sumDecl ]
                                  coveredItems = coveredCount
                                  inputTokens = anchoredInput }

                            let used, est = Context.breakdownWith (Some anchor) req

                            let saturatedAnchor =
                                { anchor with
                                    inputTokens = System.Int64.MaxValue }

                            let usedMax, estMax = Context.breakdownWith (Some saturatedAnchor) req

                            let extremePrefixEnvelopeReq =
                                { req with
                                    conversation = TranscriptItem.AssistantText(body "huge") :: req.conversation
                                    envelopes =
                                        [ { startIndex = 0
                                            itemCount = 1
                                            outputTokens = Some System.Int64.MaxValue
                                            dialect = "test"
                                            model = "test"
                                            prefixDigest = "prefix-v1"
                                            predecessorsRemoved = false
                                            content = exact "native" } ] }

                            let extremeAnchor =
                                { anchor with
                                    coveredItems = coveredCount + 1
                                    inputTokens = System.Int64.MaxValue }

                            let _, estExtreme =
                                Context.breakdownWith (Some extremeAnchor) extremePrefixEnvelopeReq

                            let wide (v: int64) = System.Int128.op_Implicit v

                            used
                            && est.framing >= 0L
                            && est.prefix >= 0L
                            && est.tools >= 0L
                            && est.conversation >= 0L
                            && est.nativeContinuity >= 0L
                            && est.framing + est.prefix + est.tools + est.conversation + est.nativeContinuity = est.total
                            && est.total = anchoredInput + tailExpected
                            && usedMax
                            && estMax.framing >= 0L
                            && estMax.prefix >= 0L
                            && estMax.tools >= 0L
                            && estMax.conversation >= 0L
                            && estMax.nativeContinuity >= 0L
                            && estMax.total = System.Int64.MaxValue
                            && estExtreme.framing >= 0L
                            && estExtreme.prefix >= 0L
                            && estExtreme.tools >= 0L
                            && estExtreme.conversation >= 0L
                            && estExtreme.nativeContinuity >= 0L
                            && wide estMax.framing
                               + wide estMax.prefix
                               + wide estMax.tools
                               + wide estMax.conversation
                               + wide estMax.nativeContinuity = wide estMax.total
                            && Context.wantsCompaction ContextPolicy.defaults 1024L false false estMax.total
                            && Context.turnPlan ContextPolicy.defaults 1024L false false estMax.total false = TurnPlan.FitPending
                    ))
                testCase "retained response indices match admitted transcript items" (fun () ->
                    Check.One(
                        config,
                        fun (values: byte list) ->
                            let items =
                                values
                                |> List.mapi (fun index value ->
                                    if value % 5uy = 0uy then
                                        ModelItem.Invalid "invalid output"
                                    elif value % 3uy = 0uy then
                                        ModelItem.Text(body (sprintf "reply-%d" index))
                                    else
                                        ModelItem.ToolCall(
                                            tool
                                                (sprintf "call-%d" (index % 5))
                                                (if value % 2uy = 0uy then "sum" else "unavailable")
                                                (sprintf "{\"n\":%d}" value)
                                        ))

                            let output = response items
                            let admitted = Admission.items coreLimits [ sumDecl ] output

                            let retained =
                                Transcript.responseIndices output admitted
                                |> List.map (fun index ->
                                    match items[index] with
                                    | ModelItem.Text content -> TranscriptItem.AssistantText content
                                    | ModelItem.ToolCall call -> TranscriptItem.ToolCall call
                                    | ModelItem.Invalid _ ->
                                        failtest "Invalid output cannot enter retained conversation.")

                            retained = Transcript.response admitted
                    ))
                testCase "identity framing distinguishes field boundaries and empty fields" (fun () ->
                    Check.One(
                        config,
                        fun (left: byte list) (right: byte list) ->
                            let alphabet = "a:\u0000\n\"é界"

                            let text bytes =
                                bytes
                                |> List.map (fun b -> alphabet[int b % alphabet.Length])
                                |> List.toArray
                                |> System.String

                            let a, b = text left, text right
                            let derive fields = SessionId.derive fields |> ok

                            derive [ a; ":" + b ] <> derive [ a + ":"; b ]
                            && derive [ a; b ] <> derive [ a + b ]
                    ))
                testCase "identical redelivery admits each identity once among interleaved siblings" (fun () ->
                    Check.One(
                        config,
                        fun (schedule: byte list) (argument: int) ->
                            let calls =
                                [ tool "target" "sum" (sprintf "{\"n\":%d}" argument)
                                  tool "sibling-a" "sum" "{}"
                                  tool "sibling-b" "sum" "{}" ]

                            let actual = interleave schedule calls |> admit |> executable
                            actual.Length = calls.Length && Set.ofList actual = Set.ofList calls
                    ))
                testCase "conflicting identities never become executable or native calls" (fun () ->
                    Check.One(
                        config,
                        fun (schedule: byte list) (argument: int) (changeName: bool) ->
                            let args = sprintf "{\"n\":%d}" argument
                            let first = tool "conflict" "sum" args

                            let other =
                                if changeName then
                                    tool "conflict" "unoffered" args
                                else
                                    tool "conflict" "sum" (sprintf "{\"n\":%d,\"other\":true}" argument)

                            let sibling = tool "sibling" "sum" "{}"
                            let actual = interleave schedule [ first; other; sibling ] |> admit

                            executable actual = [ sibling ]
                            && Transcript.response actual = [ TranscriptItem.ToolCall sibling ]
                    )) ] ]
