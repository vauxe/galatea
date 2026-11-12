module Galatea.Core.ModelContractTests

open Expecto

let private toolResponse items =
    { response items with
        stopReason = StopReason.ToolUse }

let tests =
    testList
        "model contracts"
        [ testList
              "unit"
              [ testCase "response bounds apply to the total neutral output" (fun () ->
                    let text n c =
                        ModelItem.Text(body (String.replicate n c))

                    Expect.isOk
                        (Admission.response coreLimits (toolResponse [ text 512 "a"; text 512 "b" ]))
                        "exact aggregate byte boundary"

                    for value in
                        [ toolResponse (List.replicate 9 (text 1 "a"))
                          toolResponse [ text 600 "a"; text 600 "b" ]
                          toolResponse
                              [ text 512 "a"
                                ModelItem.ToolCall(tool "call" "sum" (String.replicate 513 "b")) ]
                          { toolResponse [ text 512 "a" ] with
                              visibleReasoning = Some(String.replicate 513 "b") }
                          toolResponse [ text 300 "界"; text 300 "界" ]
                          toolResponse [ ModelItem.Invalid(String.replicate 1025 "x") ]
                          toolResponse [ ModelItem.ToolCall(tool (String.replicate 257 "x") "sum" "{}") ] ] do
                        Expect.isError
                            (Admission.response coreLimits value)
                            "every stored neutral component is bounded"

                    Expect.isOk (Admission.response coreLimits (toolResponse [])) "an empty natural stop is valid")
                testCase "response limits sum references and previews across text items" (fun () ->
                    let item bytes preview =
                        let reference =
                            ExactContentRef.tryCreate
                                (ContentDigest.compute [| 1uy |])
                                "text/plain"
                                bytes
                                (Some(exact preview))
                            |> ok

                        AgentContent.tryCreate coreLimits [ ContentPart.Reference reference ]
                        |> ok
                        |> ModelItem.Text

                    Expect.isError
                        (Admission.response coreLimits (toolResponse [ item 3000L "a"; item 3000L "b" ]))
                        "referenced bytes cannot multiply by splitting items"

                    Expect.isError
                        (Admission.response
                            coreLimits
                            (toolResponse [ item 1L (String.replicate 150 "a"); item 1L (String.replicate 150 "b") ]))
                        "preview bytes cannot multiply by splitting items")
                testCase "response part limits include parts inside individual items" (fun () ->
                    let item =
                        AgentContent.tryCreate coreLimits (List.replicate 5 (ContentPart.Text(exact "a")))
                        |> ok
                        |> ModelItem.Text

                    Expect.isError
                        (Admission.response coreLimits (toolResponse [ item; item ]))
                        "two items can exceed the total part limit")
                testCase "tool identity excludes prose but binds name and input schema" (fun () ->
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
                        "schema is binding")
                testCase "one invalid call does not reject valid sibling actions" (fun () ->
                    let valid, unavailable = tool "a" "sum" "{}", tool "b" "unoffered" "{}"

                    let actual =
                        Admission.items
                            coreLimits
                            [ sumDecl ]
                            (toolResponse
                                [ ModelItem.ToolCall valid
                                  ModelItem.ToolCall unavailable
                                  ModelItem.Text(body "progress") ])

                    Expect.equal
                        actual
                        [ ItemAdmission.Tool(0, valid)
                          ItemAdmission.RejectedTool(unavailable, "Tool was not offered in this request.")
                          ItemAdmission.Reply(2, body "progress") ]
                        "admission is per item")
                testCase "conflicting identities never produce executable calls or invented native results" (fun () ->
                    let first, other = tool "same" "sum" "{\"n\":1}", tool "same" "sum" "{\"n\":2}"

                    let admit pair =
                        Admission.items coreLimits [ sumDecl ] (toolResponse (List.map ModelItem.ToolCall pair))

                    let actual = admit [ first; other ]

                    Expect.equal
                        actual
                        [ ItemAdmission.Diagnostic "Conflicting tool identity: same" ]
                        "both conflicting calls are rejected"

                    Expect.isEmpty
                        (Transcript.response actual)
                        "a diagnostic without a unique call is not a native result"

                    Expect.equal
                        (admit [ first; first ])
                        [ ItemAdmission.Tool(0, first) ]
                        "identical redelivery creates one action") ] ]
