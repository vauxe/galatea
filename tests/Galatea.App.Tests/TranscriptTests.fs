module Galatea.App.TranscriptTests

open Expecto
open Galatea.Tui

let private entry id text =
    { id = id
      kind = Message
      label = ""
      text = text
      state = "complete"
      target = None
      complete = true
      expanded = true }

let private state width height entries =
    let view = TranscriptState()
    view.SetEntries entries
    view.Layout(width, height)
    view

let private select (view: TranscriptState) first last =
    view.BeginSelection first
    view.ExtendSelection last

let tests =
    testList
        "transcript"
        [ testList
              "unit"
              [ testCase "file readers preserve literal source and selection through resize"
                <| fun _ ->
                    let text = "# source **not emphasis**\nlet value_name = \"中文\""
                    let view = state 12 8 [ { entry "file" text with kind = Source } ]

                    select
                        view
                        { entryId = "file"; offset = 0 }
                        { entryId = "file"
                          offset = text.Length }

                    Expect.equal view.SelectedText text "file text is not parsed as Markdown"
                    view.Layout(60, 12)
                    Expect.equal view.SelectedText text "source selection survives resizing"
                testCase "tool outcome badges preserve failures and uncertainty states"
                <| fun _ ->
                    let states = [ "failed"; "waiting"; "retry"; "unknown"; "refused"; "indeterminate" ]

                    for value in states do
                        let policy = TranscriptPresentation.statePolicy value
                        Expect.equal policy.badge (Some value) (value + " stays visible")
                        Expect.isTrue policy.needsAttention (value + " needs attention")

                    Expect.equal
                        (TranscriptPresentation.label "open · access denied" "refused")
                        "open · access denied · refused"
                        "refused state is shown beside tool detail"

                    Expect.equal
                        (TranscriptPresentation.label "open · outcome unclear" "indeterminate")
                        "open · outcome unclear · indeterminate"
                        "indeterminate state is shown beside tool detail"

                    let unfamiliar = TranscriptPresentation.statePolicy "future-state"
                    Expect.equal unfamiliar.badge (Some "future-state") "unrecognized states stay visible"
                    Expect.isTrue unfamiliar.needsAttention "unrecognized states need attention"
                testCase "local delivery labels do not duplicate their status"
                <| fun _ ->
                    Expect.equal
                        (TranscriptPresentation.label "You · sending" "sending")
                        "You · sending"
                        "one sending indicator"

                    Expect.equal
                        (TranscriptPresentation.label "User shell · sharing" "sharing")
                        "User shell · sharing"
                        "one sharing indicator"

                    Expect.isTrue (TranscriptPresentation.statePolicy "sending").active "admission remains provisional"
                testCase "folded read groups use structured target and outcome state"
                <| fun _ ->
                    let reads =
                        [ { entry "open-call" "outside permitted scope" with
                              kind = Tool
                              label = TranscriptPresentation.label "Reading source" "refused"
                              state = "refused"
                              target = Some "open" }
                          { entry "search-call" "search outcome could not be confirmed" with
                              kind = Tool
                              label = TranscriptPresentation.label "Searching index" "indeterminate"
                              state = "indeterminate"
                              target = Some "search" } ]

                    let folded = TranscriptPresentation.groupReadTools Set.empty None reads
                    Expect.equal folded.Length 1 "two consecutive reads fold under one header"
                    Expect.equal folded[0].id "group:open-call" "group has a stable ID"

                    Expect.equal
                        folded[0].label
                        "2 reads and searches · needs attention"
                        "refused and indeterminate outcomes remain visible on the folded group"

                    let expanded =
                        TranscriptPresentation.groupReadTools (Set.singleton "group:open-call") None reads

                    Expect.equal
                        (expanded |> List.map _.id)
                        [ "group:open-call"; "open-call"; "search-call" ]
                        "expanding reveals both detailed entries"
                testCase "soft wrapping keeps source offsets and copies without inserted newline"
                <| fun _ ->
                    let view = state 3 5 [ entry "one" "abcdef" ]
                    Expect.equal (view.Rows |> Array.map _.text) [| "abc"; "def" |] "wrapped rows"
                    Expect.equal (view.HitTest(1, 1)) (Some { entryId = "one"; offset = 4 }) "second row maps to source"
                    select view { entryId = "one"; offset = 1 } { entryId = "one"; offset = 5 }
                    Expect.equal view.SelectedText "bcde" "copy contains no display newline"
                testCase "wide and combining graphemes do not split at a terminal column"
                <| fun _ ->
                    let view = state 3 5 [ entry "one" "界e\u0301x" ]
                    Expect.equal (view.Rows |> Array.map _.text) [| "界é"; "x" |] "display columns determine wrap"

                    Expect.equal
                        (view.HitTest(1, 0))
                        (Some { entryId = "one"; offset = 0 })
                        "second wide cell maps to same cluster"

                    select view { entryId = "one"; offset = 2 } { entryId = "one"; offset = 3 }
                    Expect.equal view.SelectedText "é" "partial combining cluster expands to whole glyph"
                testCase "prose wraps at spaces without changing copied whitespace or source positions"
                <| fun _ ->
                    let text = "Keep  the current session.\nNext line."
                    let view = state 16 12 [ entry "prose" text ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "Keep  the "; "current session."; "Next line." |]
                        "whole words move to the next row"

                    select
                        view
                        { entryId = "prose"; offset = 0 }
                        { entryId = "prose"
                          offset = text.Length }

                    Expect.equal view.SelectedText text "soft breaks preserve spaces and hard breaks"
                    view.Layout(9, 12)
                    Expect.equal view.SelectedText text "reflow preserves the same copied text"
                    let mixed = "界界 abcdefghij"
                    let view = state 5 12 [ entry "mixed" mixed ]

                    Expect.isTrue
                        (view.Rows |> Array.forall (fun row -> row.cells |> List.sumBy _.width <= 5))
                        "wide graphemes and long words respect the available width"

                    select
                        view
                        { entryId = "mixed"; offset = 0 }
                        { entryId = "mixed"
                          offset = mixed.Length }

                    Expect.equal view.SelectedText mixed "fallback wrapping keeps all source text"
                testCase "selection survives append and reflow under a stable entry ID"
                <| fun _ ->
                    let view = state 5 3 [ entry "stream" "hello" ]
                    select view { entryId = "stream"; offset = 0 } { entryId = "stream"; offset = 5 }

                    view.SetEntries
                        [ { entry "stream" "hello world" with
                              complete = false } ]

                    view.Layout(3, 3)
                    Expect.equal view.SelectedText "hello" "new characters do not extend selection"

                    Expect.equal
                        view.Selection
                        (Some({ entryId = "stream"; offset = 0 }, { entryId = "stream"; offset = 5 }))
                        "source positions stay fixed"
                testCase "a joined emoji completed across deltas stays whole in a prior selection"
                <| fun _ ->
                    let view =
                        state
                            8
                            4
                            [ { entry "stream" "👩" with
                                  complete = false } ]

                    select view { entryId = "stream"; offset = 0 } { entryId = "stream"; offset = 2 }

                    view.SetEntries
                        [ { entry "stream" "👩‍💻 next" with
                              complete = false } ]

                    view.Layout(8, 4)
                    Expect.equal view.SelectedText "👩‍💻" "new code points complete selected grapheme"
                testCase "copy across messages uses one blank separator"
                <| fun _ ->
                    let view = state 30 10 [ entry "a" "one"; entry "b" "two" ]
                    select view { entryId = "a"; offset = 1 } { entryId = "b"; offset = 2 }
                    Expect.equal view.SelectedText "ne\n\ntw" "separate selected messages"
                testCase "display spacing and folded markers do not enter copied source"
                <| fun _ ->
                    let user =
                        { entry "user" "alpha" with
                            label = "You" }

                    let read =
                        { entry "read" "hidden" with
                            kind = Tool
                            label = "Read source"
                            expanded = false }

                    let run =
                        { entry "run" "unshown" with
                            kind = Tool
                            label = "Run tests"
                            expanded = false }

                    let assistant =
                        { entry "assistant" "omega" with
                            label = "Assistant" }

                    let view = state 30 12 [ entry "plain" "preface"; user; read; run; assistant ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "preface"
                           "You"
                           "alpha"
                           ""
                           "▸ Read source"
                           "▸ Run tests"
                           ""
                           "Assistant"
                           "omega" |]
                        "only adjacent labelled blocks are spaced, and consecutive tools stay together"

                    select view { entryId = "user"; offset = 1 } { entryId = "assistant"; offset = 3 }
                    Expect.equal view.SelectedText "lpha\n\nome" "collapsed tool text and display marks are not copied"
                    view.Layout(16, 12)
                    Expect.equal view.SelectedText "lpha\n\nome" "selection remains source anchored after resize"
                    view.SetEntries [ entry "plain" "preface"; user; { read with expanded = true }; run; assistant ]
                    view.Layout(16, 12)
                    Expect.equal view.Rows[4].text "▾ Read source" "expansion updates the display marker"
                    Expect.equal view.SelectedText "lpha\n\nhidden\n\nome" "expanded source copies without its marker"
                testCase "complete Markdown hides syntax while incomplete source stays visible"
                <| fun _ ->
                    let view = state 30 10 [ entry "a" "**bold** [site](https://example.org) $x^2$" ]
                    Expect.equal view.Rows[0].text "bold site $x^2$" "rendered prose keeps literal formula"

                    let unfinished =
                        state
                            30
                            10
                            [ { entry "b" "**bold [site](" with
                                  complete = false } ]

                    Expect.stringContains unfinished.Rows[0].text "**bold" "unfinished emphasis is readable"
                    Expect.stringContains unfinished.Rows[0].text "[site](" "unfinished link is readable"
                testCase "source change clears a touching selection"
                <| fun _ ->
                    let view = state 20 5 [ entry "a" "abc" ]
                    select view { entryId = "a"; offset = 1 } { entryId = "a"; offset = 3 }
                    view.SetEntries [ entry "a" "axc" ]
                    Expect.isNone view.Selection "selection must not silently move onto changed text"
                testCase "table columns align and copy omits visual padding"
                <| fun _ ->
                    let markdown = "| Name | Value |\n| --- | --- |\n| A | longer |"
                    let view = state 40 5 [ entry "table" markdown ]
                    let rows = view.Rows |> Array.map _.text
                    Expect.equal rows.Length 2 "delimiter row is presentation syntax"
                    Expect.equal (rows[0].IndexOf('│')) (rows[1].IndexOf('│')) "same column boundary"

                    select
                        view
                        { entryId = "table"; offset = 0 }
                        { entryId = "table"
                          offset = markdown.Length }

                    Expect.equal
                        view.SelectedText
                        "Name\tValue\nA\tlonger"
                        "visual padding and borders do not enter copy"
                testCase "code keeps indentation and permits horizontal movement"
                <| fun _ ->
                    let markdown = "```fsharp\n    let number = 42\n```"
                    let view = state 8 5 [ entry "code" markdown ]

                    Expect.equal
                        (view.Rows |> Array.map _.text)
                        [| "    let number = 42" |]
                        "fence is hidden, code remains unwrapped"

                    view.MoveToStart()

                    for _ in 1..12 do
                        view.MoveHorizontal(1, true)

                    Expect.isGreaterThan view.HorizontalOffset 0 "reader movement brings offscreen code into view"
                    Expect.equal view.SelectedText "    let numb" "scrolling does not change source selection"
                    view.MoveToStart()
                    Expect.equal view.HorizontalOffset 0 "returning to the start restores the left edge"
                testCase "first Shift Right selects the first source character"
                <| fun _ ->
                    let view = state 8 5 [ entry "text" "hello" ]
                    view.MoveHorizontal(1, true)
                    Expect.equal view.SelectedText "h" "the first arrow press moves and extends selection"
                testCase "wide graphemes and table cells stay reachable after movement and resize"
                <| fun _ ->
                    for markdown in
                        [ "```text\n01234567界é👩‍💻tail\n```"
                          "| Name | Value |\n| --- | --- |\n| wide name | 0123456789界end |" ] do
                        let view = state 8 5 [ entry "wide" markdown ]
                        view.MoveToStart()

                        for _ in 1..45 do
                            view.MoveHorizontal(1, false)

                            let reachable =
                                [ for y in 0 .. view.VisibleRows.Length - 1 do
                                      for x in 0..7 do
                                          yield view.HitTest(x, y) ]

                            Expect.contains reachable view.Cursor "the reading cursor stays within the viewport"

                        view.MoveToEnd()
                        view.Layout(4, 5)

                        let reachable =
                            [ for y in 0 .. view.VisibleRows.Length - 1 do
                                  for x in 0..3 do
                                      yield view.HitTest(x, y) ]

                        Expect.contains reachable view.Cursor "resize keeps the end cursor visible"
                        view.Layout(100, 5)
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
                    let view = state 8 1 [ entry "a" "first"; entry "b" "second" ]
                    view.Scroll -1
                    Expect.equal view.VisibleRows[0].entryId "a" "browse earlier message"
                    view.SetEntries [ entry "older" "before"; entry "a" "first"; entry "b" "second" ]
                    view.Layout(8, 1)
                    Expect.equal view.VisibleRows[0].entryId "a" "prepended page does not jump the reader"
                testCase "folded reasoning has a stable expandable header"
                <| fun _ ->
                    let item =
                        { entry "reason" "hidden" with
                            kind = Reasoning
                            label = "Reasoning"
                            expanded = false }

                    let view = state 30 5 [ item ]
                    Expect.equal (view.Rows |> Array.map _.text) [| "▸ Reasoning" |] "collapsed details"
                    view.SetEntries [ { item with expanded = true } ]
                    view.Layout(30, 5)
                    Expect.equal (view.Rows |> Array.map _.text) [| "▾ Reasoning"; "hidden" |] "expanded details"

                    Expect.all
                        view.Rows[0].cells
                        (fun cell -> cell.sourceStart = -1 && cell.sourceEnd = -1)
                        "every label cell stays outside the selectable source text"
                testCase "bookmark restores source anchored reading and selection after resize"
                <| fun _ ->
                    let view = state 4 2 [ entry "a" "abcdef"; entry "b" "tail" ]
                    view.Scroll -1
                    select view { entryId = "a"; offset = 1 } { entryId = "a"; offset = 3 }
                    let saved = view.Bookmark()
                    Expect.isTrue (view.Reveal "b") "temporary search jump"
                    view.ClearSelection()
                    view.SetEntries [ entry "older" "before"; entry "a" "abcdef"; entry "b" "tail" ]
                    view.Layout(3, 2)
                    view.RestoreBookmark saved
                    Expect.equal view.VisibleRows[0].entryId "a" "reader returns to same source entry"
                    Expect.equal view.SelectedText "bc" "selection survives temporary jump"
                    Expect.isFalse view.Follow "reader remains in browse mode"
                testCase "following bookmark returns to the current latest row"
                <| fun _ ->
                    let view = state 10 1 [ entry "a" "first" ]
                    let saved = view.Bookmark()
                    view.SetEntries [ entry "a" "first"; entry "b" "new" ]
                    view.MoveToStart()
                    view.RestoreBookmark saved
                    Expect.equal view.VisibleRows[0].entryId "b" "follow mode includes appended row"
                    Expect.isTrue view.Follow "follow mode restored" ] ]
