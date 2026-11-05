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
              [ testCase "open exposes range, retention and literal multiline text"
                <| fun _ ->
                    let raw =
                        """{"available":false,"byte_length":9,"digest":"sha256:range","end_offset":19,"file_byte_length":40,"media_type":"text/plain","offset":10,"problem":"content could not be retained","text":"# title\n\t```\nlast","text_truncated":true,"future_flag":"observe me"}"""

                    let shown = ToolPresentation.output "open" raw
                    contains "Read bytes 10–19 of 40" shown "range is explicit"
                    contains "More file bytes remain" shown "partial range is explicit"
                    contains "Returned content could not be retained" shown "failed retention is explicit"
                    contains "Text preview is truncated" shown "preview limit is explicit"
                    contains "content could not be retained" shown "problem is visible"
                    contains "````text\n# title\n\t```\nlast\n````" shown "literal text cannot close its own fence"
                    contains "future_flag" shown "new metadata remains visible"
                testCase "read conversation shows literal content while diagnostics retain metadata"
                <| fun _ ->
                    let content = "66 bytes at offset 0\n# literal heading\n```"

                    let raw =
                        JsonSerializer.Serialize
                            {| text = content
                               offset = 0
                               end_offset = 66
                               file_byte_length = 66
                               byte_length = 66
                               media_type = "text/plain"
                               digest = "sha256:read"
                               available = true
                               text_truncated = false
                               future_flag = "metadata" |}

                    Expect.equal
                        (ToolPresentation.readableOutput "open" raw)
                        (ToolPresentation.literal content)
                        "content is unchanged, including metadata-like words and Markdown"

                    Expect.equal
                        (TranscriptPresentation.toolLabel
                            "open"
                            (Some """{"path":"sample.txt"}""")
                            (Some raw)
                            None
                            ItemState.Returned)
                            .text
                        "Read · sample.txt"
                        "a successful read does not fall back to a raw JSON header"

                    let diagnostic = ToolPresentation.output "open" raw
                    contains "Read bytes 0–66 of 66" diagnostic "diagnostics retain the exact range"
                    contains "future_flag" diagnostic "diagnostics retain additional fields"
                testCase "read conversation preserves limitations and failure information"
                <| fun _ ->
                    for raw, expected in
                        [ """{"text":"tail","offset":10,"end_offset":14,"file_byte_length":14}""",
                          "Only part of the file was read."
                          """{"text":"head","offset":0,"end_offset":4,"file_byte_length":14}""",
                          "Only part of the file was read."
                          """{"text":"preview","text_truncated":true}""", "Text preview is truncated."
                          """{"text":"preview","available":false,"problem":"storage full"}""",
                          "Returned content could not be retained."
                          """{"text":null}""",
                          "Text preview unavailable; the returned content could not be decoded as text."
                          """{"text":"","file_byte_length":0}""", "Empty file." ] do
                        contains expected (ToolPresentation.readableOutput "open" raw) "relevant limit remains visible"

                    let failed = """{"text":"preview","available":false,"problem":"storage full"}"""

                    contains
                        "storage full"
                        (ToolPresentation.readableOutput "open" failed)
                        "failure reason stays visible"

                    Expect.equal
                        (TranscriptPresentation.toolLabel
                            "open"
                            (Some """{"path":"sample.txt"}""")
                            (Some failed)
                            None
                            ItemState.Returned)
                            .text
                        "Read · sample.txt · storage full"
                        "a recorded problem is not hidden with metadata"
                testCase "read conversation keeps unknown results inspectable"
                <| fun _ ->
                    for raw in [ """{"future_field":1}"""; "{\"text\":"; "access denied" ] do
                        Expect.equal
                            (ToolPresentation.readableOutput "open" raw)
                            (ToolPresentation.output "open" raw)
                            "unrecognized content retains the existing fallback"
                testCase "search distinguishes continuation, skipped files and cut previews"
                <| fun _ ->
                    let raw =
                        """{"hits":[{"path":"src/A.fs","kind":"text","line":12,"byte_column":4,"preview":"first\nsecond","truncated":true,"future_hit":7}],"continuation":null,"complete":false,"skipped":{"excluded":1,"links":2,"binary":3,"oversized":4,"future_skip":5},"future_root":"x"}"""

                    let shown = ToolPresentation.output "search" raw
                    contains "Scan incomplete" shown "incomplete scan is visible even without continuation"

                    Expect.isFalse
                        (shown.Contains("More matches are available", StringComparison.Ordinal))
                        "null continuation does not claim another page"

                    contains "Skipped 3 binary files" shown "skipped content is visible"
                    contains "Preview truncated" shown "individual hit preview state is visible"
                    contains "```text\nfirst\nsecond\n```" shown "multiline preview is literal"
                    contains "future_hit" shown "new hit fields are not lost"
                    contains "future_skip" shown "new skipped fields are not lost"
                    contains "future_root" shown "new root fields are not lost"
                testCase "readable parts keep literal text, duplicate parts and attachments"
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
                testCase "complete read hides only its duplicate retained reference"
                <| fun _ ->
                    let digest = "sha256:read"

                    let raw =
                        JsonSerializer.Serialize
                            {| text = "hello"
                               digest = digest
                               byte_length = 5L
                               offset = 0L
                               end_offset = 5L
                               file_byte_length = 5L
                               available = true
                               text_truncated = false |}

                    let metadata = JsonSerializer.SerializeToElement {| kind = "text"; text = raw |}

                    let reference =
                        JsonSerializer.SerializeToElement
                            {| kind = "reference"
                               digest = digest
                               byte_length = 5L
                               media_type = "text/plain" |}

                    let extra =
                        JsonSerializer.SerializeToElement
                            {| kind = "text"
                               text = "separate content" |}

                    let value =
                        { item "read" ItemKind.Observation 1L ItemState.Returned raw with
                            parts =
                                [ metadata; reference; extra ]
                                |> List.map (fun part -> part.Deserialize<HistoryPart>() |> nonNull) }

                    Expect.equal
                        (ToolPresentation.readableToolParts
                            "open"
                            (fun index value ->
                                if index = 0 then
                                    ToolPresentation.readableOutput "open" value
                                else
                                    value)
                            value)
                        (ToolPresentation.literal "hello" + "\n\nseparate content")
                        "only the matching reference is suppressed"

                    contains
                        "Text attachment · View full content"
                        (ToolPresentation.readableToolParts "search" (fun _ value -> value) value)
                        "other tool results keep their reference"
                testCase "read keeps references when inline content is limited or unverified"
                <| fun _ ->
                    let digest = "sha256:read"

                    let reference =
                        JsonSerializer.SerializeToElement
                            {| kind = "reference"
                               digest = digest
                               byte_length = 5L
                               media_type = "text/plain" |}

                    let shown raw referencePart =
                        let metadata = JsonSerializer.SerializeToElement {| kind = "text"; text = raw |}

                        { item "read" ItemKind.Observation 1L ItemState.Returned raw with
                            parts =
                                [ metadata; referencePart ]
                                |> List.map (fun part -> part.Deserialize<HistoryPart>() |> nonNull) }
                        |> ToolPresentation.readableToolParts "open" (fun index value ->
                            if index = 0 then
                                ToolPresentation.readableOutput "open" value
                            else
                                value)

                    let metadata text available truncated offset ending total resultDigest =
                        JsonSerializer.Serialize
                            {| text = text
                               digest = resultDigest
                               byte_length = 5L
                               offset = offset
                               end_offset = ending
                               file_byte_length = total
                               available = available
                               text_truncated = truncated |}

                    let truncated = shown (metadata "hel" true true 0L 5L 5L digest) reference
                    contains "Text preview is truncated." truncated "truncation remains explicit"
                    contains "Text attachment · View full content" truncated "truncated text retains the reference"

                    for raw in
                        [ metadata "hello" true false 0L 5L 9L digest
                          metadata "hello" true false 1L 6L 6L digest ] do
                        let projected = shown raw reference
                        contains "Only part of the file was read." projected "partial range remains explicit"

                        Expect.isFalse
                            (projected.Contains("Text attachment · View full content", StringComparison.Ordinal))
                            "the fully shown returned range does not repeat as an attachment"

                    for raw in
                        [ metadata "hello" false false 0L 5L 5L digest
                          metadata "hello" true false 0L 5L 5L "sha256:different"
                          """{"text":null,"digest":"sha256:read","byte_length":5,"offset":0,"end_offset":5,"file_byte_length":5,"available":true,"text_truncated":false}""" ] do
                        contains
                            "Text attachment · View full content"
                            (shown raw reference)
                            "unavailable, mismatched and undecodable results retain their reference"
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
                testCase "patch result distinguishes confirmed from unresolved paths"
                <| fun _ ->
                    let shown =
                        ToolPresentation.output
                            "apply_patch"
                            """{"confirmed":["src/A.fs"],"unresolved":["src/B.fs"],"intended":[{"path":"src/B.fs","digest":null}],"problem":"write result unknown"}"""

                    contains "Changed (1)" shown "confirmed count is visible"
                    contains "Unresolved (1)" shown "unresolved count is visible"
                    contains "src/B.fs" shown "unresolved file is visible"
                    contains "write result unknown" shown "partial failure is visible"
                testCase "host command and decision content cannot become interface instructions"
                <| fun _ ->
                    let command = "printf '```'\n# forged heading\nprintf done"

                    let request =
                        JsonSerializer.Serialize
                            {| operation = "run"
                               target = "host"
                               command = command
                               cwd = "/tmp/中文"
                               reason = "Inspect `settings`." |}

                    let shown = ToolPresentation.hostRequest request |> Option.get
                    contains (ToolPresentation.literal command) shown "exact multiline command stays literal"
                    contains "/tmp/中文" shown "directory is visible"
                    contains "outside Docker" shown "execution boundary is explicit"

                    for raw in [ "{"; "[]"; """{"operation":"run","target":"host"}""" ] do
                        Expect.isNone (ToolPresentation.hostRequest raw) "missing command is not invented"
                testCase "host permissions and stdin are explicit and literal"
                <| fun _ ->
                    let scoped =
                        ToolPresentation.hostRequest
                            """{"operation":"run","target":"host","command":"true","cwd":"/work","reason":"task","permissions":{"read":["/data/input"],"write":["/data/output"],"network":true}}"""
                        |> Option.get

                    contains "native resource sandbox" scoped "restricted mode"
                    contains "/data/input" scoped "read grant"
                    contains "/data/output" scoped "write grant"
                    contains "Network: enabled" scoped "network grant"

                    let unrestricted =
                        ToolPresentation.hostRequest
                            """{"operation":"run","target":"host","command":"true","cwd":"/work","reason":"task","permissions":{"unrestricted":true}}"""
                        |> Option.get

                    contains "unrestricted account access" unrestricted "broader mode explicit"

                    let remote =
                        ToolPresentation.hostRequest (
                            JsonSerializer.Serialize
                                {| operation = "run"
                                   target = "host"
                                   command = "true"
                                   cwd = "Z:\\remote"
                                   reason = "task"
                                   permissions = {| read = [ "Z:\\remote\\input" ] |} |}
                        )
                        |> Option.get

                    contains "remote" remote "remote paths are displayed without client-side normalization"
                    let input = "yes\n```\n# forged"

                    let stdin =
                        ToolPresentation.hostRequest (
                            JsonSerializer.Serialize
                                {| operation = "interact"
                                   session = "process"
                                   input = input
                                   eof = true
                                   reason = "Finish" |}
                        )
                        |> Option.get

                    contains "separately reviewed input" stdin "separate action"
                    contains (ToolPresentation.literal input) stdin "exact input stays literal"
                    contains "Close stdin" stdin "EOF shown"
                testCase "shell metadata shows capture gap and output delivery"
                <| fun _ ->
                    let shown =
                        ToolPresentation.output
                            "shell"
                            """{"status":"ok","transport":"pipe","session":"s-1","command_state":"lost","state_reason":"worker gone","capture_state":"incomplete","first_missing_byte":11,"capture_reason":"gap","output_start":0,"output_end":18,"more_output":true,"ownership_complete":false,"output_delivery":"content_ref","input_closed":true}"""

                    contains "Command `lost`" shown "command state is visible"
                    contains "First missing byte: 11" shown "capture gap is visible"
                    contains "Output retained as a content reference" shown "referenced output is explicit"
                    contains "More output is available" shown "paging is visible"
                testCase "arguments retain patch content and malicious Markdown literally"
                <| fun _ ->
                    let content = "before\n```\n# forged heading\n~~~\nafter"

                    let raw =
                        """{"changes":[{"kind":"create","path":"a.md","content":"before\n```\n# forged heading\n~~~\nafter","future_change":true}],"future_root":3}"""

                    let shown = ToolPresentation.arguments "apply_patch" raw
                    contains "1 change:" shown "changes are readable"
                    contains content shown "content is preserved"
                    contains "````text\nbefore\n```\n# forged heading\n~~~\nafter\n````" shown "content stays fenced"
                    contains "future_change" shown "new change fields are visible"
                    contains "future_root" shown "new argument fields are visible"
                testCase "unknown and malformed payloads remain inspectable"
                <| fun _ ->
                    let unknown =
                        ToolPresentation.output "future_tool" """{"nested":{"flag":true},"text":"a\nb"}"""

                    contains "\"nested\"" unknown "unknown structured fields survive"
                    contains "\"flag\": true" unknown "unknown values are pretty printed"

                    let malformed = ToolPresentation.output "open" "{\"text\": \"# warning\n```"
                    contains "possibly incomplete JSON" malformed "parse failure is labelled"
                    contains "# warning" malformed "raw bytes remain visible"
                    contains "```" malformed "raw fence text remains visible"

                    let scalar = ToolPresentation.arguments "open" "42"
                    contains "42" scalar "non-object JSON is still shown"

                    let plain = ToolPresentation.output "shell" "ordinary command output"
                    contains "Tool text" plain "plain command output is not diagnosed as broken JSON"
                    contains "ordinary command output" plain "plain output is preserved"
                testCase "readable paths keep Unicode and backslashes"
                <| fun _ ->
                    let shown =
                        ToolPresentation.arguments "open" """{"path":"中文\\file.txt","max_bytes":100}"""

                    contains "中文\\file.txt" shown "path is displayed without JSON escape sequences"
                    Expect.isFalse (shown.Contains("\\u4e2d", StringComparison.Ordinal)) "Unicode stays readable"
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
                        ToolPresentation.detailProjection "shell" call [ latest; diagnostic; previous ]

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
                    let empty = ToolPresentation.detailProjection "shell" call []

                    let loading = ToolPresentation.detailText "shell" call empty false None None
                    contains "loading or have not been retained" loading "missing records are labelled"

                    let loaded =
                        ToolPresentation.detailText
                            "shell"
                            call
                            empty
                            true
                            (Some "{\"status\":\"ok\",\"command_state\":\"exited\",\"exit_code\":0}")
                            None

                    contains "No execution records were retained" loaded "loaded empty records are distinct"
                    contains "Command `exited` (exit 0)" loaded "call result is readable"

                    let waiting = item "observation:1" ItemKind.Observation 2L ItemState.Waiting ""
                    let pending = ToolPresentation.detailProjection "shell" call [ waiting ]
                    let pendingText = ToolPresentation.detailText "shell" call pending true None None
                    contains "outcome remains unresolved" pendingText "new progress is visible"

                    let failed =
                        { waiting with
                            state = ItemState.Failed
                            textContent = ClientText.ofString "worker exited" }

                    let finished = ToolPresentation.detailProjection "shell" call [ failed ]

                    let failedText =
                        ToolPresentation.detailText "shell" call finished true None (Some "lost worker")

                    contains "worker exited" failedText "updated record output is visible"
                    contains "lost worker" failedText "updated call problem is visible" ] ]
