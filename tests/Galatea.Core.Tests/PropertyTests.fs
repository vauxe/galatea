module Galatea.Core.PropertyTests

open Expecto
open FsCheck
open Galatea.Core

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
              [ testCase "identity framing distinguishes field boundaries and empty fields"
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
