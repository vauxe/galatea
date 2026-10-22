module Galatea.Core.NativeTests

open Expecto
open Galatea.Core

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private limits =
    { maxParts = 8
      maxInlineUtf8Bytes = 1024L
      maxReferencedBytes = 4096L
      maxPreviewUtf8Bytes = 256L }

let private exact value = ExactText.tryCreate 4096L value |> ok

let private body value =
    AgentContent.tryCreate limits [ ContentPart.Text(exact value) ] |> ok

let private tool id name args =
    { providerCallId = id
      name = name
      arguments = exact args }

let private declaration =
    { name = "sum"
      description = "sum numbers"
      inputSchema = exact "{}"
      contractKey = "sum-v1" }

let private response items =
    { items = items
      envelope = None
      visibleReasoning = None
      stopReason = StopReason.ToolUse
      usage = ModelUsage.unknown }

let tests =
    testList
        "native"
        [ testList
              "unit"
              [ testCase "tool identity excludes prose but binds name and input schema"
                <| fun () ->
                    let original = ToolDeclaration.create "sum" "sum numbers" (exact "{}")

                    let rewritten =
                        ToolDeclaration.create "sum" "Add the supplied numbers." (exact "{}")

                    Expect.equal
                        rewritten.contractKey
                        original.contractKey
                        "wording does not change the execution contract"

                    Expect.notEqual rewritten original "request context still includes changed wording"

                    Expect.notEqual
                        (ToolDeclaration.create "add" "sum numbers" (exact "{}")).contractKey
                        original.contractKey
                        "name is binding"

                    Expect.notEqual
                        (ToolDeclaration.create "sum" "sum numbers" (exact "{\"type\":\"object\"}")).contractKey
                        original.contractKey
                        "schema is binding"
                testCase "one invalid call does not reject valid sibling actions"
                <| fun () ->
                    let valid = tool "a" "sum" "{}"
                    let unavailable = tool "b" "unoffered" "{}"

                    let actual =
                        Admission.items
                            limits
                            [ declaration ]
                            (response
                                [ ModelItem.ToolCall valid
                                  ModelItem.ToolCall unavailable
                                  ModelItem.Text(body "progress") ])

                    Expect.equal
                        actual
                        [ ItemAdmission.Tool(0, valid)
                          ItemAdmission.RejectedTool(unavailable, "Tool was not offered in this request.")
                          ItemAdmission.Reply(2, body "progress") ]
                        "admission is per item"
                testCase "conflicting identities never produce executable calls or invented native results"
                <| fun () ->
                    let first = tool "same" "sum" "{\"n\":1}"
                    let other = tool "same" "sum" "{\"n\":2}"

                    let actual =
                        Admission.items
                            limits
                            [ declaration ]
                            (response [ ModelItem.ToolCall first; ModelItem.ToolCall other ])

                    Expect.equal
                        actual
                        [ ItemAdmission.Diagnostic "Conflicting tool identity: same" ]
                        "both conflicting calls are rejected"

                    Expect.isEmpty
                        (Transcript.response actual)
                        "a diagnostic without a unique call is not a native result"

                    let repeated =
                        Admission.items
                            limits
                            [ declaration ]
                            (response [ ModelItem.ToolCall first; ModelItem.ToolCall first ])

                    Expect.equal repeated [ ItemAdmission.Tool(0, first) ] "identical redelivery creates one action"
                testCase "new tool results precede guidance without rewriting earlier conversation"
                <| fun () ->
                    let session = SessionId.derive [ "s" ] |> ok

                    let source =
                        { principal = "operator"
                          channel = "local"
                          origin = InputOrigin.Principal }

                    let input id position kind text =
                        { id = InputId.derive [ id ] |> ok
                          session = session
                          position = position
                          source = source
                          kind = kind
                          content = body text }

                    let history = [ TranscriptItem.AssistantText(body "earlier") ]

                    let actual =
                        Transcript.appendInputs
                            history
                            [ input "message" 5L InputKind.Message "guidance"
                              input "result" 9L (InputKind.ToolResult "call") "result" ]

                    Expect.equal
                        actual
                        [ history.Head
                          TranscriptItem.ToolResult("call", body "result")
                          TranscriptItem.Input(source, body "guidance") ]
                        "only the new input batch is ordered"
                testCase "record identities cannot be parsed as another record kind"
                <| fun () ->
                    let session = SessionId.derive [ "a"; "bc" ] |> ok

                    Expect.notEqual
                        session
                        (SessionId.derive [ "ab"; "c" ] |> ok)
                        "framed identity material is unambiguous"

                    Expect.isError (CallId.tryParse (SessionId.toText session)) "record kinds remain distinct" ] ]
