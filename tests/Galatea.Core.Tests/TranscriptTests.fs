module Galatea.Core.TranscriptTests

open Expecto

let tests =
    testList
        "transcript"
        [ testList
              "unit"
              [ testCase "new tool results precede guidance without rewriting earlier conversation" (fun () ->
                    let session = SessionId.derive [ "s" ] |> ok

                    let input id position kind text =
                        { id = EntryId.derive [ id ] |> ok
                          session = session
                          position = position
                          source = owner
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
                          TranscriptItem.Input(owner, body "current goal")
                          TranscriptItem.Input(owner, body "guidance") ]
                        "only the new input batch is ordered") ] ]
