module Galatea.App.ToolPresentationTests

open System
open System.Text.Json
open Expecto
open Galatea.Tui
open Galatea.Protocol

let private contains expected actual description =
    Expect.stringContains actual expected description

let private item id kind sequence state text =
    { id = id
      kind = kind
      label = id
      tool = None
      textContent = ClientText.ofString text
      source = ClientItemSource.Record sequence
      state = state
      call = Some "call-1"
      turn = None

      record = Some(RecordId.create ("record:" + id))
      arguments = None
      summary = None
      parts = []
      availability = None
      partCount = None
      fullText = Map.empty
      contentSlices = Map.empty
      metadata = None }

let tests =
    testList
        "tool presentation"
        [ testList
              "unit"
              [ testCase "readable parts keep literal text, duplicate parts and attachments"
                <| fun _ ->
                    use first =
                        JsonDocument.Parse("""{"kind":"text","text":"Retained content part 1"}""")

                    use second =
                        JsonDocument.Parse("""{"kind":"text","text":"Retained content part 1"}""")

                    use attachment =
                        JsonDocument.Parse(
                            """{"kind":"image","media_type":"image/png","byte_length":42,"digest":"sha256:abc"}"""
                        )

                    let value =
                        { item "parts" ItemKind.User 1L ItemState.Complete "" with
                            parts =
                                [ first.RootElement.Deserialize<HistoryPart>() |> nonNull
                                  second.RootElement.Deserialize<HistoryPart>() |> nonNull
                                  attachment.RootElement.Deserialize<HistoryPart>() |> nonNull ] }

                    let shown = ToolPresentation.readableParts (fun _ text -> text) value

                    Expect.equal
                        shown
                        "Retained content part 1\n\nRetained content part 1\n\nAttachment · View full content"
                        "distinct matching parts and literal words remain in order without technical inventory"

                    Expect.isFalse (shown.Contains("image/png", StringComparison.Ordinal)) "MIME remains in diagnostics"

                    Expect.isFalse
                        (shown.Contains("sha256:abc", StringComparison.Ordinal))
                        "digest remains in diagnostics"
                testCase "displayed capture keeps real identity without claiming raw tool provenance"
                <| fun _ ->
                    let displayed =
                        ItemCaptureSource.fromContext "call:record-1" None true None
                        |> CaptureSource.toJson
                        |> JsonSerializer.SerializeToElement

                    Expect.equal
                        (ClientJson.text "kind" displayed)
                        "text"
                        "displayed excerpt is identified as supplied text"

                    Expect.equal (ClientJson.text "id" displayed) "call:record-1" "record identity is preserved"

                    let rawCall =
                        ItemCaptureSource.fromContext
                            "opaque-record-1"
                            None
                            false
                            (Some
                                { ClientConversations.item
                                      "opaque-record-1"
                                      ItemKind.Observation
                                      ""
                                      ""
                                      ClientItemSource.Local
                                      ItemState.Complete with
                                    call = Some "call-id" })
                        |> CaptureSource.toJson
                        |> JsonSerializer.SerializeToElement

                    Expect.equal (ClientJson.text "kind" rawCall) "log" "whole raw Call retains log provenance"

                    let rawMessage =
                        ItemCaptureSource.fromContext "input:record-2" None false None
                        |> CaptureSource.toJson
                        |> JsonSerializer.SerializeToElement

                    Expect.equal
                        (ClientJson.text "kind" rawMessage)
                        "message"
                        "whole message retains message provenance"
                testCase "objects read as labelled lines with literal multi-line strings and nested JSON"
                <| fun _ ->
                    let shown =
                        ToolPresentation.readable
                            """{"operation":"run","exit_code":2,"ok":false,"missing":null,"command":"printf '```'\n# forged heading","session":"s-1","nested":{"flag":true},"list":[1,2]}"""

                    contains "Operation: `run`" shown "short strings are inline code"
                    contains "Exit code: 2" shown "labels read as words and numbers stay plain"
                    contains "Ok: false" shown "booleans are plain"
                    contains "Missing: null" shown "null is shown"
                    contains "Session: `s-1`" shown "later members stay in source order"

                    contains
                        "Command:\n````text\nprintf '```'\n# forged heading\n````"
                        shown
                        "multi-line text is a literal block that cannot close its own fence"

                    contains "Nested:\n```text\n{\n  \"flag\": true\n}\n```" shown "nested objects are pretty JSON"
                    contains "List:\n```text\n[\n  1,\n  2\n]\n```" shown "arrays are pretty JSON"

                    Expect.isTrue
                        (shown.IndexOf("Operation", StringComparison.Ordinal) < shown.IndexOf(
                            "Session",
                            StringComparison.Ordinal
                        ))
                        "members keep their order"
                testCase "unknown, scalar, and malformed payloads remain inspectable"
                <| fun _ ->
                    let unknown = ToolPresentation.readable """{"nested":{"flag":true},"text":"a\nb"}"""
                    contains "\"flag\": true" unknown "unknown values are pretty printed"
                    contains "Text:\n```text\na\nb\n```" unknown "multi-line text is literal"

                    contains "42" (ToolPresentation.readable "42") "non-object JSON is still shown"

                    Expect.equal
                        (ToolPresentation.readable "\"hello\"")
                        (ToolPresentation.literal "hello")
                        "a JSON string is literal"

                    contains "{}" (ToolPresentation.readable "{}") "an empty object is still shown"

                    let malformed = ToolPresentation.readable "{\"text\": \"# warning\n```"
                    contains "possibly incomplete JSON" malformed "parse failure is labelled"
                    contains "# warning" malformed "raw bytes remain visible"
                    contains "```" malformed "raw fence text remains visible"

                    let plain = ToolPresentation.readable "ordinary command output"
                    contains "Tool text" plain "plain output is not diagnosed as broken JSON"
                    contains "ordinary command output" plain "plain output is preserved"
                testCase "readable text keeps Unicode and backslashes"
                <| fun _ ->
                    let shown = ToolPresentation.readable """{"path":"中文\\file.txt","max_bytes":100}"""

                    contains "Path: `中文\\file.txt`" shown "path is displayed without JSON escape sequences"
                    Expect.isFalse (shown.Contains("\\u4e2d", StringComparison.Ordinal)) "Unicode stays readable"
                testCase "result parts show text readably and keep attachments in order"
                <| fun _ ->
                    let value =
                        { item "result" ItemKind.Observation 1L ItemState.Returned "" with
                            parts =
                                [ { kind = ContentPartKind.Text
                                    text = Some """{"status":"ok","exit_code":0}"""
                                    digest = None
                                    media_type = None
                                    byte_length = None
                                    preview = None }
                                  { kind = ContentPartKind.Reference
                                    text = None
                                    digest = Some "sha256:out"
                                    media_type = Some "text/plain"
                                    byte_length = Some 12L
                                    preview = Some "hello output" } ] }

                    let shown =
                        ToolPresentation.readableParts
                            (fun index text ->
                                if index = 0 then
                                    ToolPresentation.readable text
                                else
                                    ToolPresentation.literal text)
                            value

                    Expect.equal
                        shown
                        ("Status: `ok`\nExit code: 0" + "\n\nText attachment · hello output")
                        "metadata first, then its retained output preview"
                testCase "explicit tool diagnostics preserve arguments and ordered source records"
                <| fun _ ->
                    let call =
                        { item "call:call-1" ItemKind.Tool 1L ItemState.Failed "" with
                            arguments = Some "{\"command\":\"git status\"}" }

                    let latest =
                        item "observation:2" ItemKind.Observation 3L ItemState.Failed "latest failure"

                    let diagnostic =
                        item "diagnostic:1" (ItemKind.Other "diagnostic") 2L ItemState.Failed "worker exited"

                    let previous =
                        item "observation:1" ItemKind.Observation 1L ItemState.Returned "earlier result"

                    let projection =
                        ToolPresentation.detailProjection call [ latest; diagnostic; previous ]

                    Expect.isSome projection.arguments "formatted arguments remain available to the details view"
                    contains "git status" projection.arguments.Value "argument value is retained"

                    Expect.equal
                        (projection.records |> List.map _.id)
                        [ "observation:1"; "diagnostic:1"; "observation:2" ]
                        "records are projected in source sequence order"

                    Expect.equal projection.records[0].text "earlier result" "raw observation result remains accessible"

                    Expect.equal
                        projection.records[1].record
                        (Some(RecordId.create "record:diagnostic:1"))
                        "diagnostic identity remains accessible"
                testCase "details body reflects record loading, progress, and failures"
                <| fun _ ->
                    let call = item "call:call-1" ItemKind.Tool 1L ItemState.Running ""
                    let empty = ToolPresentation.detailProjection call []

                    let loading = ToolPresentation.detailText call empty false None None
                    contains "loading or have not been retained" loading "missing records are labelled"

                    let loaded =
                        ToolPresentation.detailText
                            call
                            empty
                            true
                            (Some "{\"status\":\"ok\",\"command_state\":\"exited\",\"exit_code\":0}")
                            None

                    contains "No execution records were retained" loaded "loaded empty records are distinct"
                    contains "Command state: `exited`" loaded "call result is readable"
                    contains "Exit code: 0" loaded "numbers read without quotes"

                    let waiting = item "observation:1" ItemKind.Observation 2L ItemState.Waiting ""
                    let pending = ToolPresentation.detailProjection call [ waiting ]
                    let pendingText = ToolPresentation.detailText call pending true None None
                    contains "outcome remains unresolved" pendingText "new progress is visible"

                    let failed =
                        { waiting with
                            state = ItemState.Failed
                            textContent = ClientText.ofString "worker exited" }

                    let finished = ToolPresentation.detailProjection call [ failed ]

                    let failedText =
                        ToolPresentation.detailText call finished true None (Some "lost worker")

                    contains "worker exited" failedText "updated record output is visible"
                    contains "lost worker" failedText "updated call problem is visible" ] ]
