module Galatea.App.ToolPresentationTests

open System
open System.Text.Json
open Expecto
open Galatea.Tui
open Galatea.Protocol

let private contains expected actual description =
    Expect.stringContains actual expected description

let private item id kind sequence state text =
    ({
        id = id
        label = id
        textContent = ClientText.ofString text
        source = ClientItemSource.Record sequence
        state = state
        call = Some "call-1"
        turn = None
        record = Some(RecordId.create ("record:" + id))
        parts = []
        availability = None
        partCount = None
        fullText = Map.empty
        body = ClientItemBody.create kind text
    })

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "any tool renders a diff fence from preview or fetched text"
                <| fun () ->
                    let entry =
                        ((item "custom tool" ItemKind.Tool 1L ItemState.Returned "ok")
                         |> ClientViewTestFixture.editTool (fun tool ->
                             { tool with
                                 identity = ToolIdentity.ofName "custom"
                             })
                         |> ClientViewTestFixture.withToolDiff (
                             Some
                                 {
                                     text = "+```preview"
                                     complete = false
                                 }
                         ))

                    let preview = ToolPresentation.diffText entry |> Option.get
                    contains "````diff\n+```preview\n````" preview "embedded backticks cannot close the fence"
                    contains "Partial diff" preview "available paging is visible"

                    let exact =
                        { entry with
                            fullText = Map.ofList [ RecordField.Diff, "-old\n+new" ]
                        }
                        |> ToolPresentation.diffText
                        |> Option.get

                    contains "```diff\n-old\n+new\n```" exact "loaded patch replaces the preview"
                    Expect.isFalse (exact.Contains("Partial diff", StringComparison.Ordinal)) "the full patch is shown"

                testCase "readable parts keep literal text, duplicate parts and attachments"
                <| fun _ ->
                    let value =
                        { item "parts" ItemKind.User 1L ItemState.Complete "" with
                            parts =
                                [
                                    HistoryPart.Text "Retained content part 1"
                                    HistoryPart.Text "Retained content part 1"
                                    HistoryPart.Image("files/example.png", "image/png", Some 42L)
                                ]
                        }

                    let shown = ToolPresentation.readableParts (fun _ text -> text) value

                    Expect.equal
                        shown
                        "Retained content part 1\n\nRetained content part 1\n\nImage attachment"
                        "distinct matching parts and literal words remain in order without technical inventory"

                    Expect.isFalse (shown.Contains("image/png", StringComparison.Ordinal)) "MIME remains in diagnostics"

                    Expect.isFalse
                        (shown.Contains("files/example.png", StringComparison.Ordinal))
                        "the file reference remains in diagnostics"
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
                        (shown.IndexOf("Operation", StringComparison.Ordinal) <
                            shown.IndexOf("Session", StringComparison.Ordinal))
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
                testCase "readable keeps exact literal output and formats JSON scalars"
                <| fun _ ->
                    for raw in
                        [
                            "  stdout\n`payload`"
                            "diff --git a/a b/a\n+one"
                            "no change"
                            "  中文\r\n"
                            ""
                        ] do
                        Expect.equal (ToolPresentation.readable raw) ("Tool text:\n" + ToolPresentation.literal raw) raw

                    Expect.equal (ToolPresentation.readable "  true\n") (ToolPresentation.literal "true") "JSON boolean"
                    Expect.equal (ToolPresentation.readable """{"exit_code":0}""") "Exit code: 0" "JSON object"

                testCase "readable text keeps Unicode and backslashes"
                <| fun _ ->
                    let shown = ToolPresentation.readable """{"path":"中文\\file.txt","max_bytes":100}"""

                    contains "Path: `中文\\file.txt`" shown "path is displayed without JSON escape sequences"
                    Expect.isFalse (shown.Contains("\\u4e2d", StringComparison.Ordinal)) "Unicode stays readable"
                testCase "result parts show text readably and keep attachments in order"
                <| fun _ ->
                    let value =
                        { item "result" ItemKind.Tool 1L ItemState.Returned "" with
                            parts =
                                [
                                    HistoryPart.Text """{"status":"ok","exit_code":0}"""
                                    HistoryPart.Saved("saved.txt", "hello output", Some 12L)
                                ]
                        }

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
                testCase "tool diagnostics format retained arguments and the stored outcome"
                <| fun _ ->
                    let call =
                        item
                            "call:call-1"
                            ItemKind.Tool
                            1L
                            ItemState.Returned
                            "{\"status\":\"ok\",\"command_state\":\"exited\",\"exit_code\":0}"
                        |> ClientViewTestFixture.editTool (fun tool ->
                            { tool with
                                arguments = Some "{\"command\":\"git status\"}"
                            })

                    let returned = ToolPresentation.detailText call.arguments (Some call.text) None None
                    contains "git status" returned "arguments remain available"
                    contains "Command state: `exited`" returned "the result is readable"
                    contains "Exit code: 0" returned "numbers read without quotes"

                    let failed =
                        ToolPresentation.detailText call.arguments None (Some "worker exited") None

                    contains "## Failure" failed "the outcome determines the heading"
                    contains "worker exited" failed "the failure text remains available"
            ]
    ]


