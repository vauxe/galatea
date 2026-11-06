module Galatea.Core.TranscriptTests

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

let tests =
    testList
        "transcript"
        [ testList
              "unit"
              [ testCase "new tool results precede guidance without rewriting earlier conversation"
                <| fun () ->
                    let session = SessionId.derive [ "s" ] |> ok

                    let source = InputSource.User

                    let input id position kind text =
                        { id = EntryId.derive [ id ] |> ok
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
                              input "presentation" 10L InputKind.Presentation "current goal"
                              input "result" 9L (InputKind.ToolResult "call") "result" ]

                    Expect.equal
                        actual
                        [ history.Head
                          TranscriptItem.ToolResult("call", body "result")
                          TranscriptItem.Input(source, body "current goal")
                          TranscriptItem.Input(source, body "guidance") ]
                        "only the new input batch is ordered" ] ]
