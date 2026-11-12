module Galatea.Core.PropertyTests

open Expecto
open FsCheck
open Galatea.Core
open Galatea.Runtime

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private config =
    Config.QuickThrowOnFailure.WithMaxTest(150).WithEndSize(60).WithQuietOnSuccess(true)

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 1024L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private exact value = ExactText.tryCreate 4096L value |> ok

let private tool id name args =
    { providerCallId = id
      name = name
      arguments = exact args }

let private admit calls =
    Admission.items
        limits
        [ { name = "sum"
            description = "sum numbers"
            inputSchema = exact "{}"
            contractKey = "sum-v1" } ]
        { items = List.map ModelItem.ToolCall calls
          envelope = None
          visibleReasoning = None
          stopReason = StopReason.ToolUse
          usage = ModelUsage.unknown }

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
              [ testCase "native replay estimates agree with pairwise span validity"
                <| fun () ->
                    Check.One(
                        config,
                        fun (size: byte) (specs: (int16 * int16 * bool * byte) list) ->
                            let body = Content.text limits "text" |> ok

                            let items =
                                [ for index in 0 .. int size % 24 ->
                                      if index % 5 = 0 then
                                          TranscriptItem.Input(InputSource.User, body)
                                      else
                                          TranscriptItem.AssistantText body ]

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
                                        span.outputTokens.Value + 128L * (1L + int64 span.itemCount)
                                    else
                                        ExactText.utf8ByteLength span.content)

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

                            let request =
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
                                      prefix = body
                                      prefixDigest = "prefix"
                                      tools = []
                                      inputs = [] }
                                  conversation = items
                                  envelopes = envelopes }

                            let actual = Context.breakdown request
                            actual.nativeContinuity = nativeCost && actual.conversation = neutralCost
                    )
                testCase "retained response indices match admitted transcript items"
                <| fun () ->
                    Check.One(
                        config,
                        fun (values: byte list) ->
                            let items =
                                values
                                |> List.mapi (fun index value ->
                                    if value % 5uy = 0uy then
                                        ModelItem.Invalid "invalid output"
                                    elif value % 3uy = 0uy then
                                        ModelItem.Text(Content.text limits (sprintf "reply-%d" index) |> ok)
                                    else
                                        ModelItem.ToolCall(
                                            tool
                                                (sprintf "call-%d" (index % 5))
                                                (if value % 2uy = 0uy then "sum" else "unavailable")
                                                (sprintf "{\"n\":%d}" value)
                                        ))

                            let output =
                                { items = items
                                  envelope = None
                                  visibleReasoning = None
                                  stopReason = StopReason.Natural
                                  usage = ModelUsage.unknown }

                            let admitted =
                                Admission.items
                                    limits
                                    [ { name = "sum"
                                        description = "sum"
                                        inputSchema = exact "{}"
                                        contractKey = "sum-v1" } ]
                                    output

                            let retained =
                                Transcript.responseIndices output admitted
                                |> List.map (fun index ->
                                    match items[index] with
                                    | ModelItem.Text content -> TranscriptItem.AssistantText content
                                    | ModelItem.ToolCall call -> TranscriptItem.ToolCall call
                                    | ModelItem.Invalid _ ->
                                        failtest "Invalid output cannot enter retained conversation.")

                            retained = Transcript.response admitted
                    )
                testCase "identity framing distinguishes field boundaries and empty fields"
                <| fun () ->
                    Check.One(
                        config,
                        fun (left: byte list) (right: byte list) ->
                            let text bytes =
                                let alphabet = "a:\u0000\n\"é界"

                                bytes
                                |> List.map (fun b -> alphabet.[int b % alphabet.Length])
                                |> List.toArray
                                |> System.String

                            let a, b = text left, text right
                            let derive fields = SessionId.derive fields |> ok

                            derive [ a; ":" + b ] <> derive [ a + ":"; b ]
                            && derive [ a; b ] <> derive [ a + b ]
                    )
                testCase "identical redelivery admits each identity once among interleaved siblings"
                <| fun () ->
                    Check.One(
                        config,
                        fun (schedule: byte list) (argument: int) ->
                            let calls =
                                [ tool "target" "sum" (sprintf "{\"n\":%d}" argument)
                                  tool "sibling-a" "sum" "{}"
                                  tool "sibling-b" "sum" "{}" ]

                            let actual = interleave schedule calls |> admit |> executable
                            actual.Length = calls.Length && Set.ofList actual = Set.ofList calls
                    )
                testCase "conflicting identities never become executable or native calls"
                <| fun () ->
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
                    ) ] ]