module private Presentation =

    open System
    open System.Collections.Generic
    open System.IO
    open Expecto
    open Galatea.App
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui

    open Galatea.App.ClientViewTestFixture

    let tests =
        testList
            "tool group presentation/unit"
            [
                testCase "consecutive reads and skills fold and expand without folding mutations"
                <| fun () ->
                    let items =
                        [
                            tool "read-a" "read" "/src/A.fs"
                            tool "read-b" "read" "/src/B.fs"
                            tool "skill" "skill" "guide"
                            tool "edit" "edit" "/src/C.fs"
                            tool "shell" "shell" "dotnet test"
                        ]

                    let state =
                        items
                        |> List.fold (fun state item -> ClientConversations.add state.selected item state) (ready ())
                        |> ClientPresentationFixture.initialize 100 24

                    let reader = state.interaction.reader state.readerKey
                    Expect.equal reader.Entries.Length 3 "one exploration branch plus two side-effect calls"
                    let group = reader.Entries.Head
                    Expect.stringContains group.label "read 2 files" "read count is semantic"
                    Expect.stringContains group.label "load 1 skill" "skills stay represented"
                    Expect.isFalse group.expanded "branch starts folded"
                    let expanded = state |> act (ClientAction.ToggleDetails group.id)

                    Expect.isTrue
                        (expanded.interaction.reader expanded.readerKey).Entries.Head.expanded
                        "disclosure opens the group"

                    Expect.stringContains
                        (expanded.interaction.reader expanded.readerKey).Entries.Head.text
                        "B.fs"
                        "every call remains inspectable in the branch"

                    Expect.equal
                        (reader.Entries |> List.tail |> List.map _.id)
                        [ "edit"; "shell" ]
                        "mutations remain individually visible"
                testCase "wide mutation headers use compact separators and diff counts"
                <| fun () ->
                    let path = "/src/" + String.replicate 10 "directory/" + "file.fs"

                    let edit =
                        tool "edit" "edit" path
                        |> withToolDiff (
                            Some
                                {
                                    text = "--- a\n+++ b\n-old\n+new\n+next\n"
                                    complete = false
                                }
                        )

                    let state =
                        ready ()
                        |> ClientConversations.add "s" edit
                        |> ClientPresentationFixture.initialize 160 24

                    let reader = state.interaction.reader state.readerKey
                    let wide = reader.Layout(160, 24)

                    Expect.equal
                        (wide.Rows |> Array.map _.text)
                        [| $"▸ edit · {path} · +2 −1 (partial) ✓" |]
                        "single-line header excludes patch metadata and padding"

                    let narrow = reader.Layout(52, 24)
                    Expect.stringContains narrow.Rows[0].text "· …" "path clipping keeps the end"
                    Expect.stringContains narrow.Rows[0].text "file.fs · +2 −1 (partial)" "both basename and diff fit"

                testCase "reasoning headers show the latest live line and first settled line"
                <| fun () ->
                    let reason =
                        item
                            "Reasoning"
                            ItemKind.Reasoning
                            1L
                            ItemState.Streaming
                            "\r\n#\r\n# First  thought\r\n- middle\r\n> * Latest\t progress\r\n>\r\n"

                    let render source expanded =
                        let state =
                            ready ()
                            |> ClientConversations.add "s" source
                            |> ClientPresentationFixture.initialize 100 24

                        let state =
                            if expanded then
                                act (ClientAction.ToggleDetails source.id) state
                            else
                                state

                        (state.interaction.reader state.readerKey).Layout(100, 24).Rows

                    let settled =
                        { reason with
                            state = ItemState.Complete
                        }

                    Expect.equal
                        (render reason false |> Array.map _.text)
                        [| "▸ Reasoning · Latest progress" |]
                        "live header uses the last meaningful line"

                    Expect.equal
                        (render settled false |> Array.map _.text)
                        [| "▸ Reasoning · First thought ✓" |]
                        "settled header uses the first meaningful line"

                    let expanded = render settled true
                    Expect.equal expanded[0].text "▾ Reasoning ✓" "expanded header leaves the excerpt in the body"
                    Expect.exists expanded (fun row -> row.text.Contains "First") "first line is still present"
                    Expect.exists expanded (fun row -> row.text.Contains "Latest") "last line is still present"

                testCase "reasoning excerpts unwrap emphasis and skip fence markers"
                <| fun () ->
                    for text, status, expected in
                        [
                            "```fsharp\n```\n**Checking the layout**", ItemState.Complete, "Checking the layout"
                            "*Thinking...*\n~~~fsharp\n~~~", ItemState.Streaming, "Thinking..."
                            "+ __Strong__", ItemState.Complete, "Strong"
                            "- _Emphasis_", ItemState.Complete, "Emphasis"
                            "-flag", ItemState.Complete, "-flag"
                            "+flag", ItemState.Complete, "+flag"
                            "*literal", ItemState.Complete, "*literal"
                        ] do
                        let source = item "Reasoning" ItemKind.Reasoning 1L status text

                        let state =
                            ready ()
                            |> ClientConversations.add "s" source
                            |> ClientPresentationFixture.initialize 80 24

                        let entry = (state.interaction.reader state.readerKey).Entries.Head
                        Expect.equal entry.label ("Reasoning · " + expected) text

                testCase "narrow reasoning headers preserve the interrupted badge"
                <| fun () ->
                    let source =
                        item "Reasoning" ItemKind.Reasoning 1L ItemState.Interrupted "Checking the layout"

                    let state =
                        ready ()
                        |> ClientConversations.add "s" source
                        |> ClientPresentationFixture.initialize 29 24

                    let reader = state.interaction.reader state.readerKey

                    for width, expected in
                        [
                            13, "▸ interrupted"
                            25, "▸ Reasoning · interrupted"
                            28, "▸ Reasoning · interrupted"
                            29, "▸ Reasoning · interrupted · …"
                        ] do
                        let row = (reader.Layout(width, 24).Rows |> Array.exactlyOne)
                        Expect.equal row.text expected $"header at width {width}"

                testCase "expanded inline tools separate arguments, result, failure, diff and approval"
                <| fun () ->
                    let tool =
                        item "edit" ItemKind.Tool 1L ItemState.Returned "updated"
                        |> editTool (fun tool ->
                            { tool with
                                arguments = Some """{"path":"file.fs"}"""
                            })
                        |> withToolDiff (Some { text = "-old\n+new"; complete = true })

                    let expanded width source =
                        let state =
                            ready ()
                            |> ClientConversations.add "s" source
                            |> ClientPresentationFixture.initialize width 24
                            |> act (ClientAction.ToggleDetails source.id)

                        state.interaction.reader state.readerKey

                    let headings source =
                        let reader = expanded 100 source

                        reader.Layout(100, 24).Rows
                        |> Array.choose (fun row -> if row.style = Subheading then Some row.text else None)

                    Expect.equal
                        (headings tool)
                        [| "┆ Arguments"; "┆ Result"; "┆ Diff" |]
                        "the structured headings appear on their own railed rows"

                    let failed =
                        { tool with state = ItemState.Failed }
                        |> editTool (fun body ->
                            { body with
                                arguments = Some " { } "
                                diff = None
                            })

                    Expect.equal
                        (headings failed)
                        [| "┆ Failure" |]
                        "failure has its own heading and empty input is omitted"

                    let waiting =
                        { failed with
                            state = ItemState.Blocked
                            textContent = ClientText.ofString ""
                        }
                        |> editTool (fun body ->
                            { body with
                                arguments = tool.arguments
                                awaitingApproval = true
                            })

                    Expect.equal
                        (headings waiting)
                        [| "┆ Arguments"; "┆ Approval" |]
                        "approval stays separate from input"

                    let source =
                        item "edit" ItemKind.Tool 1L ItemState.Returned ""
                        |> withToolDiff (Some { text = "-old\n+new"; complete = true })

                    let entry = (expanded 80 source).Entries.Head
                    Expect.isTrue entry.expanded "the tool is open"
                    Expect.equal entry.text "### Diff\n\n```diff\n-old\n+new\n```" "the patch is the only section"
            ]


let tests = testList "tool presentation" (existingTests @ [ Presentation.tests ])
