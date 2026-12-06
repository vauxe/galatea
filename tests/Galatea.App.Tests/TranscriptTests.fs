module Galatea.App.TranscriptTests

open Expecto
open Galatea.Tui

let private entry id text =
    {
        id = id
        kind = Message
        summary = TranscriptSummary.plain ""
        text = text
        readFailed = false
        state = Galatea.Tui.ItemState.Complete
        complete = true
        expanded = true
    }

let private state width height entries =
    TranscriptState().SetEntries(entries).Layout(width, height)

let private position entryId offset = { entryId = entryId; offset = offset }

let private select (view: TranscriptState) first last =
    view.BeginSelection(first).ExtendSelection(last)

let private selectedBodyRanges (view: TranscriptState) =
    view.SelectionRegionRanges
    |> List.choose (fun ((id, region), range) ->
        if region = TranscriptRegion.Body then
            Some(id, range)
        else
            None)

let private selectedSource (view: TranscriptState) =
    selectedBodyRanges view
    |> List.map (fun (id, (start, finish)) -> view.Entry(id).Value.text.Substring(start, finish - start))
    |> String.concat "\n\n"

let private hostSummary action subject outcome : Galatea.Protocol.ToolSummary option =
    Some
        {
            action = action
            subject = subject
            outcome = outcome
        }

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "user and shell CRLF lines preserve source offsets without replacement glyphs"
                <| fun () ->
                    for kind in [ TranscriptKind.UserMessage; TranscriptKind.Shell ] do
                        let source =
                            { entry "crlf" "one\r\ntwo\r\n" with
                                kind = kind
                            }

                        let view = state 80 20 [ source ]

                        let rows =
                            view.VisibleRows
                            |> Array.filter (fun row -> row.entryId = source.id && row.style <> UserDivider)

                        Expect.equal rows[0].sourceEnd 3 "first content ends before CR"
                        Expect.equal rows[1].sourceStart 5 "second line keeps its original source offset"

                        for row in rows do
                            for cell in row.VisibleCells(0, 80) |> Seq.map snd do
                                Expect.isFalse (cell.text.Contains "�") "CR is never a replacement glyph"

                        let copied = select view (position source.id 5) (position source.id 8)
                        Expect.equal copied.SelectedText "two" "selection maps to exact original source"

                testCase "code copies strip only consistent increasing line-number gutters"
                <| fun () ->
                    for body, expected in
                        [
                            "    12\tlet x = 1\n    13\tlet y = 2", "let x = 1\nlet y = 2"
                            "    12\tlet x = 1", "let x = 1"
                            "12 │ let x = 1\n\n14 │ let y = 2", "let x = 1\n\nlet y = 2"
                            "12 | let x = 1\n13 | let y = 2", "let x = 1\nlet y = 2"
                            "1 | 2\n3 | 4", "1 | 2\n3 | 4"
                            "12 │ first\n14 │ second", "12 │ first\n14 │ second"
                            "42 | flags", "42 | flags"
                            "42 | flags\nlet x = 1", "42 | flags\nlet x = 1"
                            "12 | first\n12 | second", "12 | first\n12 | second"
                            "13 | first\n12 | second", "13 | first\n12 | second"
                            "12\tfirst\n13 │ second", "12\tfirst\n13 │ second"
                            "12 │ first\n13 | second", "12 │ first\n13 | second"
                            "12\tfirst\nplain", "12\tfirst\nplain"
                            "99999999999999999999 | first", "99999999999999999999 | first"
                        ] do
                        let text = "```fs\n" + body + "\n```"
                        let start = text.IndexOf('\n') + 1
                        let view = state 80 20 [ entry "code" text ]

                        let selected =
                            select view (position "code" start) (position "code" (start + body.Length))

                        Expect.equal
                            selected.SelectedText
                            expected
                            "selection preserves source unless the block has a gutter"

                        Expect.equal
                            selected.CodeBlockAtCursor
                            (Some expected)
                            "copy-code follows the same block contract"

                testCase "double click selects Unicode words at whole grapheme boundaries"
                <| fun () ->
                    for word in [ "cafe\u0301"; "𠀀𠀁" ] do
                        let source = "(" + word + ")"

                        let view =
                            state
                                80
                                20
                                [
                                    { entry "word" source with
                                        kind = TranscriptKind.UserMessage
                                    }
                                ]

                        for offset in 1 .. word.Length do
                            let selected = view.SelectWordAt(TranscriptPosition.Text(position "word" offset))

                            Expect.equal
                                selected.SelectedText
                                word
                                "letters, surrogate pairs and combining marks stay together"

                            Expect.equal
                                (selectedBodyRanges selected)
                                [ "word", (1, word.Length + 1) ]
                                "whole grapheme endpoints"

                testCase "summary punctuation stays inside its semantic part"
                <| fun () ->
                    let summary =
                        TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some "printf 'a · b'") (Some "failed · retry later"))
                            Galatea.Tui.ItemState.Failed

                    Expect.equal
                        summary.parts
                        [
                            StatusPart, "failed"
                            ActionPart, "Run"
                            SubjectPart, "printf 'a · b'"
                            OutcomePart, "failed · retry later"
                        ]
                        "display punctuation cannot create fields"

                    let item =
                        { entry "tool" "output" with
                            kind = Tool
                            summary = summary
                            state = Galatea.Tui.ItemState.Failed
                        }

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
                testCase "wide code reflows while preserving a reading snapshot"
                <| fun _ ->
                    let fence = "```text\n"
                    let code id text = entry id (fence + text + "```")
                    let body = String.replicate 6 (String.replicate 2000 "x" + "\n")
                    let content = "界é👩‍💻\n" + body
                    let oldEntry = code "old" content
                    let old = state 8 1 [ oldEntry ] |> fun view -> view.Scroll(-100).Scroll(1)

                    let selected =
                        select old (position "old" fence.Length) (position "old" (fence.Length + content.Length))

                    let describe (row: TranscriptRow) =
                        row.text,
                        row.sourceStart,
                        row.sourceEnd,
                        row.DisplayWidth,
                        (row.cells |> Array.map (fun cell -> cell.text, cell.sourceStart, cell.sourceEnd))

                    let originalRows = selected.Rows |> Array.map describe
                    let originalCopy = selected.SelectedText
                    let originalVisible = selected.VisibleRows[0].text

                    let resized = selected.Layout(4, 1)
                    let fresh = state 4 1 [ oldEntry ]

                    Expect.equal
                        (resized.Rows |> Array.map describe)
                        (fresh.Rows |> Array.map describe)
                        "reflow equals a fresh parse"

                    Expect.equal resized.SelectedText originalCopy "reflow preserves selected source"
                    Expect.equal resized.VisibleRows[0].text originalVisible "resize keeps the reading anchor"

                    let changed = selected.SetEntries [ code "old" "replacement\n" ]

                    Expect.equal
                        (selected.Rows |> Array.map describe)
                        originalRows
                        "new revisions cannot mutate the old snapshot"

                    Expect.equal changed.Rows[1].text "replacement" "new revision shows its own source"

                testCase "horizontal movement visits adjacent source glyphs across Unicode and Markdown decoration"
                <| fun _ ->
                    let source =
                        (state
                            8
                            1
                            [
                                { entry "input" "a👩‍💻b" with
                                    kind = UserMessage
                                }
                            ])
                            .MoveToStart()

                    let first = source.MoveHorizontal(1, true)

                    Expect.equal
                        first.Cursor
                        (Some(TranscriptPosition.Text(position "input" 1)))
                        "first key reaches emoji"

                    Expect.equal first.SelectedText "a" "first key selects one glyph"
                    let second = first.MoveHorizontal(1, true)

                    Expect.equal
                        second.Cursor
                        (Some(TranscriptPosition.Text(position "input" 6)))
                        "second key crosses joined emoji"

                    Expect.equal second.SelectedText "a👩‍💻" "emoji is selected whole"
                    let third = second.MoveHorizontal(1, true)
                    Expect.equal third.SelectedText "a👩‍💻b" "last glyph is reachable"
                    Expect.equal (third.MoveHorizontal(-1, true)).SelectedText "a👩‍💻" "left moves one glyph back"

                    let tool =
                        { entry "tool" "**a**b" with
                            kind = Tool
                            summary = { parts = [ ActionPart, "Run" ] }
                        }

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

                testCase "wide rows clip to visible complete graphemes"
                <| fun _ ->
                    let fence = "```text\n"
                    let prefix = String.replicate 262144 "x"
                    let firstVisible = fence.Length + prefix.Length
                    let view = state 80 2 [ entry "wide" (fence + prefix + "界é👩‍💻tail\n```") ]
                    let row = view.Rows[1]
                    let visible = row.VisibleCells(prefix.Length, 5) |> Seq.toList

                    Expect.equal
                        (visible |> List.map (fun (x, cell) -> x, cell.text))
                        [ 0, "界"; 2, "é"; 3, "👩‍💻" ]
                        "visible columns retain whole graphemes"

                    Expect.equal
                        (visible |> List.map (fun (_, cell) -> cell.sourceStart))
                        [ firstVisible; firstVisible + 1; firstVisible + 3 ]
                        "source offsets remain exact"

                    Expect.equal
                        (row.VisibleCells(prefix.Length + 1, 3)
                         |> Seq.map (fun (x, cell) -> x, cell.text)
                         |> Seq.toList)
                        [ 1, "é" ]
                        "skip graphemes clipped at either viewport edge"

                testCase "source bursts defer layout until a frame needs it"
                <| fun _ ->
                    let prefix = String.replicate 10000 "| cell | other |\n"

                    let updates =
                        [
                            for index = 1 to 20 do
                                { entry "stream" ("| A | B |\n| --- | --- |\n" + prefix + string index) with
                                    complete = false
                                }
                        ]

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
                testCase "completed entries reuse their layout as another entry streams"
                <| fun _ ->
                    let history =
                        [
                            { entry "prompt" "Run the check" with
                                kind = UserMessage
                            }
                            { entry "check" "done" with
                                kind = Tool
                                summary = TranscriptSummary.plain "Check"
                            }
                            { entry "reply" "Done" with
                                kind = AssistantMessage
                            }
                        ]

                    let streamed =
                        { entry "stream" "first" with
                            complete = false
                        }

                    let original = state 40 10 (history @ [ streamed ])

                    let updated =
                        original.SetEntries(history @ [ { streamed with text = "first second" } ])

                    for item in history do
                        let content (view: TranscriptState) =
                            view.Rows |> Array.filter (fun row -> row.entryId = item.id && not row.IsEmpty)

                        let before = content original
                        let after = content updated
                        Expect.isNonEmpty before "history includes the entry"
                        Expect.equal after.Length before.Length "history keeps the same row count"

                        Array.iter2
                            (fun a b -> Expect.isTrue (obj.ReferenceEquals(a, b)) "completed rows are reused")
                            before
                            after

                    Expect.equal (updated.Rows |> Array.last).text "first second" "stream displays the latest source"

                    let adjacent =
                        { entry "next-check" "pending" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Another check"
                        }

                    let withAdjacent =
                        updated.SetEntries [ history[0]; history[1]; adjacent; history[2]; streamed ]

                    let toolHeader =
                        withAdjacent.Rows
                        |> Array.find (fun row -> row.entryId = "check" && row.style = DetailHeader)

                    Expect.stringStarts toolHeader.text "▾ Check" "a new neighbor leaves the title independent"

                    let previous =
                        updated.Rows
                        |> Array.find (fun row -> row.entryId = "check" && row.style = DetailHeader)

                    Expect.isTrue (obj.ReferenceEquals(previous, toolHeader)) "adding a neighbor reuses the header"


                testCase "streaming the last entry matches fresh rows, selection and scroll anchors at every frame"
                <| fun () ->
                    let random = System.Random 4601

                    let history =
                        [
                            { entry "question" "Which line changed?\nPlease show me." with
                                kind = UserMessage
                            }
                            { entry "output" "one\ntwo\nthree\nfour\nfive" with
                                kind = Tool
                                summary = TranscriptSummary.plain "Read file"
                                expanded = false
                            }
                            entry "answer" "Earlier **answer**.\n\nSecond paragraph."
                        ]

                    let source = "Start here.\n\n```fs\nlet x = 42\n// 中文\n```\n\nLast **paragraph** 👩‍💻."

                    let describe (row: TranscriptRow) =
                        row.entryId,
                        row.kind,
                        row.text,
                        row.style,
                        row.cells,
                        row.sourceStart,
                        row.sourceEnd,
                        row.hardBreakAfter,
                        row.horizontal,
                        row.TableSubRow

                    for kind in [ AssistantMessage; Reasoning; Shell ] do
                        let width, height = random.Next(8, 22), random.Next(2, 6)

                        let mutable tail =
                            { entry "tail" "Start" with
                                kind = kind
                                state = ItemState.Streaming
                                complete = false
                            }

                        let mutable view = state width height (history @ [ tail ])
                        view <- select view (position "tail" 0) (position "tail" 5)

                        view <-
                            match kind with
                            | Reasoning -> view.JumpToLatest()
                            | Shell -> view.ScrollToEntry "tail"
                            | _ -> view.ScrollToEntry "answer"

                        let mutable full = view

                        while tail.text.Length < source.Length do
                            let cut = min source.Length (tail.text.Length + random.Next(1, 5))

                            let length =
                                if System.Char.IsHighSurrogate(source[cut - 1]) then
                                    cut + 1
                                else
                                    cut

                            tail <-
                                { tail with
                                    text = source.Substring(0, length)
                                    expanded = random.Next(2) = 0
                                }

                            let entries = history @ [ tail ]
                            let previous = view.Rows
                            view <- view.SetEntries entries
                            // An unpresented prefix edit forces full layout while preserving the reader's anchor.
                            let changedPrefix = { history.Head with expanded = false } :: entries.Tail
                            full <- full.SetEntries(changedPrefix).SetEntries(entries)
                            let actual, expected = view.Rows, (state width height entries).Rows

                            Expect.equal actual.Length expected.Length "total height"

                            Array.iter2
                                (fun a b -> Expect.equal (describe a) (describe b) "rendered row")
                                actual
                                expected

                            for i in 0 .. actual.Length - 1 do
                                if actual[i].entryId <> tail.id then
                                    Expect.isTrue
                                        (obj.ReferenceEquals(actual[i], previous[i]))
                                        "prefix including spacers is retained"

                            Expect.equal (view.ScrollState()) (full.ScrollState()) "viewport row and source anchor"
                            Expect.equal view.Cursor full.Cursor "cursor source offset"
                            Expect.equal view.SelectionRegionRanges full.SelectionRegionRanges "selection offsets"
                            Expect.equal view.SelectedText full.SelectedText "frozen selection"

                        let reordered = List.rev history
                        let changed = view.SetEntries(reordered @ [ tail ])
                        let final = reordered @ [ { tail with complete = true } ]
                        let coalesced = changed.SetEntries final

                        Expect.equal
                            (coalesced.Rows |> Array.map describe)
                            ((state width height final).Rows |> Array.map describe)
                            "unpresented history changes invalidate the retained prefix"

                        let resized = view.Layout(width + 1, height)

                        Expect.equal
                            (resized.Rows |> Array.map describe)
                            ((state (width + 1) height view.Entries).Rows |> Array.map describe)
                            "width changes invalidate the retained prefix"

                testCase "table prefix survives appended links while source mapping matches a fresh parse"
                <| fun _ ->
                    let prefix =
                        "| A | B |\n| --- | --- |\n" + String.replicate 200 "| 中文 é | 👩‍💻 |\n" + "\n"

                    let initial =
                        { entry "stream" (prefix + "[site](https://example.org") with
                            complete = false
                        }

                    let first = state 20 5 [ initial ]
                    let mutable incremental = first

                    for suffix in
                        [
                            ")"
                            ")\n\n[reference][id]"
                            ")\n\n[reference][id]\n\n[id]: https://example.com"
                        ] do
                        let next =
                            { initial with
                                text = initial.text + suffix
                            }

                        incremental <- incremental.SetEntries [ next ]
                        let fresh = state 20 5 [ next ]

                        let describe (row: TranscriptRow) =
                            row.text, row.sourceStart, row.sourceEnd, row.cells

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            "incremental and whole-document rendering agree"

                    let resized = incremental.Layout(7, 5)
                    let expected = state 7 5 incremental.Entries

                    Expect.equal
                        (resized.Rows |> Array.map _.text)
                        (expected.Rows |> Array.map _.text)
                        "resize lays out the latest revision at the new width"
                testCase "growing table link and fence tails match final full rendering and source copy"
                <| fun _ ->
                    let chunks =
                        [
                            "| Name | Link |\n| --- | --- |\n| short | [si"
                            "te][ref] |\n| longer name | [other](https://exam"
                            "ple.org) |\n\n[ref]: https://example.com\n\n```text\nfirst"
                            "\nsecond\n```\n"
                        ]

                    let mutable source = ""

                    let mutable view =
                        state
                            16
                            8
                            [
                                { entry "stream" "" with
                                    complete = false
                                }
                            ]

                    for chunk in chunks do
                        source <- source + chunk

                        view <-
                            view.SetEntries
                                [
                                    { entry "stream" source with
                                        complete = false
                                    }
                                ]

                        ignore view.Rows

                    view <- view.SetEntries [ entry "stream" source ]
                    let fresh = state 16 8 [ entry "stream" source ]

                    let describe (row: TranscriptRow) =
                        row.text,
                        row.style,
                        row.sourceStart,
                        row.sourceEnd,
                        (row.cells |> Array.map (fun cell -> cell.sourceStart, cell.sourceEnd, cell.link))

                    Expect.equal
                        (view.Rows |> Array.map describe)
                        (fresh.Rows |> Array.map describe)
                        "final geometry and source mapping agree"

                    let copied = select view (position "stream" 0) (position "stream" source.Length)

                    let copiedFresh =
                        select fresh (position "stream" 0) (position "stream" source.Length)

                    Expect.equal copied.SelectedText copiedFresh.SelectedText "display copy matches final full parse"
                    Expect.equal (selectedSource copied) source "retained Markdown copy keeps exact source"
                testCase "streamed Markdown agrees with fresh parsing across block and reference boundaries"
                <| fun _ ->
                    let samples =
                        [
                            "```text\nclosed\n```\n", "next paragraph"
                            "Intro\n\n```text\nclosed\n```\n\nrest", " more"
                            "Intro\n\n[known][id] [later][new]\n\n[id]: /old\n\nend", "\n\n[new]: /new"
                            "Intro\n\n<script>\n\n", "let x=1\n</script>\n\nafter"
                            "Intro\n\n  indented text", "\ncontinued"
                            "Intro\n\n- first\n\n", "  continuation\n- second"
                            "Intro\n\n[id]: /old", " \"title\"\n\n[id]"
                            "Intro\n\nunresolved [x]\n\nlast", "\n\n[x]: /url"
                        ]

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.hardBreakAfter, row.style, row.cells

                    for before, suffix in samples do
                        let initial =
                            { entry "stream" before with
                                complete = false
                            }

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
                                text = changed.text + "\n\nfinal"
                            }

                        Expect.equal
                            ((incremental.SetEntries [ again ]).Rows |> Array.map describe)
                            ((state 20 5 [ again ]).Rows |> Array.map describe)
                            "later appends still agree with a fresh render"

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

                    let defer (reader: TranscriptState) text =
                        let item = entry "a" text

                        reader.SetEntriesDeferred(
                            lazy [ item ],
                            lookup = fun id -> if id = item.id then Some item else None
                        )

                    let replaced = defer selected "replacement"
                    let restored = defer replaced "original"
                    Expect.isNone restored.Selection "a transient rewrite invalidates captured source immediately"
                testCase "reading and replacement leave earlier transcript snapshots unchanged"
                <| fun _ ->
                    let original = state 20 4 [ entry "a" "first"; entry "b" "second" ]
                    let expectedRows = original.Rows |> Array.map _.text
                    let changed = original.SetEntries [ entry "a" "replacement"; entry "b" "second" ]
                    Expect.equal changed.Rows[0].text "replacement" "the replacement has its own rows"
                    Expect.equal (original.Rows |> Array.map _.text) expectedRows "the original keeps its rows"

                    let selected =
                        select original { entryId = "a"; offset = 1 } { entryId = "a"; offset = 3 }

                    Expect.isNone original.Selection "selection returns a new snapshot"
                    Expect.equal selected.SelectedText "ir" "replacement has the new selection"

                    let resized = selected.Layout(3, 4)
                    Expect.equal (selected.Rows |> Array.map _.text) expectedRows "layout does not change its input"
                    Expect.equal resized.SelectedText "ir" "layout preserves the new selection"
                testCase "relayout changes decoration without changing source selection"
                <| fun _ ->
                    let item =
                        { entry
                              "tool"
                              ("| A | B |\n| --- | --- |\n| left | right |\n\n"
                               + ([ 1..21 ] |> List.map (sprintf "line%02d") |> String.concat "\n")) with
                            kind = Tool
                            summary =
                                {
                                    parts = [ ActionPart, "LongCommand"; SubjectPart, "status" ]
                                }
                            expanded = true
                        }

                    let original = state 24 8 [ item ]
                    let cursor = TranscriptPosition.Text(position "tool" 3)

                    let selected =
                        original.BeginSelection(position "tool" 0).ExtendSelection(position "tool" item.text.Length)
                        |> fun view -> view.SetCursor cursor

                    Expect.stringStarts original.Rows[0].text "▾ " "the header uses its inset disclosure marker"

                    let narrow = selected.Layout(10, 8)

                    Expect.equal
                        narrow.SelectedText
                        selected.SelectedText
                        "relayout preserves the selection's copy text"

                    Expect.equal narrow.Cursor (Some cursor) "relayout keeps the source cursor"

                    Expect.isTrue
                        (narrow.Rows[0].cells |> Array.sumBy _.width <= 10)
                        "header geometry uses the actual replacement width"

                    let tight = narrow.Layout(8, 8)
                    Expect.isTrue (tight.Rows[0].DisplayWidth <= 8) "the inset header remains bounded at eight columns"

                    let restored = tight.Layout(24, 8)
                    Expect.stringStarts restored.Rows[0].text "▾ " "the wide header is restored"

                    Expect.equal
                        restored.SelectedText
                        selected.SelectedText
                        "selection also survives restoring the width"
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
                testCase "tabs copy as source characters from user input and fenced code"
                <| fun _ ->
                    let input =
                        state
                            12
                            4
                            [
                                { entry "input" "\tX" with
                                    kind = UserMessage
                                }
                            ]

                    let selectedInput = select input (position "input" 0) (position "input" 2)
                    Expect.equal selectedInput.Rows[1].text "▐     X" "input tab remains expanded on screen"
                    Expect.equal selectedInput.SelectedText "\tX" "input copy retains the source tab once"

                    let code = state 12 4 [ entry "code" "```text\n\tX\n```" ]
                    let selectedCode = select code (position "code" 8) (position "code" 10)
                    Expect.equal selectedCode.Rows[0].text "─ text" "fenced header renders its language tag"
                    Expect.equal selectedCode.Rows[1].text "    X" "fenced tab remains expanded on screen"
                    Expect.equal selectedCode.SelectedText "\tX" "fenced copy retains the source tab once"
                testCase "tool outcome badges preserve failures and uncertainty states"
                <| fun _ ->
                    let states =
                        [
                            Galatea.Tui.ItemState.Failed, "failed"
                            Galatea.Tui.ItemState.Unknown, "unknown"
                            Galatea.Tui.ItemState.Refused, "refused"
                        ]

                    for state, value in states do
                        let policy = TranscriptPresentation.statePolicy state

                        Expect.equal policy.badge (Some value) (value + " stays visible")
                        Expect.isTrue policy.needsAttention (value + " needs attention")

                    Expect.equal
                        (TranscriptPresentation.label "open · access denied" Galatea.Tui.ItemState.Refused).text
                        "open · access denied · refused"
                        "refused state is shown beside tool detail"

                testCase "local delivery labels do not duplicate their status"
                <| fun _ ->
                    Expect.equal
                        (TranscriptPresentation.label "You · sending" Galatea.Tui.ItemState.Sending).text
                        "You · sending"
                        "one sending indicator"

                    Expect.equal
                        (TranscriptPresentation.label "User shell · sharing" Galatea.Tui.ItemState.Sharing).text
                        "User shell · sharing"
                        "one sharing indicator"

                    Expect.isTrue
                        (TranscriptPresentation.statePolicy Galatea.Tui.ItemState.Sending).active
                        "admission remains provisional"

                    Expect.isTrue
                        (TranscriptPresentation.statePolicy Galatea.Tui.ItemState.Streaming).active
                        "streaming remains active"

                    Expect.equal
                        (TranscriptPresentation.label "Reasoning" Galatea.Tui.ItemState.Streaming).text
                        "Reasoning"
                        "growing output needs no streaming badge"

                    Expect.isNone
                        (TranscriptPresentation.summaryBadge Galatea.Tui.ItemState.Streaming)
                        "tool summaries also omit the internal streaming status"
                testCase "tool headers render the host summary or fall back to the tool name"
                <| fun _ ->
                    Expect.equal
                        (TranscriptPresentation.toolSummary
                            "open"
                            (hostSummary "Read" (Some "src/Auth.fs") None)
                            Galatea.Tui.ItemState.Returned)
                            .text
                        "Read · src/Auth.fs"
                        "action and subject only"

                    Expect.equal
                        (TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some "make test") (Some "exit 1"))
                            Galatea.Tui.ItemState.Failed)
                            .parts
                        [
                            StatusPart, "failed"
                            ActionPart, "Run"
                            SubjectPart, "make test"
                            OutcomePart, "exit 1"
                        ]
                        "parts keep their semantic roles"

                    Expect.equal
                        (TranscriptPresentation.toolSummary "mcp__lookup" None Galatea.Tui.ItemState.Returned).text
                        "mcp__lookup"
                        "without a summary the tool name is the action"

                    let long = String.replicate 200 "abcdefghij"

                    let parts =
                        (TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" (Some long) (Some long))
                            Galatea.Tui.ItemState.Returned)
                            .parts

                    let length role =
                        parts |> List.find (fun (part, _) -> part = role) |> snd |> String.length

                    Expect.equal (length SubjectPart) 72 "the subject is excerpted to 72 characters"
                    Expect.equal (length OutcomePart) 100 "the outcome is excerpted to 100 characters"
                testCase "a call waiting for approval says so in place of its run state at narrow widths"
                <| fun _ ->
                    let summary = hostSummary "Run on host" (Some "pwd") None

                    for awaiting, badge in [ true, "Awaiting approval"; false, "Run on host" ] do
                        let summary =
                            TranscriptPresentation.toolSummary "shell" summary Galatea.Tui.ItemState.Running
                            |> TranscriptPresentation.withApproval awaiting

                        if awaiting then
                            Expect.equal (List.head summary.parts) (StatusPart, badge) "the wait leads"
                        else
                            Expect.isFalse
                                (summary.parts |> List.exists (fun (_, text) -> text = "Awaiting approval"))
                                "a call that does not wait says nothing about approval"

                        for width in [ 40; 80; 120 ] do
                            let item =
                                { entry "host" "Review details" with
                                    kind = Tool
                                    summary = summary
                                    state = Galatea.Tui.ItemState.Running
                                    expanded = false
                                }

                            let view = state width 4 [ item ]
                            Expect.stringContains view.Rows[0].text badge "status survives resizing"
                testCase "tool headers keep failure and uncertainty visible with inline output"
                <| fun _ ->
                    let failed =
                        TranscriptPresentation.toolSummary
                            "open"
                            (hostSummary "Read" (Some "secret.txt") (Some "outside permitted scope"))
                            Galatea.Tui.ItemState.Refused

                    let unknown =
                        TranscriptPresentation.toolSummary
                            "shell"
                            (hostSummary "Run" None (Some "first line\nsecond line"))
                            Galatea.Tui.ItemState.Unknown

                    Expect.equal
                        failed.text
                        "refused · Read · secret.txt · outside permitted scope"
                        "failure state leads the summary"

                    Expect.equal unknown.text "unknown · Run · first line second line" "unknown state leads the summary"

                    let item =
                        { entry "tool" "full retained output" with
                            kind = Tool
                            summary = failed
                            state = Galatea.Tui.ItemState.Refused
                            expanded = false
                        }

                    let view = state 100 2 [ item ]
                    Expect.equal view.Rows[0].text ("▸ " + failed.text) "header retains the failure"
                    Expect.equal view.Rows[1].text "┆ full retained output" "short result is visible"

                    Expect.equal
                        (view.HitDisclosure(99, 0))
                        (Some "tool")
                        "short output retains the full title hit area"
                testCase "tool summaries keep state and useful fields visible at narrow widths"
                <| fun _ ->
                    let path = "src/sandboxed/workspaces/security/private/A.fs"

                    let cases =
                        [
                            Galatea.Tui.ItemState.Refused,
                            Some "outside permitted scope",
                            None,
                            "outside",
                            "outside permitted scope"
                            Galatea.Tui.ItemState.Unknown,
                            None,
                            Some "response uncertain",
                            "respons",
                            "response uncertain"
                        ]

                    for width in [ 40; 80 ] do
                        for toolState, problem, result, narrowOutcome, wideOutcome in cases do
                            let label =
                                TranscriptPresentation.toolSummary
                                    "open"
                                    (hostSummary "Read" (Some path) (problem |> Option.orElse result))
                                    toolState

                            let item =
                                { entry "tool" "raw retained response with source anchors" with
                                    kind = Tool
                                    summary = label
                                    state = toolState
                                    expanded = false
                                }

                            let view = state width 1 [ item ]
                            let rendered = view.Rows |> Array.filter (fun row -> row.style = DetailHeader)
                            let text = rendered |> Array.map _.text |> String.concat ""

                            Expect.all rendered (fun row -> row.DisplayWidth <= width) "header rows fit the terminal"

                            Expect.stringContains text toolState.key "failure or uncertainty is visible"
                            Expect.stringContains text "Read" "action remains visible"
                            Expect.stringContains text "A.fs" "the target basename remains useful"

                            Expect.stringContains
                                text
                                (if width = 40 then narrowOutcome else wideOutcome)
                                "the outcome remains useful at this width"

                            Expect.isTrue
                                (rendered
                                 |> Array.collect (fun row -> row.cells)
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
                        (view.Rows |> Array.forall (fun row -> row.cells |> Array.sumBy _.width <= 5))
                        "wide graphemes and long words respect the available width"

                    view <- select view (position "mixed" 0) (position "mixed" mixed.Length)

                    Expect.equal view.SelectedText mixed "fallback wrapping keeps all source text"
                testCase "BeginDrag accepts streaming appended before pointer dispatch with or without prior selection"
                <| fun () ->
                    for priorSelection in [ false; true ] do
                        let shown = state 80 10 [ entry "stream" "hello world" ]

                        let pointer displayed column : ReaderPointer =
                            {
                                displayed = displayed
                                column = column
                                row = 0
                                width = 80
                                height = 10
                                topInset = 0
                                screenPoint = struct (column, 0)
                            }

                        let live =
                            if priorSelection then
                                select shown (position "stream" 6) (position "stream" 11)
                            else
                                shown

                        let live = live.SetEntries [ entry "stream" "hello world more" ]
                        let origin = pointer shown 0
                        let started, signals = ReaderInteraction.update (ReaderAction.BeginDrag origin) live
                        Expect.isEmpty signals "starting the drag does not copy"

                        Expect.equal
                            started.DragPoint
                            (Some origin.screenPoint)
                            "the preserved anchor starts a new drag"

                        let moved, _ =
                            ReaderInteraction.update (ReaderAction.Drag(origin, pointer shown 4)) started

                        Expect.equal moved.SelectedText "hello" "the new anchor replaces any prior selection"

                        let released, signals =
                            ReaderInteraction.update (ReaderAction.FinishDrag(origin, pointer shown 10)) moved

                        Expect.equal released.SelectedText "hello world" "release extends from the accepted anchor"
                        Expect.equal signals [ ReaderSignal.Copy "hello world" ] "release copies the new selection once"
                        Expect.isNone released.DragPoint "release clears the drag marker"

                testCase "rejected BeginDrag after line shift cannot hijack or copy an existing selection"
                <| fun () ->
                    let shown = state 80 10 [ entry "before" "first"; entry "selected" "hello world" ]
                    let row = shown.VisibleRows |> Array.findIndex (fun row -> row.entryId = "selected")

                    let pointer displayed column : ReaderPointer =
                        {
                            displayed = displayed
                            column = column
                            row = row
                            width = 80
                            height = 10
                            topInset = 0
                            screenPoint = struct (column, row)
                        }

                    let prior =
                        (select shown (position "selected" 6) (position "selected" 11))
                            .WithDragPoint(Some(struct (0, row)))

                    let live =
                        prior.SetEntries [ entry "before" "first\n\nsecond"; entry "selected" "hello world" ]

                    let origin = pointer shown 0
                    Expect.notEqual (live.HitTest(0, row)) (shown.HitTest(0, row)) "the displayed line has shifted"

                    let rejected, signals =
                        ReaderInteraction.update (ReaderAction.BeginDrag origin) live

                    Expect.isEmpty signals "rejected start does not copy"
                    Expect.isNone rejected.DragPoint "a rejected start leaves no active drag"
                    Expect.equal rejected.Selection live.Selection "the prior selection survives the rejected start"

                    let moved, signals =
                        ReaderInteraction.update (ReaderAction.Drag(origin, pointer shown 4)) rejected

                    Expect.isEmpty signals "movement after rejection does nothing"
                    Expect.equal moved.Selection live.Selection "movement cannot extend the prior selection"
                    Expect.isNone moved.DragPoint "movement cannot start a rejected drag"

                    let released, signals =
                        ReaderInteraction.update (ReaderAction.FinishDrag(origin, pointer shown 4)) moved

                    Expect.isEmpty signals "release cannot copy the prior selection"
                    Expect.equal released.SelectedText live.SelectedText "release preserves the prior text"
                    Expect.isNone released.DragPoint "release stays inactive"

                testCase "drag cancels when another selection replaces its original anchor"
                <| fun () ->
                    let shown = state 80 10 [ entry "stream" "hello world" ]

                    let pointer column : ReaderPointer =
                        {
                            displayed = shown
                            column = column
                            row = 0
                            width = 80
                            height = 10
                            topInset = 0
                            screenPoint = struct (column, 0)
                        }

                    let origin = pointer 0
                    let started, _ = ReaderInteraction.update (ReaderAction.BeginDrag origin) shown

                    let replaced =
                        (select started (position "stream" 6) (position "stream" 11))
                            .WithDragPoint(Some origin.screenPoint)

                    let stationary, stationarySignals =
                        ReaderInteraction.update (ReaderAction.FinishDrag(origin, origin)) replaced

                    Expect.isNone stationary.Selection "stationary release rejects the replaced anchor"
                    Expect.isNone stationary.DragPoint "stationary release clears the drag marker"
                    Expect.isEmpty stationarySignals "stationary release cannot copy a replacement selection"

                    let cancelled, signals =
                        ReaderInteraction.update (ReaderAction.Drag(origin, pointer 4)) replaced

                    Expect.isNone cancelled.Selection "a different selection anchor cannot continue the drag"
                    Expect.isNone cancelled.DragPoint "cancellation releases the drag marker"
                    Expect.isEmpty signals "cancellation does not copy"

                    let _, signals =
                        ReaderInteraction.update (ReaderAction.FinishDrag(origin, pointer 4)) cancelled

                    Expect.isEmpty signals "release after cancellation does not copy"

                testCase "active drag survives append-only streaming before movement and release"
                <| fun () ->
                    let shown = state 80 10 [ entry "stream" "hello world" ]

                    let pointer displayed column : ReaderPointer =
                        {
                            displayed = displayed
                            column = column
                            row = 0
                            width = 80
                            height = 10
                            topInset = 0
                            screenPoint = struct (column, 0)
                        }

                    let origin = pointer shown 0
                    let started, _ = ReaderInteraction.update (ReaderAction.BeginDrag origin) shown
                    let grown = started.SetEntries [ entry "stream" "hello world more" ]

                    let moved, signals =
                        ReaderInteraction.update (ReaderAction.Drag(origin, pointer grown 4)) grown

                    Expect.isEmpty signals "movement does not copy"
                    Expect.equal moved.SelectedText "hello" "the original anchor survives the append"

                    let grownAgain = moved.SetEntries [ entry "stream" "hello world more text" ]

                    let released, signals =
                        ReaderInteraction.update (ReaderAction.FinishDrag(origin, pointer grownAgain 10)) grownAgain

                    Expect.equal released.SelectedText "hello world" "release extends from the original anchor"
                    Expect.equal signals [ ReaderSignal.Copy "hello world" ] "release copies once"

                    let replaced = started.SetEntries [ entry "stream" "hello there" ]

                    let cancelled, _ =
                        ReaderInteraction.update (ReaderAction.Drag(origin, pointer replaced 4)) replaced

                    let _, signals =
                        ReaderInteraction.update (ReaderAction.FinishDrag(origin, pointer replaced 4)) cancelled

                    Expect.isNone cancelled.DragPoint "cancelling the selection also ends the drag"
                    Expect.equal cancelled.SelectedText "" "rewriting the original prefix still cancels the drag"
                    Expect.isEmpty signals "a cancelled drag never copies"

                testCase "selection survives append and reflow under a stable entry ID"
                <| fun _ ->
                    let mutable view = state 5 3 [ entry "stream" "hello" ]
                    view <- select view { entryId = "stream"; offset = 0 } { entryId = "stream"; offset = 5 }

                    view <-
                        view.SetEntries
                            [
                                { entry "stream" "hello world" with
                                    complete = false
                                }
                            ]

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
                            [
                                { entry "stream" "👩" with
                                    complete = false
                                }
                            ]

                    view <- select view { entryId = "stream"; offset = 0 } { entryId = "stream"; offset = 2 }

                    view <-
                        view.SetEntries
                            [
                                { entry "stream" "👩‍💻 next" with
                                    complete = false
                                }
                            ]

                    view <- view.Layout(8, 4)
                    Expect.equal view.SelectedText "👩‍💻" "new code points complete selected grapheme"
                    Expect.equal (selectedSource view) "👩‍💻" "source range includes the completed grapheme"

                    Expect.equal
                        (selectedBodyRanges view |> Map.ofList)
                        (Map.ofList [ "stream", (0, 5) ])
                        "the next character is excluded"
                testCase "interior append keeps selected source and rendered text frozen"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "alpha"; entry "b" "**bold**"; entry "c" "omega" ]

                    let selected = select original (position "a" 1) (position "c" 2)

                    let appended =
                        selected.SetEntries [ entry "a" "alpha"; entry "b" "**bold** extra"; entry "c" "omega" ]

                    Expect.equal appended.Selection selected.Selection "selection endpoints retain their identities"
                    Expect.equal appended.SelectedText "lpha\n\nbold\n\nom" "rendered copy excludes appended text"
                    Expect.equal (selectedSource appended) "lpha\n\n**bold**\n\nom" "source copy excludes appended text"

                    Expect.equal
                        (selectedBodyRanges appended |> Map.ofList)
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
                    Expect.equal (selectedSource appended) "lpha\n\nmiddle\n\nom" "reverse source copy stays frozen"

                    Expect.equal
                        (Map.find "b" (selectedBodyRanges appended |> Map.ofList))
                        (0, 6)
                        "interior range retains its old end"
                testCase "entries inserted between selected endpoints stay outside the selection"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "alpha"; entry "b" "middle"; entry "c" "omega" ]

                    let selected = select original (position "a" 1) (position "c" 2)

                    let inserted =
                        selected.SetEntries
                            [
                                entry "a" "alpha"
                                entry "new-before" "before"
                                entry "b" "middle"
                                entry "new-after" "after"
                                entry "c" "omega"
                            ]

                    Expect.equal inserted.Selection selected.Selection "selection endpoints remain stable"
                    Expect.equal inserted.SelectedText "lpha\n\nmiddle\n\nom" "new entries are not copied"
                    Expect.equal (selectedSource inserted) "lpha\n\nmiddle\n\nom" "new source is not copied"

                    Expect.equal
                        (selectedBodyRanges inserted |> Map.ofList)
                        (Map.ofList [ "a", (1, 5); "b", (0, 6); "c", (0, 2) ])
                        "new entries have no selected ranges"
                testCase "interior append completes only the selected final grapheme"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "one"; { entry "b" "👩" with complete = false }; entry "c" "two" ]

                    let selected = select original (position "a" 0) (position "c" 1)

                    let appended =
                        selected.SetEntries
                            [ entry "a" "one"; { entry "b" "👩‍💻Z" with complete = false }; entry "c" "two" ]

                    Expect.equal
                        appended.SelectedText
                        "one\n\n👩‍💻\n\nt"
                        "completed grapheme is copied without the next character"

                    Expect.equal (selectedSource appended) "one\n\n👩‍💻\n\nt" "source copy follows the same boundary"

                    Expect.equal
                        (Map.find "b" (selectedBodyRanges appended |> Map.ofList))
                        (0, 5)
                        "interior range extends through the grapheme"
                testCase "rewriting a completed selected grapheme invalidates selection and bookmark"
                <| fun _ ->
                    let original =
                        state 40 8 [ entry "a" "one"; { entry "b" "👩" with complete = false }; entry "c" "two" ]

                    let selected = select original (position "a" 0) (position "c" 1)

                    let completed =
                        selected.SetEntries
                            [ entry "a" "one"; { entry "b" "👩‍💻" with complete = false }; entry "c" "two" ]

                    Expect.equal completed.SelectedText "one\n\n👩‍💻\n\nt" "the first update completes the selected glyph"

                    Expect.equal
                        (Map.find "b" (selectedBodyRanges completed |> Map.ofList))
                        (0, 5)
                        "completion extends the frozen source range"

                    let saved = completed.Bookmark()

                    let rewritten =
                        completed.SetEntries
                            [ entry "a" "one"; { entry "b" "👩‍🚀" with complete = false }; entry "c" "two" ]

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
                            kind = UserMessage
                        }

                    let reason =
                        { entry "reason" "check one" with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Thinking"
                        }

                    let tool =
                        { entry "tool" "first result\nsecond result" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                        }

                    let answer =
                        { entry "answer" "Answer ready" with
                            kind = AssistantMessage
                        }

                    for width in [ 40; 80 ] do
                        let view = state width 12 [ user; reason; tool; answer ]

                        Expect.equal
                            (view.Rows |> Array.map _.text)
                            [|
                                String.replicate width "─"
                                "▐ Request"
                                String.replicate width "─"
                                ""
                                "▾ Thinking ✓"
                                "┆ check one"
                                ""
                                "▾ Read source ✓"
                                "┆ first result"
                                "┆ second result"
                                ""
                                "  Answer ready"
                            |]
                            "speakers and related detail have distinct spacing and indentation"

                        Expect.all view.Rows (fun row -> row.DisplayWidth <= width) "every row fits the viewport"

                        Expect.equal view.Rows[1].style Prose "user message stays compact"
                        Expect.equal view.Rows[0].style UserDivider "the user message has a dedicated divider"

                        for rowIndex in [ 0; 2; 3; 6; 10 ] do
                            Expect.isNone (view.HitTest(0, rowIndex)) "divider and spacer have no source hit"

                        Expect.isNone (view.HitTest(0, 7)) "tool disclosure is outside summary text"
                        Expect.equal view.Rows[8].cells[0].sourceStart -1 "detail rail has no source"
                        Expect.equal (view.HitFoldBlock(0, 8)) (Some "tool") "detail rail belongs to the foldable area"

                        Expect.equal
                            (view.HitTest(2, 7))
                            (Some(TranscriptPosition.Summary(position "tool" 0)))
                            "tool text remains the summary hit target"

                        Expect.equal
                            (view.Rows[8].cells |> Array.take 2 |> Array.toList |> List.map _.sourceStart)
                            [ -1; -1 ]
                            "the tool rail is decoration"

                        Expect.equal
                            (view.Rows[11].cells |> Array.take 2 |> Array.toList |> List.map _.sourceStart)
                            [ -1; -1 ]
                            "the assistant inset is decoration"

                        for item in [ user; reason; tool; answer ] do
                            let copied = select view (position item.id 0) (position item.id item.text.Length)
                            Expect.equal copied.SelectedText item.text "role decoration never enters source copy"

                    let ordinary = state 40 4 [ entry "first" "alpha"; entry "second" "beta" ]

                    Expect.equal
                        (ordinary.Rows |> Array.map _.text)
                        [| "alpha"; ""; "beta" |]
                        "also separate generic messages"
                testCase "very narrow widths preserve role source"
                <| fun _ ->
                    let answer =
                        { entry "answer" "abcdef" with
                            kind = AssistantMessage
                        }

                    let tool =
                        { entry "tool" "abcdef" with
                            kind = Tool
                            summary = { parts = [ ActionPart, "Run" ] }
                        }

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
                            summary = TranscriptSummary.plain "You"
                        }

                    let read =
                        { entry "read" "hidden" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                            expanded = false
                        }

                    let run =
                        { entry "run" "unshown" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Run tests"
                            expanded = false
                        }

                    let assistant =
                        { entry "assistant" "omega" with
                            summary = TranscriptSummary.plain "Assistant"
                        }

                    let mutable view =
                        state 30 12 [ entry "plain" "preface"; user; read; run; assistant ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [|
                            "preface"
                            ""
                            "You"
                            "alpha"
                            ""
                            "▸ Read source ✓"
                            "┆ hidden"
                            ""
                            "▸ Run tests ✓"
                            "┆ unshown"
                            ""
                            "Assistant"
                            "omega"
                        |]
                        "adjacent tool previews have separate rails and a blank row"

                    view <- select view { entryId = "user"; offset = 1 } { entryId = "assistant"; offset = 3 }

                    Expect.equal
                        view.SelectedText
                        "lpha\n\nRead source\n\nhidden\n\nRun tests\n\nunshown\n\nAssistant\n\nome"
                        "copy includes visible summaries and body source"

                    view <- view.Layout(20, 12)

                    Expect.equal
                        view.SelectedText
                        "lpha\n\nRead source\n\nhidden\n\nRun tests\n\nunshown\n\nAssistant\n\nome"
                        "selection remains region anchored after resize"

                    view <-
                        view.SetEntries [ entry "plain" "preface"; user; { read with expanded = true }; run; assistant ]

                    view <- view.Layout(20, 12)

                    Expect.equal
                        view.Rows[5].text
                        "▾ Read source ✓"
                        "expanded completed tool marks its disclosure state"

                    Expect.equal
                        view.SelectedText
                        "lpha\n\nRead source\n\nhidden\n\nRun tests\n\nunshown\n\nAssistant\n\nome"
                        "later expansion cannot grow the previously captured selection"
                testCase "complete Markdown hides syntax while incomplete source stays visible"
                <| fun _ ->
                    let mutable view =
                        state 30 10 [ entry "a" "**bold** [site](https://example.org) $x^2$" ]

                    Expect.equal view.Rows[0].text "bold site x²" "completed inline math renders as Unicode"

                    let unfinished =
                        state
                            30
                            10
                            [
                                { entry "b" "**bold [site](" with
                                    complete = false
                                }
                            ]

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
                            |> Array.tryPick (fun cell ->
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
                         |> Array.exists (fun cell ->
                             cell.text = "s" && (cell.emphasis &&& InlineStyle.Strong = InlineStyle.Strong)))
                        "valid strong text is styled"

                    Expect.isFalse
                        (cells |> Array.exists (fun cell -> cell.text = "[" && cell.link <> ""))
                        "escaped link label remains literal"

                    view <- select view (position "escaped" 0) (position "escaped" markdown.Length)

                    Expect.equal view.SelectedText view.Rows[0].text "rendered copy follows displayed source spans"
                    Expect.equal (selectedSource view) markdown "Markdown copy retains escapes and delimiters"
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

                    let code = view.Rows[0].cells |> Array.take 9

                    Expect.all
                        code
                        (fun cell -> (cell.emphasis &&& InlineStyle.Code = InlineStyle.Code))
                        "content carries code styling"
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
                         |> Array.exists (fun cell -> cell.text = "l" && cell.token = TokenKind.Keyword))
                        "language keyword receives its lexical role"

                    Expect.isTrue
                        (code.Rows[1].cells
                         |> Array.exists (fun cell -> cell.text = "x" && cell.token = TokenKind.Literal))
                        "string content receives its lexical role"

                    let diffText = "diff --git a/a b/a\n@@ -1 +1 @@\n-old\n+new"

                    let fence = "```diff\n"
                    let diff = state 80 6 [ entry "changes" (fence + diffText + "\n```") ]

                    Expect.equal diff.Rows[3].text "-old" "removed sign remains visible"
                    Expect.equal diff.Rows[4].text "+new" "added sign remains visible"

                    Expect.all
                        diff.Rows[3].cells
                        (fun cell -> cell.token = TokenKind.Removed)
                        "removed line has its token"

                    Expect.all diff.Rows[4].cells (fun cell -> cell.token = TokenKind.Added) "added line has its token"

                    let selected =
                        select
                            diff
                            (position "changes" fence.Length)
                            (position "changes" (fence.Length + diffText.Length))

                    Expect.equal
                        selected.SelectedText
                        "diff --git a/a b/a\n@@ -1 +1 @@\nold\nnew"
                        "copy strips diff prefixes while preserving content and real newlines"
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
                         |> Array.collect (fun row -> row.cells)
                         |> Array.exists (fun cell -> cell.text = "s" && cell.link = "https://example.org"))
                        "reference destination resolves from the whole document"
                testCase "stream append keeps source selection and absolute offsets"
                <| fun _ ->
                    let initial = "Intro\n\npartial"

                    let mutable view =
                        state
                            80
                            8
                            [
                                { entry "stream" initial with
                                    complete = false
                                }
                            ]

                    view <- select view { entryId = "stream"; offset = 7 } { entryId = "stream"; offset = 14 }

                    view <-
                        view.SetEntries
                            [
                                { entry "stream" "Intro\n\npartial more" with
                                    complete = false
                                }
                            ]

                    Expect.equal view.SelectedText "partial" "append does not extend selected source"
                    Expect.equal view.Rows[2].cells[0].sourceStart 7 "tail source offset remains absolute"
                testCase "a growing paragraph keeps wrapping and source offsets"
                <| fun _ ->
                    let initial = String.replicate 4096 "x"

                    let first =
                        { entry "stream" initial with
                            complete = false
                        }

                    let mutable incremental = state 32 4 [ first ]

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
                            "wrapped geometry matches a fresh render"

                testCase "assistant stream append keeps one marker and the same source copy"
                <| fun _ ->
                    let first =
                        { entry "answer" "abcdefghij" with
                            kind = AssistantMessage
                            complete = false
                        }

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
                            [
                                { first with
                                    text = "abcdefghijklmno"
                                    readFailed = false
                                    complete = true
                                }
                            ]

                    Expect.equal
                        (describe completed)
                        (describe incremental)
                        "confirmation keeps the same visible hierarchy"

                    Expect.equal completed.SelectedText first.text "confirmation does not expand the source selection"
                testCase "streaming partial Unicode produces complete graphemes as they arrive"
                <| fun _ ->
                    let prefix = String.replicate 160 "x"

                    let first =
                        { entry "stream" (prefix + "\uD83D") with
                            complete = false
                        }

                    let mutable incremental = state 24 4 [ first ]

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.style, row.cells

                    let append suffix =
                        let next =
                            { first with
                                text = incremental.Entries.Head.text + suffix
                            }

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
                testCase "growing open code keeps horizontal geometry through fence completion"
                <| fun _ ->
                    let initial = "```text\n" + String.replicate 4096 "x"

                    let first =
                        { entry "stream" initial with
                            complete = false
                            summary = TranscriptSummary.plain "Assistant"
                        }

                    let mutable incremental = state 32 4 [ first ]
                    let body = incremental.Rows |> Array.last
                    Expect.equal body.style Code "the unfinished fence body stays code"
                    Expect.isTrue body.horizontal "the body remains one unwrapped physical line"

                    let describe (row: TranscriptRow) =
                        row.text, row.sourceStart, row.sourceEnd, row.horizontal, row.style, row.cells

                    let mutable text = initial

                    let appendAndCompare suffix =
                        text <- text + suffix
                        let changed = { first with text = text }
                        incremental <- incremental.SetEntries [ changed ]
                        let fresh = state 32 4 [ changed ]

                        Expect.equal
                            (incremental.Rows |> Array.map describe)
                            (fresh.Rows |> Array.map describe)
                            "tab, whitespace, newline, and carriage return handling matches a fresh parse"

                    appendAndCompare "more"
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
                testCase "new reference definition reparses earlier link text"
                <| fun _ ->
                    let initial = "See [site][id].\n\npending"

                    let mutable view =
                        state
                            80
                            8
                            [
                                { entry "stream" initial with
                                    complete = false
                                }
                            ]

                    view <-
                        view.SetEntries
                            [
                                { entry "stream" (initial + "\n\n[id]: https://example.org") with
                                    complete = false
                                }
                            ]

                    Expect.equal (view.LinkAt(4, 0)) (Some "https://example.org") "the earlier label is now clickable"
                    Expect.equal view.Rows[0].text "See site." "new definition resolves prior reference"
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
                            [
                                { entry "stream" "intro\n\n#" with
                                    complete = false
                                }
                            ]

                    Expect.equal before.Rows[0].text "intro" "empty heading cannot hide earlier paragraph"

                    let after =
                        before.SetEntries
                            [
                                { entry "stream" "intro\n\n# hi" with
                                    complete = false
                                }
                            ]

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
                testCase "thematic rules resize and stay out of selections"
                <| fun () ->
                    let source = "---\n***\n___"

                    let reply =
                        { entry "rules" source with
                            kind = AssistantMessage
                        }

                    let view = state 100 8 [ reply ]

                    for width, measure in [ 100, 74; 12, 10; 1, 1 ] do
                        let resized = view.Layout(width, 8)
                        Expect.equal resized.Rows.Length 3 "each thematic break gets a row"

                        for row in resized.Rows do
                            Expect.equal row.style Rule "thematic break"
                            Expect.equal (row.text.TrimStart()) (String.replicate measure "─") "prose measure"

                            Expect.equal
                                (row.sourceStart, row.sourceEnd, row.hardBreakAfter)
                                (-1, -1, false)
                                "presentation"

                            Expect.isTrue (row.cells |> Array.forall (fun cell -> cell.copyText = "")) "no copied cells"

                        Expect.isNone (resized.HitTest(0, 0)) "no selectable source"

                    let selected = select view (position "rules" 0) (position "rules" source.Length)
                    Expect.equal selected.SelectedText "" "rules contribute no copied lines"

                    let message = state 100 8 [ entry "rules" source ]
                    Expect.equal message.Rows[0].DisplayWidth 100 "ordinary messages use the full available measure"

                    for kind in [ UserMessage; Shell ] do
                        let literal = state 100 8 [ { reply with kind = kind } ]
                        let selected = select literal (position "rules" 0) (position "rules" source.Length)
                        Expect.equal selected.SelectedText source "literal entry"

                        Expect.all
                            (literal.Rows |> Array.filter (fun row -> row.style <> UserDivider))
                            (fun row -> row.style = Prose)
                            "Markdown bypass"

                        let fence = "```math\nx^2\n```"
                        let literalFence = state 100 8 [ { reply with kind = kind; text = fence } ]
                        let atBody = literalFence.SetCursor(TranscriptPosition.Text(position "rules" 8))
                        Expect.isNone atBody.CodeBlockAtCursor "code-copy detection also bypasses literal entries"
                testCase "task markers display one checkbox with the original source span"
                <| fun () ->
                    let source = "- [ ] first\n- [x] second\n- [X] third"
                    let view = state 80 8 [ entry "tasks" source ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "- ☐ first"; "- ☑ second"; "- ☑ third" |]
                        "checkboxes"

                    for row, (glyph, marker, style) in
                        Seq.zip
                            view.Rows
                            [
                                "☐", "[ ]", InlineStyle.TaskUnchecked
                                "☑", "[x]", InlineStyle.TaskChecked
                                "☑", "[X]", InlineStyle.TaskChecked
                            ] do
                        let cell = row.cells[2]
                        let start = source.IndexOf(marker, System.StringComparison.Ordinal)
                        Expect.equal (cell.text, cell.emphasis, cell.width) (glyph, style, 1) marker
                        Expect.equal (cell.copyText, cell.sourceStart, cell.sourceEnd) (marker, start, start + 3) marker

                    let selected = select view (position "tasks" 0) (position "tasks" source.Length)
                    Expect.equal selected.SelectedText source "copy uses the exact original checkbox markers"
                testCase "direct GFM alerts have typed headers, wrapped rails, and source-based copy"
                <| fun () ->
                    for kind, marker, label in
                        [
                            AlertKind.Note, "[!nOtE]", "◈ Note"
                            AlertKind.Tip, "[!TIP]", "✦ Tip"
                            AlertKind.Important, "[!IMPORTANT]", "◆ Important"
                            AlertKind.Warning, "[!WARNING]", "▲ Warning"
                            AlertKind.Caution, "[!CAUTION]", "! Caution"
                        ] do
                        let source = "  >  " + marker + " \t\n  > ordinary body words"
                        let full = state 80 8 [ entry "alert" source ]
                        let header, body = full.Rows[0], full.Rows[1]
                        Expect.equal (header.style, header.text) (AlertHeader kind, "▎ " + label) marker
                        Expect.equal (body.style, body.text) (AlertBody kind, "▎ ordinary body words") marker

                        let markerCells = header.cells |> Array.skip 2
                        Expect.equal (Galatea.Terminal.TextWidth.measure markerCells[0].text) 1 marker
                        Expect.equal markerCells[0].copyText marker "the first glyph carries the entire marker"
                        Expect.isTrue (markerCells[1..] |> Array.forall (fun cell -> cell.copyText = "")) marker

                        Expect.isTrue
                            (markerCells
                             |> Array.forall (fun cell -> cell.sourceStart = 5 && cell.sourceEnd = 5 + marker.Length))
                            "all header glyphs point to the marker"

                        let narrow = full.Layout(8, 12)

                        Expect.isTrue
                            (narrow.Rows |> Array.forall (fun row -> row.text.StartsWith("▎ ")))
                            "wrapped rails"

                        let selected = select narrow (position "alert" 0) (position "alert" source.Length)

                        Expect.equal
                            selected.SelectedText
                            (marker + "\nordinary body words")
                            "quote markers stay out of copy"

                    for source in [ "> [!NOTE] inline text"; "> > [!NOTE]"; "> [!UNKNOWN]"; "> [!NOTE] [!TIP]" ] do
                        let row = (state 80 4 [ entry "quote" source ]).Rows[0]
                        Expect.equal row.style Quote source
                        Expect.stringContains row.text "[!" "the marker stays literal"

                    for source, firstStyle in [ "> [!NOTE]\n> ---\n> body", Heading; ">     [!NOTE]\n> body", Code ] do
                        let rows = (state 80 4 [ entry "quote" source ]).Rows
                        Expect.equal (rows |> Array.map _.style) [| firstStyle; Quote |] source
                testCase "table break tags stack cells at measured columns and preserve continuation hits"
                <| fun () ->
                    let source =
                        "| **H** <br> $x_2$ | R |\n| --- | --- |\n| `<br>` | one<br/>**界界**<BR\t />z |\n| <b>Y</b> | two |"

                    let view = state 80 10 [ entry "table" source ]
                    let rows = view.Rows

                    Expect.equal
                        (rows |> Array.map _.style)
                        [| TableHeader; TableHeader; TableDivider; Table; Table; Table; Table |]
                        "each sub-row inherits table style"

                    Expect.equal
                        (rows |> Array.map _.text)
                        [|
                            "H        │ R   "
                            "x₂       │     "
                            "─────────┼─────"
                            "<br>     │ one "
                            "         │ 界界"
                            "         │ z   "
                            "<b>Y</b> │ two "
                        |]
                        "the widest rendered part determines a shared column measure"

                    let right = rows[0].text.IndexOf('│') + 2
                    let hit = view.HitTest(right, 4)
                    let offset = source.IndexOf("界界", System.StringComparison.Ordinal)

                    Expect.equal
                        hit
                        (Some(TranscriptPosition.Text(position "table" offset)))
                        "continuation cell starts at exact source"

                    let drag =
                        view.BeginSelectionAt(hit.Value).ExtendSelectionAt(view.HitTestAfter(right + 2, 4).Value)

                    Expect.equal drag.SelectedText "界界" "drag across wide glyphs selects just the continuation"

                    let math =
                        rows[1].cells
                        |> Array.filter (fun cell -> (cell.emphasis &&& InlineStyle.Math = InlineStyle.Math))

                    Expect.equal (math |> Array.map _.text) [| "x"; "₂" |] "math appears inside a split header"

                    Expect.isTrue
                        (rows[4].cells
                         |> Array.exists (fun cell -> (cell.emphasis &&& InlineStyle.Strong = InlineStyle.Strong)))
                        "continuation keeps Markdown"

                    let firstSeparator = rows[0].cells |> Array.find (fun cell -> cell.text = "│")
                    let nextSeparator = rows[1].cells |> Array.find (fun cell -> cell.text = "│")
                    Expect.equal firstSeparator.copyText "\t" "one source separator per physical row"

                    Expect.equal
                        (nextSeparator.sourceStart, nextSeparator.sourceEnd, nextSeparator.copyText)
                        (-1, -1, "")
                        "continuation separator is decoration"

                    let selected = select view (position "table" 0) (position "table" source.Length)

                    Expect.equal
                        selected.SelectedText
                        "H\n$x_2$\tR\n<br>\tone\n界界\nz\n<b>Y</b>\ttwo"
                        "tabs separate source columns and line breaks stay inside cells"

                    let prose =
                        (state 80 4 [ entry "html" "<details>text</details><br><img src='x'>" ]).Rows[0]

                    Expect.equal
                        prose.text
                        "<details>text</details><br><img src='x'>"
                        "HTML stays literal outside tables"
                testCase "table navigation and copy follow interleaved source columns"
                <| fun () ->
                    let source = "| A | B |\n| --- | --- |\n| C<br><br>D | E<br>F |"
                    let view = state 80 10 [ entry "table" source ]
                    let start = position "table" (source.IndexOf('C'))
                    let finish = position "table" (source.IndexOf('D'))

                    let next = view.SetCursor(TranscriptPosition.Text start).MoveHorizontal(1, false)

                    Expect.equal
                        next.Cursor
                        (Some(TranscriptPosition.Text finish))
                        "right reaches the next part of the same cell"

                    let previous = next.MoveHorizontal(-1, false)
                    Expect.equal previous.Cursor (Some(TranscriptPosition.Text start)) "left reaches the previous part"

                    let selected = select view start (position "table" source.Length)

                    Expect.equal
                        selected.SelectedText
                        "C\n\nD\tE\nF"
                        "whole row copies both columns and the empty sub-line once"
                testCase "vertical navigation skips rules and table dividers and reaches every split table row"
                <| fun () ->
                    let verify id (view: TranscriptState) (offsets: int list) =
                        for delta, offsets in [ 1, offsets; -1, List.rev offsets ] do
                            let at offset =
                                TranscriptPosition.Text(position id offset)

                            let mutable reader = view.SetCursor(at offsets.Head)

                            for offset in offsets.Tail do
                                reader <- reader.MoveCursor(delta, false)
                                Expect.equal reader.Cursor (Some(at offset)) $"row at {offset}, moving {delta}"

                    let rule = "Before\n\n---\n\nAfter"
                    verify "rule" (state 80 8 [ entry "rule" rule ]) [ 0; 7; 12; 13 ]

                    let table = "| A | B |\n| --- | --- |\n| C<br><br>D | E |\n| X | Y |"
                    let view = state 80 10 [ entry "table" table ]
                    let d = table.IndexOf('D')
                    let x = table.IndexOf('X')
                    verify "table" view [ table.IndexOf('A'); table.IndexOf('C'); d - "<br>".Length; d; x ]

                    let fromCellEnd = view.SetCursor(TranscriptPosition.Text(position "table" (d + 1)))

                    Expect.equal
                        (fromCellEnd.MoveCursor(1, false)).Cursor
                        (Some(TranscriptPosition.Text(position "table" x)))
                        "down from the end of D starts below D"

                    Expect.equal
                        (fromCellEnd.MoveCursor(-1, false)).Cursor
                        (Some(TranscriptPosition.Text(position "table" (d - "<br>".Length))))
                        "up from the end of D reaches the empty cell"
                testCase "vertical navigation passes wrapped replacements in both directions"
                <| fun () ->
                    for width, source in
                        [
                            20, "Here is $a_1 + a_2 + a_3 + a_4 + a_5$\nAfter"
                            8, "> [!IMPORTANT]\nAfter\n\nTail"
                        ] do
                        let id = "wrapped"
                        let view = (state width 1 [ entry id source ]).MoveToStart()
                        let first = view.Cursor
                        let afterOffset = source.IndexOf("After", System.StringComparison.Ordinal)
                        let afterCursor = Some(TranscriptPosition.Text(position id afterOffset))
                        let down = view.MoveCursor(1, false)
                        Expect.equal down.Cursor afterCursor source
                        let up = down.MoveCursor(-1, false)
                        Expect.equal up.Cursor first source
                        Expect.equal (up.MoveCursor(1, false)).Cursor afterCursor "down can be repeated"

                    let source = "Here is $a_1 + a_2 + a_3 + a_4 + a_5$ done\nAfter"
                    let view = (state 20 1 [ entry "math" source ]).MoveToStart()

                    let after =
                        TranscriptPosition.Text(
                            position "math" (source.IndexOf("After", System.StringComparison.Ordinal))
                        )

                    let walk delta start =
                        [ 1 .. view.Rows.Length ]
                        |> List.fold (fun (reader: TranscriptState) _ -> reader.MoveCursor(delta, false)) start

                    let last = walk 1 view
                    Expect.equal last.Cursor (Some after) "trailing prose after wrapped math stays navigable"
                    Expect.equal (walk -1 last).Cursor view.Cursor "up returns to the start"

                    let prose = (state 5 1 [ entry "prose" "firstsecond" ]).MoveToStart()
                    let second = prose.MoveCursor(1, false)

                    Expect.equal
                        second.Cursor
                        (Some(TranscriptPosition.Text(position "prose" 5)))
                        "ordinary wraps keep their boundary"

                    Expect.equal (second.MoveCursor(-1, false)).Cursor prose.Cursor "ordinary wraps remain reversible"
                testCase "all supported math delimiters render Unicode with raw source copy"
                <| fun () ->
                    let inlineSource = """$a_1$ and $b_2$ and \(\alpha\)"""
                    let inlineView = state 80 8 [ entry "inline" inlineSource ]

                    Expect.equal
                        inlineView.Rows[0].text
                        "a₁ and b₂ and α"
                        "math remains separate from intervening prose"

                    Expect.isTrue
                        (inlineView.Rows[0].cells
                         |> Array.forall (fun cell ->
                             not ((cell.emphasis &&& InlineStyle.Emphasis = InlineStyle.Emphasis))))
                        "Markdown underscores cannot italicize intervening prose"

                    let a, subscript = inlineView.Rows[0].cells[0], inlineView.Rows[0].cells[1]

                    Expect.equal
                        (a.sourceStart, subscript.sourceStart, a.sourceEnd, subscript.sourceEnd)
                        (0, 0, 5, 5)
                        "inline cell span"

                    Expect.equal (a.copyText, subscript.copyText) ("$a_1$", "") "one raw copy per span"

                    let selected =
                        select inlineView (position "inline" 0) (position "inline" inlineSource.Length)

                    Expect.equal selected.SelectedText inlineSource "the exact inline delimiters survive copy"

                    for source, display, copy in
                        [
                            "$$ E = mc^2 $$", "E = mc²", " E = mc^2 "
                            "\\[ a_2 \\]", "a₂", " a_2 "
                            "$$\n\\frac{1}{2}\n$$", "1/2", "\\frac{1}{2}\n"
                            "\\[\n\\sqrt[3]{x}\n\\]", "³√(x)", "\\sqrt[3]{x}\n"
                            "  ``` MaTh  \n  \\mathbb{R}\n  ```", "ℝ", "  \\mathbb{R}\n"
                        ] do
                        let view = state 80 8 [ entry "block" source ]
                        let row = view.Rows |> Array.exactlyOne

                        Expect.equal
                            (row.style, row.text, row.horizontal)
                            (TranscriptStyle.Math, "  " + display, true)
                            source

                        let selected = select view (position "block" 0) (position "block" source.Length)
                        Expect.equal selected.SelectedText copy source

                        let body = row.cells[2..]

                        Expect.isTrue
                            (body
                             |> Array.forall (fun cell ->
                                 cell.sourceStart = row.sourceStart && cell.sourceEnd = row.sourceEnd))
                            "whole raw body range"

                        Expect.isTrue
                            (body[1..] |> Array.forall (fun cell -> cell.copyText = ""))
                            "no repeated raw body"

                        Expect.equal ((view.Layout(2, 8)).Rows[0].text) display "indentation yields to narrow widths"

                    let isolated =
                        state 80 8 [ entry "block" "$$\n**x** [link](/path) _a\n```\n$$\nafter" ]

                    Expect.equal
                        (isolated.Rows |> Array.map _.text)
                        [| "  **x** [link](/path) ₐ"; "  ```"; "after" |]
                        "block math owns its literal body and then resumes Markdown"

                    let carriageReturns = state 80 8 [ entry "block" "before\r$$ x^2 $$\rafter" ]

                    Expect.equal
                        (carriageReturns.Rows |> Array.map _.text)
                        [| "before"; "  x²"; "after" |]
                        "physical lines agree with Markdig on carriage returns"
                testCase "math guards keep currency, escapes, code, and link destinations literal"
                <| fun () ->
                    for source in
                        [
                            "$10 to $20"
                            "$10-$20"
                            "cost is $5 and $10"
                            "$HOME"
                            "$HOME and $PATH"
                            "\\$5"
                            "`$x$`"
                            "$ x$"
                            "$x $"
                            "$x$2"
                            "\\\\(x\\)"
                            "\\(\\)"
                            "$x\nx$"
                            "    $x$"
                            "    $$ x $$"
                            "```latex\n$x$\n```"
                            "```math extra\n$x$\n```"
                            "~~~math\n$x$\n~~~"
                            "> ```text\n> $x$"
                            "`code\n$$\nmore`"
                            "`code\n\\[ x \\]\nmore`"
                            "[name](\n$$\n)"
                            "[link](https://example.org/$q$) <https://example.org/$q$> https://example.org/$q$"
                            "[link](\\(alpha\\))"
                        ] do
                        let view = state 100 8 [ entry "guard" source ]

                        Expect.isTrue
                            (view.Rows
                             |> Array.forall (fun row ->
                                 row.style <> TranscriptStyle.Math
                                 && (row.cells
                                     |> Array.forall (fun cell ->
                                         not ((cell.emphasis &&& InlineStyle.Math = InlineStyle.Math))))))
                            source

                    let ordinary = (state 80 8 [ entry "code" "```latex\n$x$\n```" ]).Rows
                    Expect.equal (ordinary |> Array.map _.style) [| CodeHeader; Code |] "latex is ordinary code"

                    let escaped = (state 80 8 [ entry "escaped" """\\$x$ + \$y$""" ]).Rows[0]
                    Expect.equal escaped.text "\\x + $y$" "even and odd backslash runs"
                testCase "paired dollar delimiters leave currency and shell variables intact"
                <| fun () ->
                    for source, display, formulas in
                        [
                            "cost $5 ($x$)", "cost $5 (x)", [| "$x$" |]
                            "$HOME ($x$)", "$HOME (x)", [| "$x$" |]
                            "$10-$20 ($x$)", "$10-$20 (x)", [| "$x$" |]
                            "价格$10和$x$", "价格$10和x", [| "$x$" |]
                            "$HOME/$USER", "$HOME/$USER", [||]
                            "$HOME:$PATH", "$HOME:$PATH", [||]
                            "$a$+$b$", "a+b", [| "$a$"; "$b$" |]
                            "($a$) and ($b$)", "(a) and (b)", [| "$a$"; "$b$" |]
                            "令$x$和$y$", "令x和y", [| "$x$"; "$y$" |]
                            "公式$x^2$的结果", "公式x²的结果", [| "$x^2$" |]
                        ] do
                        let row = (state 80 8 [ entry "math" source ]).Rows |> Array.exactlyOne
                        Expect.equal row.text display source

                        let actual =
                            row.cells
                            |> Array.filter (fun cell ->
                                (cell.emphasis &&& InlineStyle.Math = InlineStyle.Math) && cell.copyText <> "")
                            |> Array.map _.copyText

                        Expect.equal actual formulas source
                testCase "link metadata stays outside math and table break scanning"
                <| fun () ->
                    for link, definition in
                        [
                            """[link](/url "$x^2$ <br>")""", ""
                            "[link][label $x^2$ <br>]", "\n\n[label $x^2$ <br>]: /url"
                        ] do
                        let source = "| A | B |\n| --- | --- |\n| " + link + " $z$ | E |" + definition

                        let table =
                            (state 80 8 [ entry "metadata" source ]).Rows
                            |> Array.filter (fun row -> row.style = Table)
                            |> Array.exactlyOne

                        Expect.equal table.text "link z │ E" source
                        Expect.equal (table.cells |> Array.find (fun cell -> cell.text = "l")).link "/url" source

                    let referenceImage = "![alt][ref$1$]\n\n[ref$1$]: https://example.org"
                    let image = (state 80 8 [ entry "metadata" referenceImage ]).Rows[0]
                    Expect.equal image.text "![alt][ref$1$]" "reference image metadata stays literal"

                    Expect.isFalse
                        (image.cells
                         |> Array.exists (fun cell -> (cell.emphasis &&& InlineStyle.Math = InlineStyle.Math)))
                        "reference image metadata has no math styling"

                    for titleLine in [ "$$"; "\\[ x" ] do
                        for link in [ "[link]"; "![image]"; "[]" ] do
                            let source = link + "(/url \"title\n" + titleLine + "\nend\")\n\n**After**"
                            let rows = (state 80 8 [ entry "metadata" source ]).Rows

                            Expect.isTrue (rows |> Array.forall (fun row -> row.style = Prose)) source

                            let after = Array.last rows
                            Expect.equal after.text "After" source
                            Expect.isTrue ((after.cells[0].emphasis &&& InlineStyle.Strong = InlineStyle.Strong)) source
                testCase "display math handles trailing prose and inline closing lines while streaming"
                <| fun () ->
                    let rows (view: TranscriptState) =
                        view.Rows
                        |> Array.map (fun row ->
                            row.style, row.sourceStart, row.sourceEnd, row.hardBreakAfter, row.horizontal, row.cells)

                    let stream text =
                        { entry "display" text with
                            complete = false
                        }

                    for source, displays, next in
                        [
                            "$$ x^2 $$ is positive.\n\n**Next**", [||], "Next"
                            "$$ x^2 $$ is positive.\n\n$$\ny^2\n$$\n\n**After**", [| "y²" |], "After"
                            "\\[ x^2 \\] is positive.\n\n**Next**", [||], "Next"
                            "$$ x^2\n+ y^2 $$\n\n**Next**", [| "x²"; "+ y²" |], "Next"
                            "\\[ x^2\n  + y^2 \\]  \n\n**Next**", [| "x²"; "+ y²" |], "Next"
                            "$$ x $$ + y $$\n\n**Next**", [||], "Next"
                            "$$ x \\$$ + y $$\n\n**Next**", [| "x $$ + y" |], "Next"
                        ] do
                        let prefix = "Prelude\n\n"
                        let complete = prefix + source
                        let final = state 80 12 [ entry "display" complete ]

                        let formulaRows =
                            final.Rows |> Array.filter (fun row -> row.style = TranscriptStyle.Math)

                        Expect.equal (formulaRows |> Array.map (fun row -> row.text.TrimStart())) displays source

                        if displays.Length = 2 then
                            let start = complete.IndexOf('+') - (if source.StartsWith("\\[") then 2 else 0)
                            let row = formulaRows[1]
                            Expect.equal (row.sourceStart, row.sourceEnd) (start, complete.IndexOf("y^2") + 4) source

                            Expect.equal
                                (row.CopyText(row.sourceStart, row.sourceEnd))
                                (complete.Substring(start, row.sourceEnd - start))
                                source

                        let following = Array.last final.Rows
                        Expect.equal following.text next source
                        Expect.isTrue ((following.cells[0].emphasis &&& InlineStyle.Strong = InlineStyle.Strong)) source

                        let mutable incremental = state 27 20 [ stream prefix ]

                        for length = prefix.Length + 1 to complete.Length do
                            let current = stream (complete.Substring(0, length))
                            incremental <- incremental.SetEntries [ current ]
                            Expect.equal (rows incremental) (rows (state 27 20 [ current ])) current.text

                        let completed = incremental.SetEntries [ entry "display" complete ]
                        Expect.equal (rows completed) (rows (final.Layout(27, 20))) source
                testCase "empty same-line display delimiters stay ordinary text"
                <| fun () ->
                    for source, display in [ "\\[\\]", "[]"; "$$$$", "$$$$"; "\\[  \\]", "[  ]" ] do
                        let row = (state 80 4 [ entry "empty" source ]).Rows |> Array.exactlyOne
                        Expect.equal (row.style, row.text) (Prose, display) source
                testCase "the math converter handles structural macros and bounded malformed input"
                <| fun () ->
                    for source, expected in
                        [
                            """\frac{a+b}{\sqrt{x_i}}""", "(a+b)/(√xᵢ)"
                            """\dfrac{\alpha}{\beta} + \tfrac{1}{2}""", "α/β + 1/2"
                            """\sqrt[3]{x+y} + \sqrt[q]{x}""", "³√(x+y) + root(q, x)"
                            """x^{2n}_i + y^{a+b}_{qz} + z_q""", "x²ⁿᵢ + yᵃ⁺ᵇ_(qz) + z_q"
                            """\mathbb{R}\times\mathbb{N}\subseteq\mathbb{Z}\cup\mathbb{Q}\to\mathbb{C}""", "ℝ×ℕ⊆ℤ∪ℚ→ℂ"
                            """\Gamma+\varepsilon+\varphi+\vartheta+\varrho+\varsigma+\varpi""", "Γ+ε+φ+ϑ+ϱ+ς+ϖ"
                            """\left.\sin(x)\,\mathrm{d}x\right|\quad\text{a  b}\!\unknownCmd""",
                            "sin(x) dx| a  b\\unknownCmd"
                            """\forall x \exists y: x \leq y \land x \neq \infty""", "∀ x ∃ y: x ≤ y ∧ x ≠ ∞"
                            """\operatorname{rank}\langle x \rangle\pmod{m}""", "rank⟨ x ⟩(mod m)"
                            """x^\iota + x^\epsilon + x^\phi + x_\phi""", "xᶥ + xᵋ + xᵠ + xᵩ"
                            """x^\varepsilon + x^\varphi + x_\varphi""", "xᵋ + xᵠ + xᵩ"
                            """x \bmod m + \pmod""", "x mod m + mod"
                            """\unknownCmd{a_{b}}\frac{""", "\\unknownCmd{a_{b}}\\frac{"
                        ] do
                        Expect.equal (TranscriptMath.render source) expected source

                    let unclosedPmod =
                        (state 80 4 [ entry "math" """$\pmod{m$""" ]).Rows |> Array.exactlyOne

                    Expect.equal unclosedPmod.text """\pmod{m""" "unclosed pmod retains its argument"

                    let escapedEmoji = """$\😀{\frac{1}{2}}$"""

                    let escapedRow =
                        (state 80 4 [ entry "emoji" escapedEmoji ]).Rows |> Array.exactlyOne

                    Expect.equal escapedRow.text """\😀{\frac{1}{2}}""" "unknown commands retain whole graphemes"

                    Expect.equal
                        (escapedRow.CopyText(0, escapedEmoji.Length))
                        escapedEmoji
                        "raw math includes the emoji"

                    let deep = String.replicate 20000 "{" + "x" + String.replicate 20000 "}"

                    Expect.stringContains
                        (TranscriptMath.render deep)
                        (String.replicate 10000 "{")
                        "deep groups fall back literally"

                    let broken = String.replicate 20000 "\\frac{"

                    Expect.equal
                        (TranscriptMath.render broken)
                        broken
                        "unclosed nested arguments retain the full source"

                    let zero = "$\u200B$ and $\\!$"
                    let view = state 80 4 [ entry "zero" zero ]

                    let cells =
                        view.Rows[0].cells
                        |> Array.filter (fun cell -> (cell.emphasis &&& InlineStyle.Math = InlineStyle.Math))

                    Expect.equal
                        (cells |> Array.map _.text)
                        [| " "; " " |]
                        "zero-width results get a visible-width cell"

                    for cell in view.Rows[0].cells do
                        Expect.equal
                            cell.width
                            (max 1 (Galatea.Terminal.TextWidth.measure cell.text))
                            "CellBuffer width invariant"
                testCase "streaming all five Markdown features matches fresh rows and leaves unfinished math mutable"
                <| fun () ->
                    let before =
                        "Start\n\n---\n\n- [ ] task\n- [X] done\n\n> [!TIP]\n> body $a_1$ and $b_2$\n\n"
                        + "| **Name**<br> $x_2$ | Value |\n| --- | --- |\n| `<br>` | A<BR/>B |"
                        + "\n\nClosed \\([0,1]\\).\n\n\\[\n\\sqrt[3]{x}\n\\]\n\n"

                    let stream text =
                        { entry "stream" text with
                            kind = AssistantMessage
                            complete = false
                        }

                    let snapshot (view: TranscriptState) =
                        view.Rows
                        |> Array.map (fun row ->
                            row.style, row.sourceStart, row.sourceEnd, row.hardBreakAfter, row.horizontal, row.cells)

                    let allLines (prepared: PreparedTranscriptLines) =
                        List.rev (prepared.tail :: prepared.finalized) |> Array.concat

                    for opener, closer in [ "$$", "$$"; "\\[", "\\]"; "```math", "```" ] do
                        let unfinished = before + opener + "\n\\frac{a}{b}\n\n**still raw**"
                        let source = unfinished + "\n" + closer + "\n\nTail\n\nNext\n"
                        let openEntry = stream unfinished
                        let openPrepared = TranscriptMarkdown.prepareEntry None openEntry

                        Expect.equal
                            openPrepared.prefixEnd
                            before.Length
                            "safe task, alert, table, and math blocks can be cached"

                        let openRows = (state 27 40 [ openEntry ]).Rows

                        Expect.equal
                            (openRows[openRows.Length - 1].text.TrimStart())
                            "**still raw**"
                            "unfinished math is readable"

                        for chunk in [ 1; 7 ] do
                            let mutable view = state 27 40 [ stream "" ]
                            let mutable cached = None
                            let mutable length = 0

                            while length < source.Length do
                                length <- min source.Length (length + chunk)
                                let text = source.Substring(0, length)
                                let current = stream text
                                let prepared = TranscriptMarkdown.prepareEntry cached current
                                let fresh = TranscriptMarkdown.prepareEntry None current
                                Expect.equal (allLines prepared) (allLines fresh) ("prepared rows for " + text)

                                if length >= before.Length && length <= unfinished.Length then
                                    Expect.isTrue (prepared.prefixEnd <= before.Length) "open math cannot be finalized"

                                cached <- Some(current, prepared)
                                view <- view.SetEntries [ current ]

                                Expect.equal
                                    (snapshot view)
                                    (snapshot (state 27 40 [ current ]))
                                    ("laid-out rows for " + text)

                            let final = { stream source with complete = true }
                            view <- view.SetEntries [ final ]

                            Expect.equal
                                (snapshot view)
                                (snapshot (state 27 40 [ final ]))
                                "completion keeps the fresh layout"
                testCase "table AST keeps escaped and code pipes inside their cells"
                <| fun _ ->
                    let source = "| **A** | B |\n| --- | --- |\n| x\\|y | `a|b` |"
                    let mutable view = state 80 6 [ entry "table" source ]
                    Expect.equal view.Rows.Length 3 "header divider replaces raw delimiter syntax"
                    Expect.equal view.Rows[1].style TableDivider "divider separates header from body"
                    Expect.stringContains view.Rows[2].text "x|y │ a|b" "escaped and code pipes do not split cells"

                    Expect.isTrue
                        (view.Rows[0].cells
                         |> Array.exists (fun cell ->
                             cell.text = "A" && (cell.emphasis &&& InlineStyle.Strong = InlineStyle.Strong)))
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
                        [
                            "```text\n01234567界é👩‍💻tail\n```"
                            "| Name | Value |\n| --- | --- |\n| wide name | 0123456789界end |"
                        ] do
                        let mutable view = state 8 5 [ entry "wide" markdown ]
                        view <- view.MoveToStart()

                        for _ in 1..45 do
                            view <- view.MoveHorizontal(1, false)

                            let reachable =
                                [
                                    for y in 0 .. view.VisibleRows.Length - 1 do
                                        for x in 0..7 do
                                            yield view.HitTest(x, y)
                                ]

                            Expect.contains reachable view.Cursor "the reading cursor stays within the viewport"

                        view <- view.MoveToEnd()
                        view <- view.Layout(4, 5)

                        let reachable =
                            [
                                for y in 0 .. view.VisibleRows.Length - 1 do
                                    for x in 0..3 do
                                        yield view.HitTest(x, y)
                            ]

                        Expect.contains reachable view.Cursor "resize keeps the end cursor visible"
                        view <- view.Layout(100, 5)
                        Expect.equal view.HorizontalOffset 0 "a line that fits no longer hides its beginning"
                testCase "unfinished fence and terminal controls remain readable and inert"
                <| fun _ ->
                    let view =
                        state
                            40
                            5
                            [
                                { entry "stream" "```fsharp\nlet x = 1\u001b[31m" with
                                    complete = false
                                }
                            ]

                    Expect.equal view.Rows[0].text "```fsharp" "unclosed opener remains visible"
                    Expect.stringContains view.Rows[1].text "�[31m" "escape control is replaced"
                testCase "paging preserves a source anchored reading position"
                <| fun _ ->
                    let mutable view = state 8 1 [ entry "a" "first"; entry "b" "second" ]
                    view <- view.Scroll -2
                    Expect.equal view.VisibleRows[0].entryId "a" "browse earlier message"
                    view <- view.SetEntries [ entry "older" "before"; entry "a" "first"; entry "b" "second" ]
                    view <- view.Layout(8, 1)
                    Expect.equal view.VisibleRows[0].entryId "a" "prepended page does not jump the reader"
                testCase "short reasoning retains all source lines in either disclosure state"
                <| fun _ ->
                    let item =
                        { entry "reason" "hidden" with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Reasoning"
                            expanded = false
                        }

                    let mutable view = state 30 5 [ item ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "▸ Reasoning ✓"; "┆ hidden" |]
                        "completed short reasoning stays visible"

                    Expect.equal (view.HitDisclosure(0, 0)) (Some "reason") "folded reasoning exposes disclosure"
                    view <- view.SetEntries [ { item with expanded = true } ]
                    view <- view.Layout(30, 5)

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "▾ Reasoning ✓"; "┆ hidden" |]
                        "expansion reveals the trace body"

                    Expect.equal
                        (view.Rows[0].cells |> Array.map _.sourceStart |> Array.toList)
                        [ -1; -1; 0; 1; 2; 3; 4; 5; 6; 7; 8; -1; -1 ]
                        "header text stays selectable after the disclosure marker"
                testCase "tool and reasoning retain three preview rows across completion and failure"
                <| fun _ ->
                    for kind in [ Tool; Reasoning ] do
                        let lines count =
                            [ 1..count ] |> List.map (sprintf "line%02d") |> String.concat "\n"

                        let detail count status expanded =
                            { entry "detail" (lines count) with
                                kind = kind
                                summary = TranscriptPresentation.label "Detail" status
                                state = status
                                complete = status <> Galatea.Tui.ItemState.Streaming
                                expanded = expanded
                            }

                        let active = detail 6 Galatea.Tui.ItemState.Streaming false
                        let initial = state 80 25 [ active ]

                        for count in 0..6 do
                            let view = state 80 25 [ detail count Galatea.Tui.ItemState.Streaming false ]

                            Expect.equal
                                view.Rows.Length
                                (1 + min 3 count)
                                "only the first three body rows grow the layout"

                        for status in [ Galatea.Tui.ItemState.Complete; Galatea.Tui.ItemState.Failed ] do
                            let settled = initial.SetEntries [ detail 6 status false ]
                            Expect.equal settled.Rows.Length 4 "settlement keeps the same height"

                            Expect.equal
                                (settled.Rows[1..] |> Array.map _.text)
                                (initial.Rows[1..] |> Array.map _.text)
                                "settlement preserves the tail"

                            Expect.stringContains settled.Rows[0].text "… 3" "the title counts skipped lines"

                            Expect.stringContains
                                settled.Rows[1].text
                                "line04"
                                "preview starts at the third-to-last row"

                            Expect.stringContains settled.Rows[3].text "line06" "preview ends at the latest row"
                            Expect.equal (settled.HitDisclosure(79, 0)) (Some "detail") "title includes trailing space"

                            Expect.equal
                                (settled.HitDisclosure(79, 2))
                                (Some "detail")
                                "preview includes trailing space"

                            let expanded = settled.SetEntries [ detail 6 status true ]
                            Expect.equal expanded.Rows.Length 7 "explicit expansion shows all source lines"
                            Expect.stringContains expanded.Rows[0].text "▾" "expanded marker"
                            Expect.stringContains expanded.Rows[1].text "line01" "expansion reaches earlier source"

                        let failed = state 13 8 [ detail 6 Galatea.Tui.ItemState.Failed false ]
                        Expect.stringContains failed.Rows[0].text "failed" "narrow titles preserve the error badge"

                        Expect.equal
                            (failed.Rows |> Array.filter (fun row -> row.style = DetailHeader)).Length
                            1
                            "narrow title never wraps"
                testCase "preview limit counts wrapped rows and retains source across stream append"
                <| fun _ ->
                    // One plain paragraph crosses the preview limit as it grows.
                    let lines count = String.replicate count "abcd" + "cd"

                    let item =
                        { entry "tool" (lines 2) with
                            kind = Tool
                            summary = { parts = [ ActionPart, "Run" ] }
                            complete = false
                            expanded = false
                        }

                    let short = state 6 25 [ item ]
                    Expect.equal short.Rows.Length 4 "wrapped body is bounded to three rows"
                    Expect.equal (short.HitDisclosure(0, 0)) (Some "tool") "narrow title is clickable"

                    let preview = short.SetEntries [ { item with text = lines 3 } ]
                    Expect.equal preview.Rows.Length 4 "a growing wrapped preview keeps the same height"
                    Expect.stringContains preview.Rows[0].text "…" "narrow title shows truncation"
                    Expect.equal preview.Rows[3].text "┆ cd" "latest wrapped tail row remains visible"

                    let describe (view: TranscriptState) =
                        view.Rows
                        |> Array.map (fun row -> row.text, row.style, row.sourceStart, row.sourceEnd)

                    Expect.equal
                        (describe preview)
                        (describe (state 6 25 [ { item with text = lines 3 } ]))
                        "crossing the preview boundary matches a fresh layout"

                    let appended = preview.SetEntries [ { item with text = lines 4 } ]
                    Expect.equal appended.Rows.Length 4 "rolling window stays bounded across appends"
                    Expect.equal appended.Rows[3].text "┆ cd" "append keeps the newest tail row visible"

                    Expect.equal
                        (describe appended)
                        (describe (state 6 25 [ { item with text = lines 4 } ]))
                        "later streamed appends match a fresh layout"

                    let expanded =
                        appended.SetEntries
                            [
                                { item with
                                    text = lines 4
                                    expanded = true
                                }
                            ]

                    Expect.equal (Array.last expanded.Rows).text "┆ cd" "manual expansion reaches the full wrapped body"

                    Expect.equal
                        (expanded.Rows
                         |> Array.filter (fun row -> row.text.StartsWith("┆ ", System.StringComparison.Ordinal)))
                            .Length
                        5
                        "all five wrapped body rows remain visible"

                    let collapsed =
                        expanded.SetEntries
                            [
                                { item with
                                    text = lines 4
                                    expanded = false
                                }
                            ]

                    Expect.equal collapsed.Rows.Length 4 "collapsing returns to the rolling window"
                testCase "dragging right across a reasoning summary selects its own text"
                <| fun _ ->
                    let item =
                        { entry "reason" ([ 1..21 ] |> List.map (sprintf "line%d") |> String.concat "\n") with
                            kind = Reasoning
                            summary = TranscriptSummary.plain "Reasoning"
                            expanded = false
                        }

                    let view = (state 90 5 [ item ]).MoveToStart()
                    Expect.equal (view.HitDisclosure(10, 0)) (Some "reason") "the title row belongs to the block"
                    Expect.equal (view.HitDisclosure(0, 0)) (Some "reason") "disclosure has its own hit target"
                    Expect.equal (view.HitTest(0, 0)) None "disclosure is not text"

                    Expect.equal
                        (view.HitTestAfter(2, 0))
                        (Some(TranscriptPosition.Summary(position "reason" 1)))
                        "rightward drag moves within the summary"
                testCase "summary selection is independent of a changed body"
                <| fun _ ->
                    let item =
                        { entry "tool" "hidden body" with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                            expanded = false
                        }

                    let view = state 40 5 [ item ]

                    let summary offset =
                        TranscriptPosition.Summary(position "tool" offset)

                    let selected = view.BeginSelectionAt(summary 0).ExtendSelectionAt(summary 4)
                    Expect.equal selected.SelectedText "Read" "summary has its own copy range"

                    Expect.isNone
                        (selected.SetEntries
                            [
                                { item with
                                    summary = TranscriptSummary.plain "Search source"
                                }
                            ])
                            .Selection
                        "changed selected summary clears"

                    let expanded = { item with expanded = true }

                    let body =
                        state 40 5 [ expanded ]
                        |> fun view -> view.BeginSelection(position "tool" 0).ExtendSelection(position "tool" 6)

                    let relabelled =
                        body.SetEntries
                            [
                                { expanded with
                                    summary = TranscriptSummary.plain "Search source"
                                }
                            ]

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
                            Galatea.Tui.ItemState.Refused

                    let item =
                        { entry "tool" "retained private result" with
                            kind = Tool
                            summary = label
                            state = Galatea.Tui.ItemState.Refused
                            expanded = false
                        }

                    let narrow = state 40 4 [ item ]
                    Expect.equal narrow.Rows.Length 2 "short tool output follows the summary"

                    let visible =
                        narrow.Rows[0].cells
                        |> Array.filter (fun cell -> cell.sourceStart >= 0)
                        |> Array.toList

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
                            state = Galatea.Tui.ItemState.Streaming
                            complete = false
                            expanded = false
                        }

                    let tool =
                        { entry "tool" (lines "result") with
                            kind = Tool
                            summary = TranscriptSummary.plain "Read source"
                            state = Galatea.Tui.ItemState.Streaming
                            complete = false
                            expanded = false
                        }

                    let reply = entry "reply" "answer"
                    let view = state 40 50 [ reason; tool; reply ]

                    let selected =
                        view
                            .BeginSelectionAt(TranscriptPosition.Summary(position "reason" 0))
                            .ExtendSelectionAt(TranscriptPosition.Text(position "reply" 3))

                    let tailThree prefix =
                        [ 19..21 ] |> List.map (sprintf "%s%02d" prefix) |> String.concat "\n"

                    let expected =
                        "Reasoning\n\n"
                        + tailThree "reason"
                        + "\n\nRead source\n\n"
                        + tailThree "result"
                        + "\n\nans"

                    Expect.equal selected.SelectedText expected "copy contains only rendered rolling-window source"

                    Expect.equal
                        (selectedSource selected)
                        (String.concat "\n\n" [ tailThree "reason"; tailThree "result"; "ans" ])
                        "the selected body ranges exclude hidden output"

                    Expect.isFalse (selected.SelectedText.Contains "reason01") "omitted earlier reasoning is excluded"
                    Expect.isFalse (selected.SelectedText.Contains "result01") "omitted earlier result is excluded"

                    let expanded =
                        selected.SetEntries [ { reason with expanded = true }; { tool with expanded = true }; reply ]

                    Expect.equal expanded.SelectedText expected "later expansion cannot add hidden source"
                testCase "user divider and shell omissions never enter copied source"
                <| fun _ ->
                    let user =
                        { entry "user" "**literal**\nnext" with
                            kind = UserMessage
                        }

                    let message = state 30 5 [ user ]

                    Expect.equal
                        (message.Rows |> Array.map _.text)
                        [|
                            String.replicate 30 "─"
                            "▐ **literal**"
                            "▐ next"
                            String.replicate 30 "─"
                        |]
                        "user source stays literal"

                    Expect.equal
                        (message.Rows |> Array.map _.style)
                        [| UserDivider; Prose; Prose; UserDivider |]
                        "dividers surround the source rows"

                    Expect.all
                        [
                            yield! message.Rows[1].cells |> Array.take 2
                            yield! message.Rows[2].cells |> Array.take 2
                        ]
                        (fun cell -> cell.sourceStart = -1 && cell.sourceEnd = -1)
                        "the indent has no source characters"

                    Expect.equal
                        (select message (position "user" 0) (position "user" user.text.Length)).SelectedText
                        user.text
                        "divider stays out of copy"

                    let wrapped = state 6 8 [ { user with text = "abcdefg\nnext" } ]

                    Expect.equal
                        (wrapped.Rows |> Array.map _.text)
                        [| "──────"; "▐ abcd"; "▐ efg"; "▐ next"; "──────" |]
                        "hard and soft continuations share the indent"

                    Expect.equal
                        (wrapped.HitTest(0, 1))
                        (Some(TranscriptPosition.Text(position "user" 0)))
                        "the left margin anchors to the start of the row"

                    Expect.all
                        (wrapped.Rows[1].cells |> Array.take 2)
                        (fun cell -> cell.sourceStart = -1 && cell.sourceEnd = -1)
                        "indent cells remain synthetic decoration"

                    Expect.equal
                        (wrapped.HitTest(2, 2))
                        (Some(TranscriptPosition.Text(position "user" 4)))
                        "wrapped source keeps its offset"

                    let narrow = state 3 8 [ { user with text = "abcd" } ]

                    Expect.equal
                        (narrow.Rows |> Array.map _.text)
                        [| "───"; "abc"; "d"; "───" |]
                        "narrow rows keep the full divider"

                    Expect.equal
                        (select narrow (position "user" 0) (position "user" 4)).SelectedText
                        "abcd"
                        "narrow copying still reads only source"

                    for line in [ 0; 4 ] do
                        Expect.isNone (wrapped.HitTest(4, line)) "divider has no text hit"
                        Expect.isNone (wrapped.HitTestAfter(4, line)) "divider has no selection endpoint"

                    let withReply = state 30 8 [ user; entry "reply" "answer" ]
                    let lastUserLine = withReply.MoveToStart().MoveCursor(1, false)

                    Expect.equal
                        (lastUserLine.MoveCursor(1, false)).Cursor
                        (Some(TranscriptPosition.Text(position "reply" 0)))
                        "Down skips the divider"

                    Expect.equal
                        (select withReply (position "user" 0) (position "reply" 6)).SelectedText
                        (user.text + "\n\nanswer")
                        "copy across the divider joins only message source"

                    let output = [ 1..12 ] |> List.map (sprintf "line%d") |> String.concat "\n"

                    let shell =
                        { entry "shell" output with
                            kind = Shell
                            summary = TranscriptSummary.plain "User shell · printf"
                            expanded = false
                        }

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
                            state = Galatea.Tui.ItemState.Running
                        }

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
                            [
                                { entry "first" "alpha" with
                                    summary = TranscriptSummary.plain "You"
                                }
                                { entry "second" "omega" with
                                    summary = TranscriptSummary.plain "Assistant"
                                }
                            ]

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
                            expanded = false
                        }

                    let mutable view =
                        state 80 1 [ entry "before" "earlier"; folded; entry "after" "later" ]

                    view <- view.Reveal "tool"

                    Expect.equal
                        view.VisibleRows[0].text
                        "▸ Read · src/Auth.fs · 21 lines … 18 ✓"
                        "revealed preview row"

                    view <-
                        view.SetEntries
                            [
                                entry "before" "earlier"
                                { folded with expanded = true }
                                entry "after" "later"
                            ]

                    Expect.equal
                        view.VisibleRows[0].text
                        "▾ Read · src/Auth.fs · 21 lines ✓"
                        "expansion keeps header at its row"

                    view <- view.Scroll 1
                    Expect.equal view.VisibleRows[0].text "┆ line01" "reader can inspect source"
                    view <- view.SetEntries [ entry "before" "earlier"; folded; entry "after" "later" ]

                    Expect.equal
                        view.VisibleRows[0].text
                        "▸ Read · src/Auth.fs · 21 lines … 18 ✓"
                        "collapse keeps the folded entry header in view"

                    Expect.equal
                        (view.Rows |> Array.filter (fun row -> row.entryId = "tool" && row.text <> "")).Length
                        4
                        "collapsed completed detail shows three body rows"
                testCase "scroll to entry retains its target across viewport shrink and reflow without a cursor"
                <| fun () ->
                    let entries =
                        [
                            for index in 1..12 ->
                                { entry (string<int> index) (sprintf "Prompt %d" index) with
                                    kind = TranscriptKind.UserMessage
                                }
                        ]

                    let original = state 80 20 entries
                    let target = "12"

                    let index =
                        original.Rows
                        |> Array.findIndex (fun row -> row.entryId = target && row.sourceStart >= 0)

                    Expect.isGreaterThan index (original.Rows.Length - 20) "target is below the full-height latest top"

                    let scrolled = original.ScrollToEntry target

                    for width, height in [ 80, 5; 12, 4; 80, 20; 80, 3 ] do
                        let shown = scrolled.Layout(width, height)

                        Expect.isTrue
                            (shown.VisibleRows
                             |> Array.exists (fun row -> row.entryId = target && row.sourceStart >= 0))
                            "the target text remains above the bottom edge"

                        Expect.isNone shown.Cursor "scrolling does not create a text cursor"
                        Expect.isFalse shown.Follow "the target remains anchored through later layouts"

                    let cursor = TranscriptPosition.Text(position "1" 0)
                    let browsed = original.SetCursor(cursor).ScrollToEntry(target).Layout(80, 5)
                    Expect.equal browsed.Cursor (Some cursor) "an existing text cursor stays unchanged"

                testCase "scroll restoration retains manual source anchors after prepending history"
                <| fun () ->
                    let entries =
                        [ for index in 1..12 -> entry (string<int> index) (sprintf "Answer %d" index) ]

                    let original = (state 40 4 entries).Scroll(-8)
                    let saved = original.ScrollState()

                    let restored =
                        original
                            .ScrollToEntry("1")
                            .SetEntries(entry "older" "Earlier history" :: entries)
                            .RestoreScroll(saved)

                    Expect.equal
                        restored.VisibleRows[0].entryId
                        original.VisibleRows[0].entryId
                        "the same source returns"

                    Expect.isFalse restored.Follow "manual browsing stays manual"
                    Expect.isNone restored.Cursor "restoration does not create a cursor"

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
                    Expect.equal (selectedSource restored) "lpha\n\n**bold**\n\nom" "bookmark restores source content"

                    Expect.equal
                        (Map.find "b" (selectedBodyRanges restored |> Map.ofList))
                        (0, 8)
                        "bookmark restores the old interior end"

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
                    Expect.isTrue view.Follow "follow mode restored"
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
            "copy presentation/unit"
            [
                testCase "selection and code-block copying strip gutters and diff prefixes only in code"
                <| fun () ->
                    for language, body, expected in
                        [
                            "fs", "  12 │ let x = 1\n  13 │ -value", "let x = 1\n-value"
                            "fs", "    12\tlet x = 1\n    13\t-value", "let x = 1\n-value"
                            "fs", "42 | flags", "42 | flags"
                            "diff", "+added\n-removed\n context", "added\nremoved\ncontext"
                        ] do
                        let source = "```" + language + "\n" + body + "\n```"
                        let start = source.IndexOf('\n') + 1

                        let reader =
                            TranscriptState()
                                .SetEntries(
                                    [
                                        { textEntry source with
                                            state = ItemState.Complete
                                            complete = true
                                        }
                                    ]
                                )
                                .Layout(80, 20)

                        let selected =
                            reader
                                .BeginSelection({ entryId = "body"; offset = start })
                                .ExtendSelection(
                                    {
                                        entryId = "body"
                                        offset = start + body.Length
                                    }
                                )

                        Expect.equal
                            selected.SelectedText
                            expected
                            "source-aware selection excludes only presentation prefixes"

                        Expect.equal selected.CodeBlockAtCursor (Some expected) "copy-code uses the same clean contract"

                        let header =
                            reader.VisibleRows |> Array.findIndex (fun row -> row.style = CodeHeader)

                        Expect.equal
                            (reader.CopyCodeAtHeader header)
                            (Some expected)
                            "the header copies the exact block"
            ]


let tests = testList "transcript" (existingTests @ [ Presentation.tests ])
