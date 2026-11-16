module Galatea.App.TranscriptTests

open Expecto
open Galatea.Tui

let private entry id text =
    { id = id
      kind = Message
      summary = TranscriptSummary.plain ""
      text = text
      state = Galatea.Protocol.ItemState.Complete
      complete = true
      expanded = true }

let private state width height entries =
    TranscriptState().SetEntries(entries).Layout(width, height)

let private position entryId offset = { entryId = entryId; offset = offset }

let private select (view: TranscriptState) first last =
    view.BeginSelection(first).ExtendSelection(last)

let private hostSummary action subject outcome : Galatea.Protocol.ToolSummary option =
    Some
        { action = action
          subject = subject
          outcome = outcome
          detail = None }

let tests =
    testList
        "transcript"
        [ testList
              "unit"
              [ testCase "summary punctuation stays inside its semantic part"
                <| fun () ->
                    let summary =
                        TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some "printf 'a · b'") (Some "failed · retry later"))
                            Galatea.Protocol.ItemState.Failed

                    Expect.equal
                        summary.parts
                        [ StatusPart, "failed"
                          ActionPart, "Run"
                          SubjectPart, "printf 'a · b'"
                          OutcomePart, "failed · retry later" ]
                        "display punctuation cannot create fields"

                    let item =
                        { entry "tool" "output" with
                            kind = Tool
                            summary = summary
                            state = Galatea.Protocol.ItemState.Failed }

                    let view = state 120 4 [ item ]

                    let selected =
                        view
                            .BeginSelectionAt(TranscriptPosition.Summary(position "tool" 0))
                            .ExtendSelectionAt(TranscriptPosition.Summary(position "tool" summary.text.Length))

                    Expect.equal selected.SelectedText summary.text "copy keeps literal separators and exact offsets"

                    Expect.equal
                        (selected.Layout(40, 4)).SelectedText
                        summary.text
                        "resize preserves the captured source"
                testCase "shared glyph eviction preserves an older reading snapshot"
                <| fun _ ->
                    let source id text = { entry id text with kind = Source }
                    let body = String.replicate 6 (String.replicate 2000 "x" + "\n")
                    let content = "界é👩‍💻\n" + body
                    let oldEntry = source "old" content
                    let old = state 8 1 [ oldEntry ] |> fun view -> view.Scroll(-100)
                    let selected = select old (position "old" 0) (position "old" content.Length)

                    let describe (row: TranscriptRow) =
                        row.text,
                        row.sourceStart,
                        row.sourceEnd,
                        row.DisplayWidth,
                        (row.cells |> List.map (fun cell -> cell.text, cell.sourceStart, cell.sourceEnd))

                    let originalRows = selected.Rows |> Array.map describe
                    let originalCopy = selected.SelectedText
                    let originalMarkdown = selected.SelectedMarkdown
                    let originalVisible = selected.VisibleRows[0].text

                    // Each entry has six cacheable physical lines. Reading all
                    // of them exceeds the shared 8 MiB budget while old stays live.
                    for index in 1..12 do
                        let transient = state 8 1 [ source (sprintf "evict-%d" index) body ]

                        transient.Rows |> Array.iter (fun row -> ignore row.text)

                    System.GC.Collect()
                    System.GC.WaitForPendingFinalizers()
                    System.GC.Collect()

                    Expect.equal (selected.Rows |> Array.map describe) originalRows "old styled rows reconstruct"
                    Expect.equal selected.SelectedText originalCopy "source copy survives eviction"
                    Expect.equal selected.SelectedMarkdown originalMarkdown "Markdown copy survives eviction"
                    Expect.equal selected.VisibleRows[0].text originalVisible "scroll anchor remains on old content"

                    let resized = selected.Layout(4, 1)
                    let fresh = state 4 1 [ oldEntry ]

                    Expect.equal
                        (resized.Rows |> Array.map describe)
                        (fresh.Rows |> Array.map describe)
                        "reflow equals a fresh parse"

                    Expect.equal resized.SelectedText originalCopy "reflow preserves selected source"
                    Expect.equal resized.VisibleRows[0].text originalVisible "resize keeps the reading anchor"

                    let changed = selected.SetEntries [ { oldEntry with text = "replacement" } ]
                    Expect.equal selected.Rows[0].text originalVisible "new revisions cannot mutate the old snapshot"
                    Expect.equal changed.Rows[0].text "replacement" "new revision shows its own source"

                testCase "horizontal movement visits adjacent source glyphs across Unicode and Markdown decoration"
                <| fun _ ->
                    let source =
                        (state
                            8
                            1
                            [ { entry "file" "a👩‍💻b" with
                                  kind = Source } ])
                            .MoveToStart()

                    let first = source.MoveHorizontal(1, true)

                    Expect.equal
                        first.Cursor
                        (Some(TranscriptPosition.Text(position "file" 1)))
                        "first key reaches emoji"

                    Expect.equal first.SelectedText "a" "first key selects one glyph"
                    let second = first.MoveHorizontal(1, true)

                    Expect.equal
                        second.Cursor
                        (Some(TranscriptPosition.Text(position "file" 6)))
                        "second key crosses joined emoji"

                    Expect.equal second.SelectedText "a👩‍💻" "emoji is selected whole"
                    let third = second.MoveHorizontal(1, true)
                    Expect.equal third.SelectedText "a👩‍💻b" "last glyph is reachable"
                    Expect.equal (third.MoveHorizontal(-1, true)).SelectedText "a👩‍💻" "left moves one glyph back"

                    let tool =
                        { entry "tool" "**a**b" with
                            kind = Tool
                            summary = { parts = [ ActionPart, "Run" ] } }

                    let header = (state 20 3 [ tool ]).MoveToStart()

                    Expect.equal
                        header.Cursor
                        (Some(TranscriptPosition.Summary(position "tool" 0)))
                        "summary is distinct from source"

                    let firstSource = header.MoveHorizontal(3, false).MoveHorizontal(1, false)

                    Expect.equal
                        firstSource.Cursor
                        (Some(TranscriptPosition.Text(position "tool" 2)))
                        "entry skips hidden opening marker"

                    let oneGlyph = firstSource.MoveHorizontal(1, true)
                    Expect.equal oneGlyph.SelectedText "a" "right selects one visible glyph across closing marker"
                    let twoGlyphs = oneGlyph.MoveHorizontal(1, true)
                    Expect.equal twoGlyphs.SelectedText "ab" "the next visible glyph remains adjacent"

                    Expect.equal
                        (twoGlyphs.MoveHorizontal(-1, true)).SelectedText
                        "a"
                        "left returns to the prior visible glyph"

                testCase "wide rows materialize only visible complete graphemes"
                <| fun _ ->
                    let view =
                        state
                            80
                            2
                            [ { entry "wide" (String.replicate 262144 "x" + "界é👩‍💻tail") with
                                  kind = Source } ]

                    let row = view.Rows[0]
                    // Source entries at >= 16 cols carry a 5-column " 1 │ " decoration gutter.
                    let visible = row.VisibleCells(262149, 5) |> Seq.toList

                    Expect.equal
                        (visible |> List.map (fun (x, cell) -> x, cell.text))
                        [ 0, "界"; 2, "é"; 3, "👩‍💻" ]
                        "visible columns retain whole graphemes"

                    Expect.equal
                        (visible |> List.map (fun (_, cell) -> cell.sourceStart))
                        [ 262144; 262145; 262147 ]
                        "source offsets remain exact"

                    System.GC.Collect()
                    System.GC.WaitForPendingFinalizers()
                    System.GC.Collect()
                    let before = System.GC.GetAllocatedBytesForCurrentThread()

                    for _ = 1 to 20 do
                        row.VisibleCells(262049, 80) |> Seq.length |> ignore

                    let allocated = System.GC.GetAllocatedBytesForCurrentThread() - before
                    Expect.isLessThan allocated (1024L * 1024L) "offscreen glyphs do not become display cells"

                testCase "source bursts defer layout until a frame needs it"
                <| fun _ ->
                    let prefix = String.replicate 10000 "| cell | other |\n"

                    let updates =
                        [ for index = 1 to 20 do
                              { entry "stream" ("| A | B |\n| --- | --- |\n" + prefix + string index) with
                                  complete = false } ]

                    let mutable view = TranscriptState()
                    let before = System.GC.GetAllocatedBytesForCurrentThread()

                    for update in updates do
                        view <- view.SetEntries [ update ]

                    let allocated = System.GC.GetAllocatedBytesForCurrentThread() - before

                    Expect.isLessThan
                        allocated
                        (8L * 1024L * 1024L)
                        "unpresented revisions do not build character layouts"

                    Expect.equal view.Entries [ List.last updates ] "coalescing retains all of the latest source"

                    Expect.stringContains
                        (view.Layout(40, 4).VisibleRows |> Array.map _.text |> String.concat "\n")
                        "20"
                        "the final revision is presented"
                testCase "reflow shares character data instead of reallocating the loaded history"
                <| fun _ ->
                    let entries =
                        [ for index = 1 to 100 do
                              entry (string index) (String.replicate 2048 "x") ]

                    let mutable view = state 80 10 entries
                    let before = System.GC.GetAllocatedBytesForCurrentThread()

                    for index = 1 to 20 do
                        view <- view.Layout((if index % 2 = 0 then 80 else 120), 10)

                    let allocated = System.GC.GetAllocatedBytesForCurrentThread() - before

                    Expect.isLessThan
                        allocated
                        (32L * 1024L * 1024L)
                        "reflow allocation follows rows, not repeated per-character parsing"

                    Expect.equal view.Entries entries "reflow retains every source message"
                testCase "table prefix survives appended links while source mapping matches a fresh parse"
                <| fun _ ->
                    let prefix =
                        "| A | B |\n| --- | --- |\n" + String.replicate 200 "| 中文 é | 👩‍💻 |\n" + "\n"

                    let initial =
                        { entry "stream" (prefix + "[site](https://example.org") with
                            complete = false }

                    let first = state 20 5 [ initial ]
                    let retained = first.Rows[0]
                    let mutable incremental = first

                    for suffix in
                        [ ")"
                          ")\n\n[reference][id]"
                          ")\n\n[reference][id]\n\n[id]: https://example.com" ] do
                        let next =
                            { initial with
                                text = initial.text + suffix }

                        incremental <- incremental.SetEntries [ next ]
                        let fresh = state 20 5 [ next ]

                        let describe (row: TranscriptRow) =
                            row.text, row.sourceStart, row.sourceEnd, row.cells

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            "incremental and whole-document rendering agree"

                        Expect.isTrue
                            (obj.ReferenceEquals(retained, incremental.Rows[0]))
                            "the independent table stays reusable"

                    let resized = incremental.Layout(7, 5)
                    let expected = state 7 5 incremental.Entries

                    Expect.equal
                        (resized.Rows |> Array.map _.text)
                        (expected.Rows |> Array.map _.text)
                        "resize reparses the latest revision when needed"
                testCase "growing table link and fence tails match final full rendering and source copy"
                <| fun _ ->
                    let chunks =
                        [ "| Name | Link |\n| --- | --- |\n| short | [si"
                          "te][ref] |\n| longer name | [other](https://exam"
                          "ple.org) |\n\n[ref]: https://example.com\n\n```text\nfirst"
                          "\nsecond\n```\n" ]

                    let mutable source = ""

                    let mutable view =
                        state
                            16
                            8
                            [ { entry "stream" "" with
                                  complete = false } ]

                    for chunk in chunks do
                        source <- source + chunk

                        view <-
                            view.SetEntries
                                [ { entry "stream" source with
                                      complete = false } ]

                        ignore view.Rows

                    view <- view.SetEntries [ entry "stream" source ]
                    let fresh = state 16 8 [ entry "stream" source ]

                    let describe (row: TranscriptRow) =
                        row.text,
                        row.style,
                        row.sourceStart,
                        row.sourceEnd,
                        (row.cells |> List.map (fun cell -> cell.sourceStart, cell.sourceEnd, cell.link))

                    Expect.equal
                        (view.Rows |> Array.map describe)
                        (fresh.Rows |> Array.map describe)
                        "final geometry and source mapping agree"

                    let copied = select view (position "stream" 0) (position "stream" source.Length)

                    let copiedFresh =
                        select fresh (position "stream" 0) (position "stream" source.Length)

                    Expect.equal copied.SelectedText copiedFresh.SelectedText "display copy matches final full parse"
                    Expect.equal copied.SelectedMarkdown source "retained Markdown copy keeps exact source"
                testCase "incremental Markdown agrees with fresh parsing across block and reference boundaries"
                <| fun _ ->
                    let samples =
                        [ "```text\nclosed\n```\n", "next paragraph"
                          "Intro\n\n```text\nclosed\n```\n\nrest", " more"
                          "Intro\n\n[known][id] [later][new]\n\n[id]: /old\n\nend", "\n\n[new]: /new"
                          "Intro\n\n<script>\n\n", "let x=1\n</script>\n\nafter"
                          "Intro\n\n  indented text", "\ncontinued"
                          "Intro\n\n- first\n\n", "  continuation\n- second"
                          "Intro\n\n[id]: /old", " \"title\"\n\n[id]"
                          "Intro\n\nunresolved [x]\n\nlast", "\n\n[x]: /url" ]

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.hardBreakAfter, row.style, row.cells

                    for before, suffix in samples do
                        let initial =
                            { entry "stream" before with
                                complete = false }

                        let original = state 20 5 [ initial ]
                        let changed = { initial with text = before + suffix }
                        let incremental = original.SetEntries [ changed ]
                        let fresh = state 20 5 [ changed ]

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            ("append source: " + before)

                        let again =
                            { changed with
                                text = changed.text + "\n\nfinal" }

                        Expect.equal
                            ((incremental.SetEntries [ again ]).Rows |> Array.map describe)
                            ((state 20 5 [ again ]).Rows |> Array.map describe)
                            "cached append summary remains valid across further appends"

                testCase "closed Markdown prefixes retain rows after long stable paragraphs"
                <| fun _ ->
                    for prefix in [ "```text\nclosed\n```\n\n"; "[link][id]\n\n[id]: https://example.org\n\n" ] do
                        let initial =
                            { entry "stream" (prefix + String.replicate 8192 "x" + "\n\ntail") with
                                complete = false }

                        let original = state 80 3 [ initial ]
                        let prefixRow = original.Rows[0]
                        let middleRow = original.Rows[10]

                        let changed =
                            original.SetEntries
                                [ { initial with
                                      text = initial.text + " more" } ]

                        Expect.isTrue (obj.ReferenceEquals(prefixRow, changed.Rows[0])) "the closed prefix is retained"

                        Expect.isTrue
                            (obj.ReferenceEquals(middleRow, changed.Rows[10]))
                            "the independent long paragraph is retained"

                testCase "pending projections coalesce without reviving invalidated selection"
                <| fun _ ->
                    let original = state 20 4 [ entry "a" "original" ]
                    let mutable superseded = 0

                    let pending =
                        original.SetEntriesDeferred(
                            lazy
                                (superseded <- superseded + 1
                                 [ entry "a" "intermediate" ])
                        )

                    let latest = pending.SetEntriesDeferred(lazy [ entry "a" "latest" ])
                    Expect.equal latest.VisibleRows[0].text "latest" "the frame presents the latest source"
                    Expect.equal superseded 0 "superseded projection is not needed by the latest frame"
                    Expect.equal pending.VisibleRows[0].text "intermediate" "older snapshots keep their own source"
                    Expect.equal original.VisibleRows[0].text "original" "reading does not change earlier snapshots"
                    let selected = select original (position "a" 0) (position "a" 8)
                    let replaced = selected.SetEntriesDeferred(lazy [ entry "a" "replacement" ])
                    let restored = replaced.SetEntriesDeferred(lazy [ entry "a" "original" ])
                    Expect.isNone restored.Selection "a transient rewrite invalidates captured source immediately"
                testCase "reading and replacement leave earlier transcript snapshots unchanged"
                <| fun _ ->
                    let original = state 20 4 [ entry "a" "first"; entry "b" "second" ]
                    let expectedRows = original.Rows |> Array.map _.text
                    let borrowedRows = original.Rows
                    borrowedRows[0] <- borrowedRows[1]

                    Expect.equal (original.Rows |> Array.map _.text) expectedRows "a caller cannot replace a saved row"

                    let selected =
                        select original { entryId = "a"; offset = 1 } { entryId = "a"; offset = 3 }

                    Expect.isNone original.Selection "selection returns a new snapshot"
                    Expect.equal selected.SelectedText "ir" "replacement has the new selection"

                    let resized = selected.Layout(3, 4)
                    Expect.equal (selected.Rows |> Array.map _.text) expectedRows "layout does not change its input"
                    Expect.equal resized.SelectedText "ir" "layout preserves the new selection"
                testCase "file readers preserve literal source and selection through resize"
                <| fun _ ->
                    let text = "# source **not emphasis**\nlet value_name = \"中文\""
                    let mutable view = state 12 8 [ { entry "file" text with kind = Source } ]

                    view <- select view (position "file" 0) (position "file" text.Length)

                    Expect.equal view.SelectedText text "file text is not parsed as Markdown"
                    view <- view.Layout(60, 12)
                    Expect.equal view.SelectedText text "source selection survives resizing"
                testCase "simple symbols relayout decoration without changing source selection"
                <| fun _ ->
                    let item =
                        { entry
                              "tool"
                              ("| A | B |\n| --- | --- |\n| left | right |\n\n"
                               + ([ 1..21 ] |> List.map (sprintf "line%02d") |> String.concat "\n")) with
                            kind = Tool
                            summary = { parts = [ ActionPart, "LongCommand"; SubjectPart, "status" ] }
                            expanded = true }

                    let original = state 24 8 [ item ]
                    let cursor = TranscriptPosition.Text(position "tool" 3)

                    let selected =
                        original.BeginSelection(position "tool" 0).ExtendSelection(position "tool" item.text.Length)
                        |> fun view -> view.SetCursor cursor

                    let simple = selected.SetSimpleSymbols(true).Layout(24, 8)
                    Expect.stringStarts original.Rows[0].text "╶─ ▾ " "Unicode mode uses its inset disclosure marker"

                    Expect.stringStarts
                        simple.Rows[0].text
                        "-- [-] "
                        "simple mode uses its wider inset disclosure marker"

                    Expect.equal
                        simple.SelectedText
                        selected.SelectedText
                        "mode change preserves the rendered selection's copy text"

                    Expect.equal simple.Cursor (Some cursor) "mode change keeps the source cursor"

                    Expect.isTrue
                        (simple.Rows |> Array.exists (fun row -> row.text.Contains '|'))
                        "table decoration uses an ASCII separator"

                    Expect.isFalse
                        (simple.Rows |> Array.exists (fun row -> row.text.Contains '│'))
                        "simple mode has no box-drawing separator"

                    let narrow = simple.Layout(10, 8)
                    Expect.isTrue (narrow.Rows[0].text.Contains "...") "small headers reserve room for ASCII omission"

                    Expect.isTrue
                        (narrow.Rows[0].cells |> List.sumBy _.width <= 10)
                        "header geometry uses the actual replacement width"

                    let tight = narrow.Layout(8, 8)
                    Expect.isTrue (tight.Rows[0].DisplayWidth <= 8) "the inset header remains bounded at eight columns"

                    let restored = tight.SetSimpleSymbols(false).Layout(24, 8)
                    Expect.stringStarts restored.Rows[0].text "╶─ ▾ " "Unicode mode can be restored"

                    Expect.equal
                        restored.SelectedText
                        selected.SelectedText
                        "selection also survives restoring the mode"
                testCase "code copy reads only the block under the source cursor"
                <| fun _ ->
                    let source = "before\n```fsharp\nlet x = 1\r\nlet y = 2\n```\nafter"
                    let baseView = state 50 10 [ entry "code" source ]

                    let at (value: string) =
                        baseView.SetCursor(TranscriptPosition.Text(position "code" (source.IndexOf value)))

                    Expect.equal
                        (at "let x").CodeBlockAtCursor
                        (Some "let x = 1\r\nlet y = 2")
                        "fences are omitted while internal line endings remain"

                    Expect.isNone (at "before").CodeBlockAtCursor "ordinary prose is not a code block"
                    Expect.isNone (at "```fsharp").CodeBlockAtCursor "the opening fence is not copied"

                    let indented = "before\n\n    one\n    two\n"
                    let indentedView = state 40 10 [ entry "indented" indented ]

                    let atCode =
                        indentedView.SetCursor(TranscriptPosition.Text(position "indented" (indented.IndexOf "one")))

                    Expect.equal atCode.CodeBlockAtCursor (Some "one\ntwo") "indented code is dedented without a fence"
                testCase "tabs copy as source characters from files and fenced code"
                <| fun _ ->
                    let file =
                        state
                            12
                            4
                            [ { entry "file" "\tX" with
                                  kind = Source } ]

                    let selectedFile = select file (position "file" 0) (position "file" 2)
                    Expect.equal selectedFile.Rows[0].text "    X" "file tab remains expanded on screen"
                    Expect.equal selectedFile.SelectedText "\tX" "file copy retains the source tab once"

                    let code = state 12 4 [ entry "code" "```text\n\tX\n```" ]
                    let selectedCode = select code (position "code" 8) (position "code" 10)
                    Expect.equal selectedCode.Rows[0].text "─ text" "fenced header renders its language tag"
                    Expect.equal selectedCode.Rows[1].text "    X" "fenced tab remains expanded on screen"
                    Expect.equal selectedCode.SelectedText "\tX" "fenced copy retains the source tab once"
                testCase "tool outcome badges preserve failures and uncertainty states"
                <| fun _ ->
                    let states = [ "failed"; "waiting"; "unknown"; "refused"; "indeterminate" ]

                    for value in states do
                        let policy =
                            TranscriptPresentation.statePolicy (Galatea.Protocol.ItemState.ofKey value)

                        Expect.equal policy.badge (Some value) (value + " stays visible")
                        Expect.isTrue policy.needsAttention (value + " needs attention")

                    Expect.equal
                        (TranscriptPresentation.label "open · access denied" Galatea.Protocol.ItemState.Refused).text
                        "open · access denied · refused"
                        "refused state is shown beside tool detail"

                    Expect.equal
                        (TranscriptPresentation.label "open · outcome unclear" Galatea.Protocol.ItemState.Indeterminate)
                            .text
                        "open · outcome unclear · indeterminate"
                        "indeterminate state is shown beside tool detail"

                    let unfamiliar =
                        TranscriptPresentation.statePolicy (Galatea.Protocol.ItemState.Other "future-state")

                    Expect.equal unfamiliar.badge (Some "future-state") "unrecognized states stay visible"
                    Expect.isTrue unfamiliar.needsAttention "unrecognized states need attention"
                testCase "local delivery labels do not duplicate their status"
                <| fun _ ->
                    Expect.equal
                        (TranscriptPresentation.label "You · sending" Galatea.Protocol.ItemState.Sending).text
                        "You · sending"
                        "one sending indicator"

                    Expect.equal
                        (TranscriptPresentation.label "User shell · sharing" Galatea.Protocol.ItemState.Sharing).text
                        "User shell · sharing"
                        "one sharing indicator"

                    Expect.isTrue
                        (TranscriptPresentation.statePolicy Galatea.Protocol.ItemState.Sending).active
                        "admission remains provisional"

                    Expect.isTrue
                        (TranscriptPresentation.statePolicy Galatea.Protocol.ItemState.Streaming).active
                        "streaming remains active"

                    Expect.equal
                        (TranscriptPresentation.label "Reasoning" Galatea.Protocol.ItemState.Streaming).text
                        "Reasoning"
                        "growing output needs no streaming badge"

                    Expect.isNone
                        (TranscriptPresentation.summaryBadge Galatea.Protocol.ItemState.Streaming)
                        "tool summaries also omit the internal streaming status"
                testCase "tool headers render the host summary or fall back to the tool name"
                <| fun _ ->
                    Expect.equal
                        (TranscriptPresentation.toolSummary
                            "open"
                            (hostSummary "Read" (Some "src/Auth.fs") None)
                            Galatea.Protocol.ItemState.Returned)
                            .text
                        "Read · src/Auth.fs"
                        "action and subject only"

                    Expect.equal
                        (TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some "make test") (Some "exit 1"))
                            Galatea.Protocol.ItemState.Failed)
                            .parts
                        [ StatusPart, "failed"
                          ActionPart, "Run"
                          SubjectPart, "make test"
                          OutcomePart, "exit 1" ]
                        "parts keep their semantic roles"

                    Expect.equal
                        (TranscriptPresentation.toolSummary "mcp__lookup" None Galatea.Protocol.ItemState.Returned).text
                        "mcp__lookup"
                        "without a summary the tool name is the action"

                    let long = String.replicate 200 "abcdefghij"

                    let parts =
                        (TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some long) (Some long))
                            Galatea.Protocol.ItemState.Returned)
                            .parts

                    let length role =
                        parts |> List.find (fun (part, _) -> part = role) |> snd |> String.length

                    Expect.equal (length SubjectPart) 72 "the subject is excerpted to 72 characters"
                    Expect.equal (length OutcomePart) 100 "the outcome is excerpted to 100 characters"
                testCase "host command headers use structured approval states at narrow widths"
                <| fun _ ->
                    let summary = hostSummary "Run on host" (Some "pwd") None

                    for status, badge in
                        [ "reviewing", "Reviewing"
                          "awaiting_user", "Awaiting approval"
                          "approved", "Approved"
                          "denied", "Approval denied"
                          "failed", "Review failed"
                          "cancelled", "Review cancelled" ] do
                        let summary =
                            TranscriptPresentation.toolSummary "shell" summary Galatea.Protocol.ItemState.Running
                            |> TranscriptPresentation.withApproval (
                                Some
                                    { reviewer = "model"
                                      status = status
                                      rationale = "reason" }
                            )

                        Expect.equal (List.head summary.parts) (StatusPart, badge) "review leads"

                        for width in [ 40; 80; 120 ] do
                            let item =
                                { entry "host" "Review details" with
                                    kind = Tool
                                    summary = summary
                                    state = Galatea.Protocol.ItemState.Running
                                    expanded = false }

                            let view = state width 4 [ item ]
                            Expect.stringContains view.Rows[0].text badge "status survives resizing"
                testCase "tool headers keep failure and uncertainty visible with inline output"
                <| fun _ ->
                    let failed =
                        TranscriptPresentation.toolSummary
                            "open"
                            (hostSummary "Read" (Some "secret.txt") (Some "outside permitted scope"))
                            Galatea.Protocol.ItemState.Refused

                    let waiting =
                        TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some "dotnet test") (Some "approval required"))
                            Galatea.Protocol.ItemState.Waiting

                    let unknown =
                        TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" None (Some "first line\nsecond line"))
                            Galatea.Protocol.ItemState.Unknown

                    Expect.equal
                        failed.text
                        "refused · Read · secret.txt · outside permitted scope"
                        "failure state leads the summary"

                    Expect.equal
                        waiting.text
                        "waiting · Run · dotnet test · approval required"
                        "waiting state leads the summary"

                    Expect.equal unknown.text "unknown · Run · first line second line" "unknown state leads the summary"

                    let item =
                        { entry "tool" "full retained output" with
                            kind = Tool
                            summary = failed
                            state = Galatea.Protocol.ItemState.Refused
                            expanded = false }

                    let view = state 100 2 [ item ]
                    Expect.equal view.Rows[0].text ("╶─ " + failed.text) "header retains the failure"
                    Expect.equal view.Rows[1].text "  └ full retained output" "short result is visible"
                    Expect.equal (view.HitDisclosure(0, 0)) None "short output needs no disclosure"
                testCase "tool summaries keep state and useful fields visible at narrow widths"
                <| fun _ ->
                    let path = "src/sandboxed/workspaces/security/private/A.fs"

                    let cases =
                        [ "refused", Some "outside permitted scope", None, "outside", "outside permitted scope"
                          "waiting", Some "approval required", None, "approval", "approval required"
                          "unknown", None, Some "response uncertain", "response", "response uncertain" ]

                    for width in [ 40; 80 ] do
                        for toolState, problem, result, narrowOutcome, wideOutcome in cases do
                            let label =
                                TranscriptPresentation.toolSummary
                                    "open"
                                    (hostSummary "Read" (Some path) (problem |> Option.orElse result))
                                    (Galatea.Protocol.ItemState.ofKey toolState)

                            let item =
                                { entry "tool" "raw retained response with source anchors" with
                                    kind = Tool
                                    summary = label
                                    state = Galatea.Protocol.ItemState.ofKey toolState
                                    expanded = false }

                            let view = state width 1 [ item ]
                            let rendered = view.Rows |> Array.filter (fun row -> row.style = DetailHeader)
                            let text = rendered |> Array.map _.text |> String.concat ""

                            Expect.all rendered (fun row -> row.DisplayWidth <= width) "header rows fit the terminal"

                            Expect.stringContains text toolState "failure or uncertainty is visible"
                            Expect.stringContains text "Read" "action remains visible"
                            Expect.stringContains text "A.fs" "the target basename remains useful"

                            Expect.stringContains
                                text
                                (if width = 40 then narrowOutcome else wideOutcome)
                                "the outcome remains useful at this width"

                            Expect.isTrue
                                (rendered
                                 |> Array.collect (fun row -> row.cells |> List.toArray)
                                 |> Array.exists (fun cell -> cell.sourceStart >= 0))
                                "summary has its own selectable range"

                            let expanded = state width 4 [ { item with expanded = true } ]

                            let mutable copied =
                                select
                                    expanded
                                    (position "tool" 0)
                                    (position "tool" "raw retained response with source anchors".Length)

                            Expect.equal
                                copied.SelectedText
                                "raw retained response with source anchors"
                                "compacting the header does not change copied source text"

                            copied <- copied.Layout(width + 20, 4)

                            Expect.equal
                                copied.SelectedText
                                "raw retained response with source anchors"
                                "source selection survives resize"
                testCase "soft wrapping keeps source offsets and copies without inserted newline"
                <| fun _ ->
                    let mutable view = state 3 5 [ entry "one" "abcdef" ]
                    Expect.equal (view.Rows |> Array.map _.text) [| "abc"; "def" |] "wrapped rows"

                    Expect.equal
                        (view.HitTest(1, 1))
                        (Some(TranscriptPosition.Text(position "one" 4)))
                        "second row maps to source"

                    view <- select view { entryId = "one"; offset = 1 } { entryId = "one"; offset = 5 }
                    Expect.equal view.SelectedText "bcde" "copy contains no display newline"
                testCase "wide and combining graphemes do not split at a terminal column"
                <| fun _ ->
                    let mutable view = state 3 5 [ entry "one" "界e\u0301x" ]
                    Expect.equal (view.Rows |> Array.map _.text) [| "界é"; "x" |] "display columns determine wrap"

                    Expect.equal
                        (view.HitTest(1, 0))
                        (Some(TranscriptPosition.Text(position "one" 0)))
                        "second wide cell maps to same cluster"

                    view <- select view { entryId = "one"; offset = 2 } { entryId = "one"; offset = 3 }
                    Expect.equal view.SelectedText "é" "partial combining cluster expands to whole glyph"
                testCase "prose wraps at spaces without changing copied whitespace or source positions"
                <| fun _ ->
                    let text = "Keep  the current session.\nNext line."
                    let mutable view = state 16 12 [ entry "prose" text ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "Keep  the "; "current session."; "Next line." |]
                        "whole words move to the next row"

                    view <- select view (position "prose" 0) (position "prose" text.Length)

                    Expect.equal view.SelectedText text "soft breaks preserve spaces and hard breaks"
                    view <- view.Layout(9, 12)
                    Expect.equal view.SelectedText text "reflow preserves the same copied text"
                    let mixed = "界界 abcdefghij"
                    let mutable view = state 5 12 [ entry "mixed" mixed ]

                    Expect.isTrue
                        (view.Rows |> Array.forall (fun row -> row.cells |> List.sumBy _.width <= 5))
                        "wide graphemes and long words respect the available width"

                    view <- select view (position "mixed" 0) (position "mixed" mixed.Length)

                    Expect.equal view.SelectedText mixed "fallback wrapping keeps all source text"
                testCase "selection survives append and reflow under a stable entry ID"
                <| fun _ ->
                    let mutable view = state 5 3 [ entry "stream" "hello" ]
                    view <- select view { entryId = "stream"; offset = 0 } { entryId = "stream"; offset = 5 }

                    view <-
                        view.SetEntries
                            [ { entry "stream" "hello world" with
                                  complete = false } ]

                    view <- view.Layout(3, 3)
                    Expect.equal view.SelectedText "hello" "new characters do not extend selection"

                    Expect.equal
                        view.Selection
                        (Some(
                            TranscriptPosition.Text(position "stream" 0),
                            TranscriptPosition.Text(position "stream" 5)
                        ))
                        "source positions stay fixed"
                testCase "a joined emoji completed across deltas stays whole in a prior selection"
                <| fun _ ->
                    let mutable view =
                        state
                            8
                            4
                            [ { entry "stream" "👩" with
                                  complete = false } ]

                    view <- select view { entryId = "stream"; offset = 0 } { entryId = "stream"; offset = 2 }

                    view <-
                        view.SetEntries
                            [ { entry "stream" "👩‍💻 next" with
                                  complete = false } ]

                    view <- view.Layout(8, 4)
                    Expect.equal view.SelectedText "👩‍💻" "new code points complete selected grapheme"
                    Expect.equal view.SelectedMarkdown "👩‍💻" "source range includes the completed grapheme"
                    Expect.equal view.SelectionRanges (Map.ofList [ "stream", (0, 5) ]) "the next character is excluded"
                testCase "interior append keeps selected source and rendered text frozen"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "alpha"; entry "b" "**bold**"; entry "c" "omega" ]

                    let selected = select original (position "a" 1) (position "c" 2)

                    let appended =
                        selected.SetEntries [ entry "a" "alpha"; entry "b" "**bold** extra"; entry "c" "omega" ]

                    Expect.equal appended.Selection selected.Selection "selection endpoints retain their identities"
                    Expect.equal appended.SelectedText "lpha\n\nbold\n\nom" "rendered copy excludes appended text"
                    Expect.equal appended.SelectedMarkdown "lpha\n\n**bold**\n\nom" "source copy excludes appended text"

                    Expect.equal
                        appended.SelectionRanges
                        (Map.ofList [ "a", (1, 5); "b", (0, 8); "c", (0, 2) ])
                        "the interior source end remains frozen"
                testCase "reverse selection freezes the interior entry on append"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "alpha"; entry "b" "middle"; entry "c" "omega" ]

                    let selected = select original (position "c" 2) (position "a" 1)

                    let appended =
                        selected.SetEntries [ entry "a" "alpha"; entry "b" "middle extra"; entry "c" "omega" ]

                    Expect.equal appended.Selection selected.Selection "reverse endpoints keep their direction"
                    Expect.equal appended.SelectedText "lpha\n\nmiddle\n\nom" "reverse copy excludes appended text"
                    Expect.equal appended.SelectedMarkdown "lpha\n\nmiddle\n\nom" "reverse source copy stays frozen"
                    Expect.equal appended.SelectionRanges["b"] (0, 6) "interior range retains its old end"
                testCase "entries inserted between selected endpoints stay outside the selection"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "alpha"; entry "b" "middle"; entry "c" "omega" ]

                    let selected = select original (position "a" 1) (position "c" 2)

                    let inserted =
                        selected.SetEntries
                            [ entry "a" "alpha"
                              entry "new-before" "before"
                              entry "b" "middle"
                              entry "new-after" "after"
                              entry "c" "omega" ]

                    Expect.equal inserted.Selection selected.Selection "selection endpoints remain stable"
                    Expect.equal inserted.SelectedText "lpha\n\nmiddle\n\nom" "new entries are not copied"
                    Expect.equal inserted.SelectedMarkdown "lpha\n\nmiddle\n\nom" "new source is not copied"

                    Expect.equal
                        inserted.SelectionRanges
                        (Map.ofList [ "a", (1, 5); "b", (0, 6); "c", (0, 2) ])
                        "new entries have no selected ranges"
                testCase "interior append completes only the selected final grapheme"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "one"; { entry "b" "👩" with complete = false }; entry "c" "two" ]

                    let selected = select original (position "a" 0) (position "c" 1)

                    let appended =
                        selected.SetEntries
                            [ entry "a" "one"
                              { entry "b" "👩‍💻Z" with
                                  complete = false }
                              entry "c" "two" ]

                    Expect.equal
                        appended.SelectedText
                        "one\n\n👩‍💻\n\nt"
                        "completed grapheme is copied without the next character"

                    Expect.equal appended.SelectedMarkdown "one\n\n👩‍💻\n\nt" "source copy follows the same boundary"
                    Expect.equal appended.SelectionRanges["b"] (0, 5) "interior range extends through the grapheme"
                testCase "rewriting a completed selected grapheme invalidates selection and bookmark"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "one"; { entry "b" "👩" with complete = false }; entry "c" "two" ]

                    let selected = select original (position "a" 0) (position "c" 1)

                    let completed =
                        selected.SetEntries
                            [ entry "a" "one"
                              { entry "b" "👩‍💻" with
                                  complete = false }
                              entry "c" "two" ]

                    Expect.equal
                        completed.SelectedText
                        "one\n\n👩‍💻\n\nt"
                        "the first update completes the selected glyph"

                    Expect.equal completed.SelectionRanges["b"] (0, 5) "completion extends the frozen source range"

                    let saved = completed.Bookmark()

                    let rewritten =
                        completed.SetEntries
                            [ entry "a" "one"
                              { entry "b" "👩‍🚀" with
                                  complete = false }
                              entry "c" "two" ]

                    Expect.isNone rewritten.Selection "a later rewrite cannot replace the selected glyph"

                    Expect.isNone
                        (rewritten.RestoreBookmark(saved).Selection)
                        "bookmark cannot restore the replaced glyph"
                testCase "copy across messages uses one blank separator"
                <| fun _ ->
                    let mutable view = state 30 10 [ entry "a" "one"; entry "b" "two" ]
                    view <- select view { entryId = "a"; offset = 1 } { entryId = "b"; offset = 2 }
                    Expect.equal view.SelectedText "ne\n\ntw" "separate selected messages"
                testCase "conversation roles form a readable hierarchy without entering copied source"
                <| fun _ ->
                    let user =
                        { entry "user" "Request" with
                            kind = UserMessage }

                    let reason =
                        { entry "reason" "check one" with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Thinking" }

                    let tool =
                        { entry "tool" "first result\nsecond result" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source" }

                    let answer =
                        { entry "answer" "Answer ready" with
                            kind = AssistantMessage }

                    for width in [ 40; 80 ] do
                        let view = state width 12 [ user; reason; tool; answer ]

                        Expect.equal
                            (view.Rows |> Array.map _.text)
                            [| "▐ Request"
                               ""
                               "╭─ ▾ Thinking"
                               "│ ⋮ check one"
                               "╰─ ▾ Read source"
                               "  └ first result"
                               "    second result"
                               ""
                               "  Answer ready" |]
                            "speakers and related detail have distinct spacing and indentation"

                        Expect.all view.Rows (fun row -> row.DisplayWidth <= width) "every row fits the viewport"

                        Expect.equal view.Rows[0].style Prose "user beam stays compact without padding rows"
                        Expect.equal view.Rows[1].style Prose "entry spacing remains ordinary background"

                        for rowIndex in [ 1; 7 ] do
                            Expect.isNone (view.HitTest(0, rowIndex)) "a spacer is not a click target"

                        Expect.isNone (view.HitTest(0, 4)) "tool spine inset is outside summary text"

                        Expect.equal
                            (view.HitTest(5, 4))
                            (Some(TranscriptPosition.Summary(position "tool" 0)))
                            "tool text remains the summary hit target"

                        Expect.equal
                            (view.Rows[5].cells |> List.take 4 |> List.map _.sourceStart)
                            [ -1; -1; -1; -1 ]
                            "the tool branch is decoration"

                        Expect.equal
                            (view.Rows[8].cells |> List.take 2 |> List.map _.sourceStart)
                            [ -1; -1 ]
                            "the assistant inset is decoration"

                        for item in [ user; reason; tool; answer ] do
                            let copied = select view (position item.id 0) (position item.id item.text.Length)
                            Expect.equal copied.SelectedText item.text "role decoration never enters source copy"

                    let ordinary = state 40 4 [ entry "first" "alpha"; entry "second" "beta" ]

                    Expect.equal
                        (ordinary.Rows |> Array.map _.text)
                        [| "alpha"; "beta" |]
                        "generic messages keep their spacing"
                testCase "simple symbols and very narrow widths preserve role source"
                <| fun _ ->
                    let answer =
                        { entry "answer" "abcdef" with
                            kind = AssistantMessage }

                    let tool =
                        { entry "tool" "abcdef" with
                            kind = Tool
                            summary = { parts = [ ActionPart, "Run" ] } }

                    let simple = (state 40 8 [ tool; answer ]).SetSimpleSymbols(true).Layout(40, 8)

                    Expect.equal
                        simple.Rows[0].text
                        "-- [-] Run"
                        "simple symbols retain the tool spine inset and disclosure"

                    Expect.equal simple.Rows[1].text "  | abcdef" "simple symbols retain the tool branch"
                    Expect.equal simple.Rows[3].text "  abcdef" "simple symbols retain the assistant inset"

                    for width in [ 2; 3; 5 ] do
                        for item in [ tool; answer ] do
                            let view = state width 12 [ item ]
                            let copied = select view (position item.id 0) (position item.id item.text.Length)
                            Expect.equal copied.SelectedText item.text "narrow rendering retains the full source"
                            Expect.all view.Rows (fun row -> row.DisplayWidth <= width) "narrow rows fit"
                testCase "display spacing and detail headers do not enter copied source"
                <| fun _ ->
                    let user =
                        { entry "user" "alpha" with
                            summary = TranscriptSummary.plain "You" }

                    let read =
                        { entry "read" "hidden" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                            expanded = false }

                    let run =
                        { entry "run" "unshown" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Run tests"
                            expanded = false }

                    let assistant =
                        { entry "assistant" "omega" with
                            summary = TranscriptSummary.plain "Assistant" }

                    let mutable view =
                        state 30 12 [ entry "plain" "preface"; user; read; run; assistant ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "preface"
                           "You"
                           "alpha"
                           ""
                           "╭─ ▸ Read source"
                           "╰─ ▸ Run tests"
                           ""
                           "Assistant"
                           "omega" |]
                        "adjacent labelled blocks connect via activity spine, and completed tools fold to 1-line spine rows"

                    view <- select view { entryId = "user"; offset = 1 } { entryId = "assistant"; offset = 3 }

                    Expect.equal
                        view.SelectedText
                        "lpha\n\nRead source\n\nRun tests\n\nAssistant\n\nome"
                        "copy includes visible summaries and excludes folded tool bodies"

                    view <- view.Layout(20, 12)

                    Expect.equal
                        view.SelectedText
                        "lpha\n\nRead source\n\nRun tests\n\nAssistant\n\nome"
                        "selection remains region anchored after resize"

                    view <-
                        view.SetEntries [ entry "plain" "preface"; user; { read with expanded = true }; run; assistant ]

                    view <- view.Layout(20, 12)

                    Expect.equal
                        view.Rows[4].text
                        "╭─ ▾ Read source"
                        "expanded completed tool marks its disclosure state"

                    Expect.equal
                        view.SelectedText
                        "lpha\n\nRead source\n\nRun tests\n\nAssistant\n\nome"
                        "later expansion cannot grow the previously captured selection"
                testCase "complete Markdown hides syntax while incomplete source stays visible"
                <| fun _ ->
                    let mutable view =
                        state 30 10 [ entry "a" "**bold** [site](https://example.org) $x^2$" ]

                    Expect.equal view.Rows[0].text "bold site $x^2$" "rendered prose keeps literal formula"

                    let unfinished =
                        state
                            30
                            10
                            [ { entry "b" "**bold [site](" with
                                  complete = false } ]

                    Expect.stringContains unfinished.Rows[0].text "**bold" "unfinished emphasis is readable"
                    Expect.stringContains unfinished.Rows[0].text "[site](" "unfinished link is readable"
                testCase "link hit testing uses only displayed linked cells across wrapping"
                <| fun _ ->
                    let view = state 6 5 [ entry "link" "Before [file](src/A.fs) after" ]

                    let linked =
                        view.Rows
                        |> Array.mapi (fun rowIndex row -> rowIndex, row)
                        |> Array.tryPick (fun (rowIndex, row) ->
                            let mutable column = 0

                            row.cells
                            |> List.tryPick (fun cell ->
                                let at = column
                                column <- column + cell.width

                                if cell.link = "src/A.fs" then Some(at, rowIndex) else None))
                        |> Option.defaultWith (fun () -> failtest "Expected linked cell")

                    let column, row = linked
                    Expect.equal (view.LinkAt(column, row)) (Some "src/A.fs") "linked glyph resolves"
                    Expect.equal (view.LinkAt(-1, row)) None "negative column is not a link"
                    Expect.equal (view.LinkAt(0, 5)) None "outside visible rows is not a link"

                    let plain = state 40 3 [ entry "plain" "See [file](src/A.fs) now" ]
                    Expect.equal (plain.LinkAt(0, 0)) None "unlinked prose is not clickable"
                    Expect.equal (plain.LinkAt(9, 0)) None "space following the label is not clickable"
                testCase "escaped Markdown stays literal while valid inline styles render"
                <| fun _ ->
                    let markdown = "\\*literal\\* \\[site](https://example.org) **strong**"
                    let mutable view = state 80 4 [ entry "escaped" markdown ]

                    Expect.equal
                        view.Rows[0].text
                        "*literal* [site](https://example.org) strong"
                        "escapes do not start markup"

                    let cells = view.Rows[0].cells

                    Expect.isTrue
                        (cells
                         |> List.exists (fun cell -> cell.text = "s" && cell.emphasis.HasFlag InlineStyle.Strong))
                        "valid strong text is styled"

                    Expect.isFalse
                        (cells |> List.exists (fun cell -> cell.text = "[" && cell.link <> ""))
                        "escaped link label remains literal"

                    view <- select view (position "escaped" 0) (position "escaped" markdown.Length)

                    Expect.equal view.SelectedText view.Rows[0].text "rendered copy follows displayed source spans"
                    Expect.equal view.SelectedMarkdown markdown "Markdown copy retains escapes and delimiters"
                testCase "backslash escape pairs retain one slash per pair"
                <| fun _ ->
                    for count in 1..4 do
                        let source = String.replicate count "\\" + "*word"
                        let mutable view = state 80 4 [ entry "escapes" source ]
                        let expected = String.replicate (count / 2) "\\" + "*word"
                        Expect.equal view.Rows[0].text expected "paired slashes and escaped marker remain visible"
                testCase "code spans respect matching backtick runs and keep markup literal"
                <| fun _ ->
                    let mutable view = state 80 4 [ entry "code-span" "``a ` **b**`` and *italic*" ]

                    Expect.equal
                        view.Rows[0].text
                        "a ` **b** and italic"
                        "matching double backticks enclose literal Markdown"

                    let code = view.Rows[0].cells |> List.take 9
                    Expect.all code (fun cell -> cell.emphasis.HasFlag InlineStyle.Code) "content carries code styling"
                testCase "a different fence marker cannot close a code block"
                <| fun _ ->
                    let mutable view =
                        state 80 6 [ entry "fences" "```fsharp\nlet x = 1\n~~~\nlet y = 2\n```" ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "─ fsharp"; "let x = 1"; "~~~"; "let y = 2" |]
                        "tilde stays inside backtick fence"

                    Expect.equal view.Rows[0].style CodeHeader "fenced code opens with a language header"
                    Expect.all (view.Rows |> Array.skip 1) (fun row -> row.style = Code) "all content remains code"
                testCase "code and diff colors retain exact visible signs and source text"
                <| fun _ ->
                    let code = state 80 5 [ entry "code" "```fsharp\nlet value = \"x\"\n```" ]

                    Expect.equal code.Rows[0].style CodeHeader "fenced header separates language label"

                    Expect.isTrue
                        (code.Rows[1].cells
                         |> List.exists (fun cell -> cell.text = "l" && cell.token = Keyword))
                        "language keyword receives its lexical role"

                    Expect.isTrue
                        (code.Rows[1].cells
                         |> List.exists (fun cell -> cell.text = "x" && cell.token = Literal))
                        "string content receives its lexical role"

                    let diffText = "diff --git a/a b/a\n@@ -1 +1 @@\n-old\n+new"

                    let mutable diff =
                        state
                            80
                            6
                            [ { entry "changes" diffText with
                                  kind = Source } ]

                    Expect.equal diff.Rows[2].text "-old" "removed sign remains visible"
                    Expect.equal diff.Rows[3].text "+new" "added sign remains visible"
                    Expect.all diff.Rows[2].cells (fun cell -> cell.token = Removed) "removed line has its token"
                    Expect.all diff.Rows[3].cells (fun cell -> cell.token = Added) "added line has its token"

                    diff <- select diff (position "changes" 0) (position "changes" diffText.Length)

                    Expect.equal diff.SelectedText diffText "diff selection copies signs and real newlines"
                testCase "block and inline spans render setext headings and reference links"
                <| fun _ ->
                    let text = "Title\n=====\n\nSee [site][id].\n\n[id]: https://example.org"
                    let mutable view = state 80 8 [ entry "references" text ]
                    Expect.equal view.Rows[0].text "Title" "setext underline is hidden"
                    Expect.equal view.Rows[0].style Heading "heading uses the parser block"

                    Expect.isFalse
                        (view.Rows |> Array.exists (fun row -> row.text.Contains("=====")))
                        "underline stays hidden"

                    Expect.isFalse
                        (view.Rows |> Array.exists (fun row -> row.text.Contains("[id]:")))
                        "definition stays hidden"

                    Expect.isTrue
                        (view.Rows
                         |> Array.collect (fun row -> row.cells |> List.toArray)
                         |> Array.exists (fun cell -> cell.text = "s" && cell.link = "https://example.org"))
                        "reference destination resolves from the whole document"
                testCase "stream append reuses completed rows and keeps source selection"
                <| fun _ ->
                    let initial = "Intro\n\npartial"

                    let mutable view =
                        state
                            80
                            8
                            [ { entry "stream" initial with
                                  complete = false } ]

                    let retained = view.Rows[0]
                    view <- select view { entryId = "stream"; offset = 7 } { entryId = "stream"; offset = 14 }

                    view <-
                        view.SetEntries
                            [ { entry "stream" "Intro\n\npartial more" with
                                  complete = false } ]

                    Expect.isTrue (obj.ReferenceEquals(retained, view.Rows[0])) "finished block keeps its row object"
                    Expect.equal view.SelectedText "partial" "append does not extend selected source"
                    Expect.equal view.Rows[2].cells.Head.sourceStart 7 "tail source offset remains absolute"
                testCase "plain streamed paragraph appends reuse earlier wrapped rows"
                <| fun _ ->
                    let initial = String.replicate 4096 "x"

                    let first =
                        { entry "stream" initial with
                            complete = false }

                    let mutable incremental = state 32 4 [ first ]
                    let retained = incremental.Rows[0]

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.hardBreakAfter, row.style, row.cells

                    let mutable text = initial

                    for suffix in [ "a"; "b"; "c"; "d"; "e"; "f" ] do
                        text <- text + suffix
                        let changed = { first with text = text }
                        incremental <- incremental.SetEntries [ changed ]
                        let fresh = state 32 4 [ changed ]

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            "the direct tail geometry matches a full Markdown parse"

                        Expect.isTrue
                            (obj.ReferenceEquals(retained, incremental.Rows[0]))
                            "rows before the mutable wrapped tail keep their geometry"
                testCase "assistant stream append keeps one marker and the same source copy"
                <| fun _ ->
                    let first =
                        { entry "answer" "abcdefghij" with
                            kind = AssistantMessage
                            complete = false }

                    let mutable incremental = state 8 8 [ first ]
                    incremental <- select incremental (position "answer" 0) (position "answer" first.text.Length)

                    let describe (view: TranscriptState) =
                        view.Rows
                        |> Array.map (fun row -> row.text, row.sourceStart, row.sourceEnd, row.cells)

                    for source in [ "abcdefghijkl"; "abcdefghijklmno" ] do
                        let changed = { first with text = source }
                        incremental <- incremental.SetEntries [ changed ]
                        let fresh = state 8 8 [ changed ]

                        Expect.equal
                            (describe incremental)
                            (describe fresh)
                            "streaming layout matches a fresh projection"

                        Expect.equal incremental.SelectedText first.text "append preserves the selected source range"

                        Expect.all
                            incremental.Rows
                            (fun row -> row.text.StartsWith "  ")
                            "all rows keep the clean two-column assistant inset"

                    let completed =
                        incremental.SetEntries
                            [ { first with
                                  text = "abcdefghijklmno"
                                  complete = true } ]

                    Expect.equal
                        (describe completed)
                        (describe incremental)
                        "confirmation keeps the same visible hierarchy"

                    Expect.equal completed.SelectedText first.text "confirmation does not expand the source selection"
                testCase "plain stream tail rewinds to a complete Unicode text element"
                <| fun _ ->
                    let prefix = String.replicate 160 "x"

                    let first =
                        { entry "stream" (prefix + "\uD83D") with
                            complete = false }

                    let mutable incremental = state 24 4 [ first ]

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.style, row.cells

                    let append suffix =
                        let next =
                            { first with
                                text = incremental.Entries.Head.text + suffix }

                        incremental <- incremental.SetEntries [ next ]
                        let fresh = state 24 4 [ next ]

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            "a newly completed grapheme is prepared from its original boundary"

                    append "\uDE00"
                    append "e"
                    append "\u0301"
                    append "👩"
                    append "\u200D"
                    append "💻"
                    append "🇺"
                    append "🇸"
                testCase "unclosed plain code fence appends glyph chunks without replacing its header"
                <| fun _ ->
                    let initial = "```text\n" + String.replicate 4096 "x"

                    let first =
                        { entry "stream" initial with
                            complete = false
                            summary = TranscriptSummary.plain "Assistant" }

                    let mutable incremental = state 32 4 [ first ]
                    let opener = incremental.Rows[0]
                    let body = incremental.Rows |> Array.last
                    Expect.equal body.style Code "the unfinished fence body stays code"
                    Expect.isTrue body.horizontal "the body remains one unwrapped physical line"

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.horizontal, row.style, row.cells

                    let mutable text = initial

                    for index = 1 to 256 do
                        text <- text + "a"
                        let changed = { first with text = text }
                        incremental <- incremental.SetEntries [ changed ]

                        if index % 64 = 0 then
                            let fresh = state 32 4 [ changed ]

                            Expect.equal
                                (incremental.Rows |> Array.map describe)
                                (fresh.Rows |> Array.map describe)
                                "composed source metrics match an unclosed fenced block after repeated deltas"

                        Expect.isTrue
                            (obj.ReferenceEquals(opener, incremental.Rows[0]))
                            "the visible header is retained while body text streams"

                    let appendAndCompare suffix =
                        text <- text + suffix
                        let changed = { first with text = text }
                        incremental <- incremental.SetEntries [ changed ]
                        let fresh = state 32 4 [ changed ]

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            "tab, whitespace, newline, and carriage return handling matches a fresh parse"

                    appendAndCompare "  "
                    appendAndCompare "\t  z"
                    appendAndCompare "\n  next"
                    appendAndCompare "\rmore"

                    let closed = { first with text = text + "\n```" }
                    let finished = incremental.SetEntries [ closed ]
                    let fresh = state 32 4 [ closed ]

                    Expect.equal
                        (finished.Rows |> Array.map describe)
                        (fresh.Rows |> Array.map describe)
                        "closing a fence replaces the open preview"
                testCase "coalesced code appends reuse the last presented prefix"
                <| fun _ ->
                    let initial =
                        { entry "stream" ("```text\n" + String.replicate 1024 "x") with
                            complete = false
                            summary = TranscriptSummary.plain "Assistant" }

                    let original = state 40 6 [ initial ]

                    let first =
                        { initial with
                            text = initial.text + "a" }

                    let last = { initial with text = first.text + "b" }

                    let pending =
                        original.SetEntriesDeferred(
                            lazy [ first ],
                            sourceChange = fun _ -> TranscriptSourceChange.Append(initial.text.Length, "a")
                        )

                    let consumed =
                        pending
                            .SetEntriesDeferred(
                                lazy [ last ],
                                sourceChange = fun _ -> TranscriptSourceChange.Append(first.text.Length, "b")
                            )
                            .Layout(40, 6)

                    Expect.isTrue
                        (obj.ReferenceEquals(original.Rows[0], consumed.Rows[0]))
                        "coalescing preserves the cached header"

                    Expect.equal
                        (consumed.Rows |> Array.last |> _.text)
                        (String.replicate 1024 "x" + "ab")
                        "all deferred fragments are rendered"
                testCase "container prefixes remain hidden in an unfinished quoted fence"
                <| fun _ ->
                    let view = state 40 6 [ entry "quoted" "> ```text\n> body" ]
                    let body = view.Rows |> Array.last

                    Expect.equal
                        body.text
                        "▎ body"
                        "physical quote markers become a synthetic rail without reintroducing '> '"

                    let copied =
                        select view (position "quoted" body.sourceStart) (position "quoted" body.sourceEnd)

                    Expect.equal copied.SelectedText "body" "quote rail stays out of copied source"
                testCase "joined glyph slices preserve nonzero leaf offsets"
                <| fun _ ->
                    let glyph text start : TranscriptGlyph =
                        { text = text
                          copyText = text
                          width = 1
                          sourceStart = start
                          sourceEnd = start + text.Length
                          emphasis = InlineStyle.None
                          token = Plain
                          link = "" }

                    let values = [| glyph "a" 10; glyph "b" 11; glyph "c" 12; glyph "d" 13 |]
                    let mutable column = 0

                    let metrics =
                        values
                        |> Array.map (fun value ->
                            column <- column + value.width

                            { sourceStart = value.sourceStart
                              sourceEnd = value.sourceEnd
                              width = value.width
                              columnAndSpace = column <<< 1 })

                    let slice =
                        TranscriptSlice(
                            metrics,
                            1,
                            2,
                            fun () -> TranscriptGlyphView(values.Length, fun index -> values[index])
                        )

                    let row = TranscriptRow("stream", Message, slice, 0, false, true, Code, 11, 13)
                    let joined = row.AppendCode("xy", 15)

                    Expect.equal joined.text "bcxy" "the slice begins at the requested source glyph"

                    Expect.equal
                        (joined.cells |> List.map (fun cell -> cell.sourceStart, cell.sourceEnd))
                        [ 11, 12; 12, 13; 13, 14; 14, 15 ]
                        "joined source metrics keep absolute offsets"

                    Expect.equal (joined.ColumnAtSource 14 |> fst) 3 "cached subtree columns support indexed lookup"
                testCase "new reference definition reparses earlier link text"
                <| fun _ ->
                    let initial = "See [site][id].\n\npending"

                    let mutable view =
                        state
                            80
                            8
                            [ { entry "stream" initial with
                                  complete = false } ]

                    let prior = view.Rows[0]

                    view <-
                        view.SetEntries
                            [ { entry "stream" (initial + "\n\n[id]: https://example.org") with
                                  complete = false } ]

                    Expect.isFalse (obj.ReferenceEquals(prior, view.Rows[0])) "new reference invalidates prior layout"
                    Expect.equal view.Rows[0].text "See site." "new definition resolves prior reference"
                testCase "container-like prefix disables incremental row reuse"
                <| fun _ ->
                    let initial = "- first\n\n  second"

                    let mutable view =
                        state
                            80
                            8
                            [ { entry "stream" initial with
                                  complete = false } ]

                    let prior = view.Rows[0]

                    view <-
                        view.SetEntries
                            [ { entry "stream" (initial + " more") with
                                  complete = false } ]

                    Expect.isFalse (obj.ReferenceEquals(prior, view.Rows[0])) "list may continue across a blank line"
                testCase "source change clears a touching selection"
                <| fun _ ->
                    let mutable view = state 20 5 [ entry "a" "abc" ]
                    view <- select view { entryId = "a"; offset = 1 } { entryId = "a"; offset = 3 }
                    view <- view.SetEntries [ entry "a" "axc" ]
                    Expect.isNone view.Selection "selection must not silently move onto changed text"
                testCase "changes to a selected interior entry clear the selection"
                <| fun _ ->
                    let original =
                        state 20 8 [ entry "a" "alpha"; entry "b" "middle"; entry "c" "omega" ]

                    let selected = select original (position "a" 1) (position "c" 2)
                    Expect.equal selected.SelectedText "lpha\n\nmiddle\n\nom" "selection covers the middle entry"

                    let changed =
                        selected.SetEntries [ entry "a" "alpha"; entry "b" "changed"; entry "c" "omega" ]

                    Expect.isNone changed.Selection "replaced selected text is retired"

                    let removed = selected.SetEntries [ entry "a" "alpha"; entry "c" "omega" ]
                    Expect.isNone removed.Selection "removed selected text is retired"

                    let fromStart = select original (position "a" 0) (position "c" 2)

                    let changedStart =
                        fromStart.SetEntries [ entry "a" "changed"; entry "b" "middle"; entry "c" "omega" ]

                    Expect.isNone changedStart.Selection "replaced text at the first source offset is retired"
                testCase "an unfinished empty heading does not hide earlier text on append"
                <| fun _ ->
                    let before =
                        state
                            80
                            6
                            [ { entry "stream" "intro\n\n#" with
                                  complete = false } ]

                    Expect.equal before.Rows[0].text "intro" "empty heading cannot hide earlier paragraph"

                    let after =
                        before.SetEntries
                            [ { entry "stream" "intro\n\n# hi" with
                                  complete = false } ]

                    Expect.equal (after.Rows |> Array.map _.text) [| "intro"; ""; "hi" |] "append retains the paragraph"
                testCase "table columns align and copy omits visual padding"
                <| fun _ ->
                    let markdown = "| Name | Value |\n| --- | --- |\n| A | longer |"
                    let mutable view = state 40 5 [ entry "table" markdown ]
                    let rows = view.Rows |> Array.map _.text
                    Expect.equal rows.Length 3 "header, divider, and body rows render"
                    Expect.equal view.Rows[1].style TableDivider "divider row renders below header"
                    Expect.equal (rows[0].IndexOf('│')) (rows[2].IndexOf('│')) "same column boundary"
                    Expect.equal (rows[1].IndexOf('┼')) (rows[0].IndexOf('│')) "divider junction aligns with separator"

                    view <- select view (position "table" 0) (position "table" markdown.Length)

                    Expect.equal
                        view.SelectedText
                        "Name\tValue\nA\tlonger"
                        "visual padding and borders do not enter copy"
                testCase "table AST keeps escaped and code pipes inside their cells"
                <| fun _ ->
                    let source = "| **A** | B |\n| --- | --- |\n| x\\|y | `a|b` |"
                    let mutable view = state 80 6 [ entry "table" source ]
                    Expect.equal view.Rows.Length 3 "header divider replaces raw delimiter syntax"
                    Expect.equal view.Rows[1].style TableDivider "divider separates header from body"
                    Expect.stringContains view.Rows[2].text "x|y │ a|b" "escaped and code pipes do not split cells"

                    Expect.isTrue
                        (view.Rows[0].cells
                         |> List.exists (fun cell -> cell.text = "A" && cell.emphasis.HasFlag InlineStyle.Strong))
                        "emphasis inside a cell uses the inline AST"

                    view <- select view (position "table" 0) (position "table" source.Length)

                    Expect.equal view.SelectedText "A\tB\nx|y\ta|b" "copy omits syntax and visual padding"
                testCase "empty table row remains visible and selectable"
                <| fun _ ->
                    let source = "| A | B |\n| --- | --- |\n| | |"
                    let mutable view = state 80 6 [ entry "table" source ]
                    Expect.equal view.Rows.Length 3 "empty row is retained after the divider"
                    Expect.stringContains view.Rows[2].text "│" "blank cells still have a divider"

                    view <- select view (position "table" 0) (position "table" source.Length)

                    Expect.equal view.SelectedText "A\tB\n\t" "empty row copies its cell boundary"
                testCase "code keeps indentation and permits horizontal movement"
                <| fun _ ->
                    let markdown = "```fsharp\n    let number = 42\n```"
                    let mutable view = state 8 5 [ entry "code" markdown ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "─ fsharp"; "    let number = 42" |]
                        "fence header renders above unwrapped code"

                    view <- view.MoveToStart()

                    for _ in 1..12 do
                        view <- view.MoveHorizontal(1, true)

                    Expect.isGreaterThan view.HorizontalOffset 0 "reader movement brings offscreen code into view"
                    Expect.equal view.SelectedText "    let numb" "scrolling does not change source selection"
                    view <- view.MoveToStart()
                    Expect.equal view.HorizontalOffset 0 "returning to the start restores the left edge"
                testCase "first Shift Right selects the first source character"
                <| fun _ ->
                    let mutable view = state 8 5 [ entry "text" "hello" ]
                    view <- view.MoveHorizontal(1, true)
                    Expect.equal view.SelectedText "h" "the first arrow press moves and extends selection"
                testCase "wide graphemes and table cells stay reachable after movement and resize"
                <| fun _ ->
                    for markdown in
                        [ "```text\n01234567界é👩‍💻tail\n```"
                          "| Name | Value |\n| --- | --- |\n| wide name | 0123456789界end |" ] do
                        let mutable view = state 8 5 [ entry "wide" markdown ]
                        view <- view.MoveToStart()

                        for _ in 1..45 do
                            view <- view.MoveHorizontal(1, false)

                            let reachable =
                                [ for y in 0 .. view.VisibleRows.Length - 1 do
                                      for x in 0..7 do
                                          yield view.HitTest(x, y) ]

                            Expect.contains reachable view.Cursor "the reading cursor stays within the viewport"

                        view <- view.MoveToEnd()
                        view <- view.Layout(4, 5)

                        let reachable =
                            [ for y in 0 .. view.VisibleRows.Length - 1 do
                                  for x in 0..3 do
                                      yield view.HitTest(x, y) ]

                        Expect.contains reachable view.Cursor "resize keeps the end cursor visible"
                        view <- view.Layout(100, 5)
                        Expect.equal view.HorizontalOffset 0 "a line that fits no longer hides its beginning"
                testCase "unfinished fence and terminal controls remain readable and inert"
                <| fun _ ->
                    let view =
                        state
                            40
                            5
                            [ { entry "stream" "```fsharp\nlet x = 1\u001b[31m" with
                                  complete = false } ]

                    Expect.equal view.Rows[0].text "```fsharp" "unclosed opener remains visible"
                    Expect.stringContains view.Rows[1].text "�[31m" "escape control is replaced"
                testCase "paging preserves a source anchored reading position"
                <| fun _ ->
                    let mutable view = state 8 1 [ entry "a" "first"; entry "b" "second" ]
                    view <- view.Scroll -1
                    Expect.equal view.VisibleRows[0].entryId "a" "browse earlier message"
                    view <- view.SetEntries [ entry "older" "before"; entry "a" "first"; entry "b" "second" ]
                    view <- view.Layout(8, 1)
                    Expect.equal view.VisibleRows[0].entryId "a" "prepended page does not jump the reader"
                testCase "short reasoning folds when complete and unfolds on expansion"
                <| fun _ ->
                    let item =
                        { entry "reason" "hidden" with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Reasoning"
                            expanded = false }

                    let mutable view = state 30 5 [ item ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "╶─ ▸ Reasoning" |]
                        "completed unexpanded reasoning folds to a single summary row"

                    Expect.equal (view.HitDisclosure(3, 0)) (Some "reason") "folded reasoning exposes disclosure"
                    view <- view.SetEntries [ { item with expanded = true } ]
                    view <- view.Layout(30, 5)

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "╶─ ▾ Reasoning"; "  ⋮ hidden" |]
                        "expansion reveals the trace body"

                    Expect.equal
                        (view.Rows[0].cells |> List.map _.sourceStart)
                        [ -1; -1; -1; -1; -1; 0; 1; 2; 3; 4; 5; 6; 7; 8 ]
                        "header text stays selectable after the decorative spine and disclosure"
                testCase "active tool and reasoning show a rolling four-row window and fold when complete"
                <| fun _ ->
                    for kind in [ Tool; Reasoning ] do
                        let label = if kind = Tool then "Read source" else "Reasoning"

                        let lines count =
                            [ 1..count ] |> List.map (sprintf "line%02d") |> String.concat "\n"

                        let active =
                            { entry "detail" (lines 4) with
                                kind = kind
                                summary = TranscriptSummary.plain label
                                state = Galatea.Protocol.ItemState.Streaming
                                complete = false
                                expanded = false }

                        let finalFourRow = if kind = Reasoning then "  ⋮ line04" else "    line04"
                        let rollingFinalRow = if kind = Reasoning then "  ⋮ line05" else "    line05"
                        let expandedFinalRow = if kind = Reasoning then "  ⋮ line21" else "    line21"

                        let inlineFour = state 80 25 [ active ]
                        Expect.equal inlineFour.Rows.Length 5 "four active body rows are shown in full"
                        Expect.equal inlineFour.Rows[0].text ("╶─ " + label) "short active header has no disclosure"
                        Expect.equal (inlineFour.HitDisclosure(0, 0)) None "inline active output has no disclosure"
                        Expect.equal inlineFour.Rows[4].text finalFourRow "fourth active row stays visible"

                        let rolling = state 80 25 [ { active with text = lines 5 } ]

                        Expect.equal
                            rolling.Rows.Length
                            6
                            "active output above four rows renders omission + four tail rows"

                        Expect.equal rolling.Rows[0].text ("╶─ ▸ " + label) "rolling window header has a disclosure"
                        Expect.equal rolling.Rows[1].style Omission "omission precedes the rolling tail window"

                        Expect.equal
                            rolling.Rows[1].text
                            ((if kind = Reasoning then "  ⋮ " else "  └ ") + "… 1 earlier line (expand)")
                            "omission reports the number of hidden earlier rows"

                        Expect.equal rolling.Rows[5].text rollingFinalRow "rolling window ends on the latest row"
                        Expect.equal (rolling.HitDisclosure(2, 0)) None "header spine inset is not disclosure"
                        Expect.equal (rolling.HitDisclosure(3, 0)) (Some "detail") "rolling output can expand"
                        Expect.equal (rolling.HitDisclosure(5, 0)) None "summary starts after the disclosure"

                        let simple = rolling.SetSimpleSymbols(true).Layout(80, 25)
                        Expect.equal simple.Rows[0].text ("-- [+] " + label) "simple disclosure keeps its inset"
                        Expect.equal (simple.HitDisclosure(2, 0)) None "simple inset is not disclosure"
                        Expect.equal (simple.HitDisclosure(6, 0)) (Some "detail") "full simple marker is clickable"
                        Expect.equal (simple.HitDisclosure(7, 0)) None "simple summary is not disclosure"

                        let folded =
                            state
                                80
                                25
                                [ { active with
                                      text = lines 21
                                      state = Galatea.Protocol.ItemState.Complete
                                      complete = true } ]

                        Expect.equal folded.Rows.Length 1 "completed unexpanded entry folds to one summary row"
                        Expect.equal folded.Rows[0].text ("╶─ ▸ " + label) "folded header retains disclosure"

                        let expanded =
                            state
                                80
                                25
                                [ { active with
                                      text = lines 21
                                      state = Galatea.Protocol.ItemState.Complete
                                      complete = true
                                      expanded = true } ]

                        Expect.equal expanded.Rows.Length 22 "expansion restores the whole body"
                        Expect.equal expanded.Rows[0].text ("╶─ ▾ " + label) "expanded header marks the state"
                        Expect.equal expanded.Rows[21].text expandedFinalRow "last source row is reachable"
                testCase "preview limit counts wrapped rows and retains source across stream append"
                <| fun _ ->
                    // One plain paragraph exercises cached suffix appends as it grows.
                    let lines count = String.replicate count "abcd"

                    let item =
                        { entry "tool" (lines 2) with
                            kind = Tool
                            summary = { parts = [ ActionPart, "Run" ] }
                            complete = false
                            expanded = false }

                    let inlineFour = state 6 25 [ item ]
                    Expect.equal inlineFour.Rows.Length 5 "two four-column chunks wrap to four inset rows"
                    Expect.equal (inlineFour.HitDisclosure(0, 0)) None "wrapped output fitting limit stays inline"

                    let preview = inlineFour.SetEntries [ { item with text = lines 3 } ]
                    Expect.equal preview.Rows.Length 6 "crossing four wrapped rows switches to rolling tail window"
                    Expect.equal preview.Rows[1].style Omission "streaming output indicates omitted earlier rows"
                    Expect.equal preview.Rows[1].text "  └ …" "narrow omission remains recognizable"
                    Expect.equal preview.Rows[5].text "    cd" "latest wrapped tail row remains visible"

                    let describe (view: TranscriptState) =
                        view.Rows
                        |> Array.map (fun row -> row.text, row.style, row.sourceStart, row.sourceEnd)

                    Expect.equal
                        (describe preview)
                        (describe (state 6 25 [ { item with text = lines 3 } ]))
                        "crossing the preview boundary matches a fresh layout"

                    let appended = preview.SetEntries [ { item with text = lines 4 } ]
                    Expect.equal appended.Rows.Length 6 "rolling window stays bounded across appends"
                    Expect.equal appended.Rows[1].style Omission "append still marks hidden earlier output"
                    Expect.equal appended.Rows[5].text "    cd" "append keeps the newest tail row visible"

                    Expect.equal
                        (describe appended)
                        (describe (state 6 25 [ { item with text = lines 4 } ]))
                        "later streamed appends match a fresh layout"

                    let expanded =
                        appended.SetEntries
                            [ { item with
                                  text = lines 4
                                  expanded = true } ]

                    Expect.equal expanded.Rows[8].text "    cd" "manual expansion reaches the full wrapped body"

                    let collapsed =
                        expanded.SetEntries
                            [ { item with
                                  text = lines 4
                                  expanded = false } ]

                    Expect.equal collapsed.Rows[1].style Omission "collapsing returns to the rolling window"
                testCase "dragging right across a reasoning summary selects its own text"
                <| fun _ ->
                    let item =
                        { entry "reason" ([ 1..21 ] |> List.map (sprintf "line%d") |> String.concat "\n") with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Reasoning"
                            expanded = false }

                    let view = (state 90 5 [ item ]).MoveToStart()
                    Expect.equal (view.HitDisclosure(2, 0)) None "header spine inset is not the disclosure"
                    Expect.equal (view.HitDisclosure(3, 0)) (Some "reason") "disclosure has its own hit target"
                    Expect.equal (view.HitTest(3, 0)) None "disclosure is not text"

                    Expect.equal
                        (view.HitTestAfter(5, 0))
                        (Some(TranscriptPosition.Summary(position "reason" 1)))
                        "rightward drag moves within the summary"
                testCase "summary selection is independent of a changed body"
                <| fun _ ->
                    let item =
                        { entry "tool" "hidden body" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                            expanded = false }

                    let view = state 40 5 [ item ]

                    let summary offset =
                        TranscriptPosition.Summary(position "tool" offset)

                    let selected = view.BeginSelectionAt(summary 0).ExtendSelectionAt(summary 4)
                    Expect.equal selected.SelectedText "Read" "summary has its own copy range"
                    Expect.equal selected.SelectedMarkdown "Read" "summary copy does not read hidden source"

                    Expect.isNone
                        (selected.SetEntries
                            [ { item with
                                  summary = TranscriptSummary.plain "Search source" } ])
                            .Selection
                        "changed selected summary clears"

                    let expanded = { item with expanded = true }

                    let body =
                        state 40 5 [ expanded ]
                        |> fun view -> view.BeginSelection(position "tool" 0).ExtendSelection(position "tool" 6)

                    let relabelled =
                        body.SetEntries
                            [ { expanded with
                                  summary = TranscriptSummary.plain "Search source" } ]

                    Expect.equal relabelled.SelectedText "hidden" "body selection survives an unrelated header change"
                testCase "fitted summary copies only visible glyphs and keeps its range on resize"
                <| fun _ ->
                    let label =
                        TranscriptPresentation.toolSummary
                            "open"
                            (hostSummary
                                "Read"
                                (Some "src/sandboxed/workspaces/security/private/A.fs")
                                (Some "outside permitted scope"))
                            Galatea.Protocol.ItemState.Refused

                    let item =
                        { entry "tool" "retained private result" with
                            kind = Tool
                            summary = label
                            state = Galatea.Protocol.ItemState.Refused
                            expanded = false }

                    let narrow = state 40 4 [ item ]
                    Expect.equal narrow.Rows.Length 2 "short tool output follows the summary"

                    let visible =
                        narrow.Rows[0].cells |> List.filter (fun cell -> cell.sourceStart >= 0)

                    let expected = visible |> List.map _.copyText |> String.concat ""

                    let selected =
                        narrow
                            .BeginSelectionAt(TranscriptPosition.Summary(position "tool" visible.Head.sourceStart))
                            .ExtendSelectionAt(
                                TranscriptPosition.Summary(position "tool" (List.last visible).sourceEnd)
                            )

                    Expect.equal selected.SelectedText expected "copy contains the fitted visible summary"
                    Expect.isFalse (selected.SelectedText.Contains "sandboxed") "clipped path stays outside selection"
                    let ranges = selected.SelectionRegionRanges
                    let wider = selected.Layout(80, 4)
                    Expect.equal wider.SelectedText expected "resize does not grow captured summary text"
                    Expect.equal wider.SelectionRegionRanges ranges "resize preserves captured source ranges"
                testCase "cross-item selection captures preview rows but excludes hidden output"
                <| fun _ ->
                    let lines prefix =
                        [ 1..21 ] |> List.map (sprintf "%s%02d" prefix) |> String.concat "\n"

                    let reason =
                        { entry "reason" (lines "reason") with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Reasoning"
                            state = Galatea.Protocol.ItemState.Streaming
                            complete = false
                            expanded = false }

                    let tool =
                        { entry "tool" (lines "result") with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                            state = Galatea.Protocol.ItemState.Streaming
                            complete = false
                            expanded = false }

                    let reply = entry "reply" "answer"
                    let view = state 40 50 [ reason; tool; reply ]

                    let selected =
                        view
                            .BeginSelectionAt(TranscriptPosition.Summary(position "reason" 0))
                            .ExtendSelectionAt(TranscriptPosition.Text(position "reply" 3))

                    let tailFour prefix =
                        [ 18..21 ] |> List.map (sprintf "%s%02d" prefix) |> String.concat "\n"

                    let expected =
                        "Reasoning\n\n"
                        + tailFour "reason"
                        + "\n\nRead source\n\n"
                        + tailFour "result"
                        + "\n\nans"

                    Expect.equal selected.SelectedText expected "copy contains only rendered rolling-window source"
                    Expect.equal selected.SelectedMarkdown expected "hidden earlier source stays outside Markdown copy"
                    Expect.isFalse (selected.SelectedText.Contains "reason01") "omitted earlier reasoning is excluded"
                    Expect.isFalse (selected.SelectedText.Contains "result01") "omitted earlier result is excluded"

                    let expanded =
                        selected.SetEntries [ { reason with expanded = true }; { tool with expanded = true }; reply ]

                    Expect.equal expanded.SelectedText expected "later expansion cannot add hidden source"
                testCase "user marker is first-line decoration and shell preview excludes omitted output"
                <| fun _ ->
                    let user =
                        { entry "user" "**literal**\nnext" with
                            kind = UserMessage }

                    let message = state 30 5 [ user ]

                    Expect.equal
                        (message.Rows |> Array.map _.text)
                        [| "▐ **literal**"; "▐ next" |]
                        "user source stays literal"

                    Expect.equal
                        (message.Rows |> Array.map _.style)
                        [| Prose; Prose |]
                        "user beam renders directly without blank padding rows"

                    Expect.all
                        [ yield! message.Rows[0].cells |> List.take 2
                          yield! message.Rows[1].cells |> List.take 2 ]
                        (fun cell -> cell.sourceStart = -1 && cell.sourceEnd = -1)
                        "beam has no source characters"

                    Expect.equal
                        (select message (position "user" 0) (position "user" user.text.Length)).SelectedText
                        user.text
                        "marker stays out of copy"

                    let wrapped = state 6 8 [ { user with text = "abcdefg\nnext" } ]

                    Expect.equal
                        (wrapped.Rows |> Array.map _.text)
                        [| "▐ abcd"; "▐ efg"; "▐ next" |]
                        "hard and soft continuations share the input beam"

                    Expect.equal
                        (wrapped.HitTest(0, 0))
                        (Some(TranscriptPosition.Text(position "user" 0)))
                        "clicking the left beam margin anchors to the start of the row"

                    Expect.all
                        (wrapped.Rows[0].cells |> List.take 2)
                        (fun cell -> cell.sourceStart = -1 && cell.sourceEnd = -1)
                        "beam cells remain synthetic decoration"

                    Expect.equal
                        (wrapped.HitTest(2, 1))
                        (Some(TranscriptPosition.Text(position "user" 4)))
                        "wrapped source keeps its offset"

                    let narrow = state 3 8 [ { user with text = "abcd" } ]

                    Expect.equal (narrow.Rows |> Array.map _.text) [| "abc"; "d" |] "narrow rows omit the beam"

                    Expect.equal
                        (select narrow (position "user" 0) (position "user" 4)).SelectedText
                        "abcd"
                        "narrow copying still reads only source"

                    let output = [ 1..12 ] |> List.map (sprintf "line%d") |> String.concat "\n"

                    let shell =
                        { entry "shell" output with
                            kind = Shell
                            summary = TranscriptSummary.plain "User shell · printf"
                            expanded = false }

                    let preview = state 80 12 [ shell ]
                    Expect.equal preview.Rows.Length 7 "header plus six preview rows"
                    Expect.equal preview.Rows[1].text "Output" "preview labels the output channel"
                    Expect.equal preview.Rows[2].text "line1" "completed preview begins with output head"
                    Expect.equal preview.Rows[4].style Omission "omission occupies one preview row"
                    Expect.equal preview.Rows[6].text "line12" "completed preview ends with output tail"

                    let copied = select preview (position "shell" 0) (position "shell" output.Length)
                    Expect.equal copied.SelectedText "line1\nline2\n\nline11\nline12" "hidden output is not copied"

                    let running =
                        { shell with
                            text = [ 1..8 ] |> List.map (fun _ -> "abcdefgh") |> String.concat "\n"
                            complete = false
                            state = Galatea.Protocol.ItemState.Running }

                    let narrow = state 6 12 [ running ]
                    let previewRows = narrow.Rows |> Array.filter (fun row -> row.style <> DetailHeader)
                    Expect.equal previewRows.Length 6 "narrow running preview stays within six body rows"
                    Expect.equal previewRows[0].text "Recent" "running preview labels the recent channel"
                    Expect.equal previewRows[5].text "gh" "running preview follows the latest wrapped output"
                    Expect.all previewRows (fun row -> row.DisplayWidth <= 6) "wrapped output fits viewport width"

                    let empty = state 40 5 [ { shell with text = "" } ]
                    Expect.equal empty.Rows.Length 1 "successful empty output keeps only the heading"
                testCase "synthetic spacing is a blank hit target"
                <| fun _ ->
                    let view =
                        state
                            30
                            8
                            [ { entry "first" "alpha" with
                                  summary = TranscriptSummary.plain "You" }
                              { entry "second" "omega" with
                                  summary = TranscriptSummary.plain "Assistant" } ]

                    Expect.equal view.Rows[2].text "" "two labelled messages have a spacer"
                    Expect.equal (view.HitTest(0, 2)) None "clicking the spacer reaches blank-click behavior"

                    Expect.equal
                        (view.HitTest(0, 3))
                        (Some(TranscriptPosition.Summary(position "second" 0)))
                        "the following real header remains hittable"
                testCase "expanding and collapsing details keeps the operated entry in view"
                <| fun _ ->
                    let output = [ 1..21 ] |> List.map (sprintf "line%02d") |> String.concat "\n"

                    let folded =
                        { entry "tool" output with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read · src/Auth.fs · 21 lines"
                            expanded = false }

                    let mutable view =
                        state 80 1 [ entry "before" "earlier"; folded; entry "after" "later" ]

                    view <- view.Reveal "tool"
                    Expect.equal view.VisibleRows[0].text "╶─ ▸ Read · src/Auth.fs · 21 lines" "revealed preview row"

                    view <-
                        view.SetEntries
                            [ entry "before" "earlier"
                              { folded with expanded = true }
                              entry "after" "later" ]

                    Expect.equal
                        view.VisibleRows[0].text
                        "╶─ ▾ Read · src/Auth.fs · 21 lines"
                        "expansion keeps header at its row"

                    view <- view.Scroll 1
                    Expect.equal view.VisibleRows[0].text "  └ line01" "reader can inspect source"
                    view <- view.SetEntries [ entry "before" "earlier"; folded; entry "after" "later" ]

                    Expect.equal
                        view.VisibleRows[0].text
                        "╶─ ▸ Read · src/Auth.fs · 21 lines"
                        "collapse keeps the folded entry header in view"

                    Expect.equal
                        (view.Rows |> Array.filter (fun row -> row.entryId = "tool" && row.text <> "")).Length
                        1
                        "collapsed completed detail folds back to a single spine row"
                testCase "bookmark restores source anchored reading and selection after resize"
                <| fun _ ->
                    let mutable view = state 4 2 [ entry "a" "abcdef"; entry "b" "tail" ]
                    view <- view.Scroll -1
                    view <- select view { entryId = "a"; offset = 1 } { entryId = "a"; offset = 3 }
                    let saved = view.Bookmark()
                    view <- view.Reveal "b"
                    Expect.equal view.FocusedEntryId (Some "b") "temporary search jump"
                    view <- view.ClearSelection()
                    view <- view.SetEntries [ entry "older" "before"; entry "a" "abcdef"; entry "b" "tail" ]
                    view <- view.Layout(3, 2)
                    view <- view.RestoreBookmark saved
                    Expect.equal view.VisibleRows[0].entryId "a" "reader returns to same source entry"
                    Expect.equal view.SelectedText "bc" "selection survives temporary jump"
                    Expect.isFalse view.Follow "reader remains in browse mode"
                testCase "bookmark does not restore a selection over replaced source"
                <| fun _ ->
                    let selected =
                        state 20 4 [ entry "a" "abc" ]
                        |> fun view -> select view (position "a" 0) (position "a" 3)

                    let saved = selected.Bookmark()
                    let changed = selected.SetEntries [ entry "a" "axc" ]
                    Expect.isNone changed.Selection "source replacement clears the live selection"
                    Expect.isNone (changed.RestoreBookmark(saved).Selection) "bookmark cannot reselect changed source"

                    let appended = selected.SetEntries [ entry "a" "abc more" ]
                    let restored = appended.ClearSelection().RestoreBookmark(saved)
                    Expect.equal restored.SelectedText "abc" "append beyond the selected range keeps the bookmark valid"
                testCase "bookmark restores frozen interior ranges after append"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "alpha"; entry "b" "**bold**"; entry "c" "omega" ]

                    let selected = select original (position "a" 1) (position "c" 2)
                    let saved = selected.Bookmark()

                    let appended =
                        selected.SetEntries [ entry "a" "alpha"; entry "b" "**bold** extra"; entry "c" "omega" ]

                    let restored = appended.ClearSelection().RestoreBookmark(saved)
                    Expect.equal restored.Selection selected.Selection "bookmark restores its endpoints"
                    Expect.equal restored.SelectedText "lpha\n\nbold\n\nom" "bookmark restores rendered content"
                    Expect.equal restored.SelectedMarkdown "lpha\n\n**bold**\n\nom" "bookmark restores source content"
                    Expect.equal restored.SelectionRanges["b"] (0, 8) "bookmark restores the old interior end"

                    let rewritten =
                        selected.SetEntries [ entry "a" "alpha"; entry "b" "changed"; entry "c" "omega" ]

                    Expect.isNone (rewritten.RestoreBookmark(saved).Selection) "rewrite invalidates the saved selection"

                    let removed = selected.SetEntries [ entry "a" "alpha"; entry "c" "omega" ]
                    Expect.isNone (removed.RestoreBookmark(saved).Selection) "removal invalidates the saved selection"
                testCase "following bookmark returns to the current latest row"
                <| fun _ ->
                    let mutable view = state 10 1 [ entry "a" "first" ]
                    let saved = view.Bookmark()
                    view <- view.SetEntries [ entry "a" "first"; entry "b" "new" ]
                    view <- view.MoveToStart()
                    view <- view.RestoreBookmark saved
                    Expect.equal view.VisibleRows[0].entryId "b" "follow mode includes appended row"
                    Expect.isTrue view.Follow "follow mode restored" ] ]
