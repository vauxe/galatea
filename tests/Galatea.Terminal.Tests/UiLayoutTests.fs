module Galatea.Terminal.UiLayoutTests

open System.Collections.Immutable
open System.Collections.Generic
open Expecto
open Galatea.Terminal

let private draw theme width height focused element =
    let bounds =
        {
            X = 0
            Y = 0
            Width = width
            Height = height
        }

    let arranged = UiLayout.arrange UiViewState.Empty focused element bounds bounds
    let state = UiPrepare.update UiViewState.Empty arranged
    let buffer = CellBuffer(width, height)
    let focusWithin = HashSet<Arranged>(HashIdentity.Reference)

    UiDraw.draw theme state focused focusWithin ValueNone Style.Default buffer arranged
    |> ignore

    buffer

let private render theme width height focused element =
    let buffer = draw theme width height focused element

    [
        for y = 0 to height - 1 do
            buffer.RowText y
    ]

let private wrapLine line columns =
    UiLayout.wrappedLines [ line ] columns |> List.map fst

let private wrappedRows text columns =
    wrapLine [ Ui.span text Style.Default ] columns
    |> List.map (fun spans -> spans |> List.map _.Text |> String.concat "")

let private firstRow theme width height focused element =
    render theme width height focused element |> List.head

let tests =
    testList
        "ui layout"
        [
            testList
                "unit"
                [
                    testCase "a button whose focusability changes has a different pointer owner"
                    <| fun () ->
                        let bounds =
                            { Rect.Empty with
                                Width = 20
                                Height = 1
                            }

                        let arrange button =
                            UiLayout.arrange UiViewState.Empty "" (button |> Ui.key "button") bounds bounds

                        let focusable () =
                            Ui.inlineButton Style.Default "Choose" ignore |> arrange

                        let passive = Ui.inlineClickButton Style.Default "Choose" ignore |> arrange
                        let owner = focusable ()
                        Expect.isTrue (UiPointer.SameOwner(owner, focusable ())) "the same button survives a redraw"

                        Expect.isFalse
                            (UiPointer.SameOwner(owner, passive))
                            "changing only focusability invalidates capture"

                    testCase "pruning removes only the keys rejected by its predicate across all view fields"
                    <| fun () ->
                        let keep key = key = "keep"

                        let view =
                            {
                                Lists = Map.ofList [ "keep", struct (0, 2); "closed", struct (4, 5) ]
                                Scrolls = Map.ofList [ "keep", 7; "closed", 3 ]
                                ManualScrolls = Set.ofList [ "keep"; "closed" ]
                                Horizontal = Map.ofList [ "keep", 9; "closed", 6 ]
                                EditorColumns = Map.ofList [ "keep", 19; "closed", 23 ]
                                EditorSeen = Map.ofList [ "keep", struct (19, 2L, 1); "closed", struct (23, 4L, 5) ]
                            }

                        let expected =
                            {
                                Lists = Map.ofList [ "keep", struct (0, 2) ]
                                Scrolls = Map.ofList [ "keep", 7 ]
                                ManualScrolls = Set.singleton "keep"
                                Horizontal = Map.ofList [ "keep", 9 ]
                                EditorColumns = Map.ofList [ "keep", 19 ]
                                EditorSeen = Map.ofList [ "keep", struct (19, 2L, 1) ]
                            }

                        Expect.equal (view.Prune keep) expected "every view field retains its matching value"
                    testCase "border and selection markers preserve user text"
                    <| fun () ->
                        let border =
                            Ui.border
                                {
                                    Style = Style.Default
                                    FocusedStyle = None
                                    Title = ""
                                }
                                Ui.empty
                            |> Ui.fixedWidth 8
                            |> Ui.fixedHeight 3

                        Expect.equal (firstRow Theme.Plain 8 3 "" border) "╭──────╮" "normal border"

                        let list =
                            Ui.listBox
                                {
                                    Items = [ "› … literal" ] |> ImmutableArray.CreateRange
                                    StyledRanges = Map.empty
                                    SectionHeaders = Set.empty
                                    Dividers = Set.empty
                                    ActivateOnClick = true
                                    ActiveWhenUnfocused = false
                                    ViewKey = None
                                    Selected = 0
                                    OnFocus = ignore
                                    OnActivate = ignore
                                }
                            |> Ui.key "list"

                        let selectedRow = render Theme.Plain 16 1 "list" list |> List.head
                        Expect.stringEnds (selectedRow.TrimEnd()) "› … literal" "only the marker precedes user text"

                    testCase
                        "styled list labels retain their attributes and yield to indexed fills or reverse selection"
                    <| fun () ->
                        let custom =
                            Style.foreground (Indexed 3uy) |> Style.withAttributes TextAttributes.Underline

                        let list =
                            Ui.listBox
                                {
                                    Items = [ "first"; "second" ] |> ImmutableArray.CreateRange
                                    StyledRanges =
                                        Map.ofList
                                            [
                                                0, [ 0, 5, ListRangeStyle.Value custom ]
                                                1, [ 0, 6, ListRangeStyle.Value custom ]
                                            ]
                                    SectionHeaders = Set.empty
                                    Dividers = Set.empty
                                    ActivateOnClick = true
                                    ActiveWhenUnfocused = false
                                    ViewKey = None
                                    Selected = 0
                                    OnFocus = ignore
                                    OnActivate = ignore
                                }
                            |> Ui.key "list"

                        let solid = Style.foreground (Indexed 7uy) |> Style.withBackground (Indexed 4uy)

                        for selected, expected in
                            [
                                solid, solid
                                Theme.Plain.ListSelected, Theme.Plain.ListSelected
                                Style.Default, Style.withAttributes TextAttributes.Bold custom
                            ] do
                            let theme =
                                { Theme.Plain with
                                    ListSelected = selected
                                }

                            let focused = draw theme 12 2 "list" list
                            Expect.equal focused[2, 0].Style expected "focused selection"
                            Expect.equal focused[7, 1].Style custom "entire unselected label"
                            let unfocused = draw theme 12 2 "" list
                            Expect.equal unfocused[2, 0].Style custom "unfocused selection keeps its custom style"

                    testCase "styled list ranges preserve RGB selection and hover and ANSI reverse"
                    <| fun () ->
                        let segment =
                            Style.foreground (Rgb(24uy, 26uy, 28uy))
                            |> Style.withAttributes TextAttributes.Italic

                        let list =
                            Ui.listBox
                                {
                                    Items = [ "first"; "second"; "third" ] |> ImmutableArray.CreateRange
                                    StyledRanges =
                                        Map.ofList [ for row in 0..2 -> row, [ 1, 1, ListRangeStyle.Styled segment ] ]
                                    SectionHeaders = Set.empty
                                    Dividers = Set.empty
                                    ActivateOnClick = true
                                    ActiveWhenUnfocused = false
                                    ViewKey = None
                                    Selected = 0
                                    OnFocus = ignore
                                    OnActivate = ignore
                                }
                            |> Ui.key "list"

                        let highlight background attributes =
                            Style.foreground (Rgb(240uy, 240uy, 240uy))
                            |> Style.withBackground background
                            |> Style.withAttributes attributes

                        let theme =
                            { Theme.Plain with
                                ListSelected = highlight (Rgb(20uy, 22uy, 24uy)) TextAttributes.Bold
                                Hover = highlight (Rgb(30uy, 32uy, 34uy)) TextAttributes.Underline
                            }

                        let bounds = { X = 0; Y = 0; Width = 12; Height = 3 }
                        let arranged = UiLayout.arrange UiViewState.Empty "list" list bounds bounds
                        let state = UiPrepare.update UiViewState.Empty arranged
                        let buffer = CellBuffer(12, 3)
                        let focus = HashSet<Arranged>(HashIdentity.Reference)

                        UiDraw.draw theme state "list" focus (ValueSome(struct (4, 1))) Style.Default buffer arranged
                        |> ignore

                        for y, row in [ 0, theme.ListSelected; 1, theme.Hover ] do
                            let style = buffer[3, y].Style
                            Expect.equal style.Background row.Background "the range keeps the row fill"

                            Expect.equal
                                style.Attributes
                                (row.Attributes ||| segment.Attributes)
                                "both sets of attributes survive"

                            Expect.isGreaterThanOrEqual
                                (ColorPalette.contrast style.Foreground style.Background)
                                4.5
                                "the range text is readable"

                        Expect.equal buffer[3, 2].Style segment "the unhighlighted range keeps its original style"

                        let reverse = draw Theme.Plain 12 3 "list" list
                        let expected = Theme.Plain.ListSelected |> Style.withAttributes segment.Attributes

                        Expect.equal
                            reverse[3, 0].Style
                            expected
                            "the ANSI range uses the reverse row's colors and attributes"

                    testCase "empty multiline editors reserve their minimum rows and align placeholders"
                    <| fun () ->
                        let editor minimum text =
                            Ui.editor
                                {
                                    Editor = TextEditor text
                                    OnChange = ignore
                                    Prompt = "❯ "
                                    PromptStyle = Style.Default
                                    ShowPlaceholderWhenFocused = false
                                    Placeholder = "Write here"
                                    Wrap = true
                                    Multiline = true
                                    MinimumRows = minimum
                                    MaximumRows = 6
                                }

                        Expect.equal (UiMeasure.height (editor 5 "") 30) 5 "empty form text well reserves five rows"
                        Expect.equal (UiMeasure.height (editor 1 "") 30) 1 "ordinary inputs reserve one row"
                        Expect.equal (UiMeasure.height (editor 5 "a\nb\nc\nd\ne\nf\ng") 30) 6 "growth is bounded"

                        Expect.stringStarts
                            (firstRow Theme.Plain 30 5 "" (editor 5 ""))
                            "❯ Write here"
                            "placeholder shares the real input origin"

                    testCase "pages sharing a list control retain independent selection and scroll"
                    <| fun () ->
                        let spec page =
                            {
                                Items = [ for index in 0..19 -> string index ] |> ImmutableArray.CreateRange
                                StyledRanges = Map.empty
                                SectionHeaders = Set.empty
                                Dividers = Set.empty
                                ActivateOnClick = true
                                ActiveWhenUnfocused = false
                                ViewKey = Some page
                                Selected = 0
                                OnFocus = ignore
                                OnActivate = ignore
                            }

                        let prepare state spec =
                            let bounds = { X = 0; Y = 0; Width = 12; Height = 3 }
                            let list = Ui.listBox spec |> Ui.key "list"
                            UiLayout.arrange state "list" list bounds bounds |> UiPrepare.update state

                        let first = spec "first"
                        let second = spec "second"
                        let state, _ = UiViewState.Empty.MoveList("list", first, 12)
                        let state = prepare state first
                        let state, _ = state.MoveList("list", second, 4)
                        let state = prepare state second |> fun state -> prepare state first

                        Expect.equal (state.ListIndex("list", first)) 12 "return restores first selection"
                        Expect.equal (state.ListIndex("list", second)) 4 "second selection remains independent"
                        Expect.equal state.Scrolls["first"] 10 "first page scroll survives"
                        Expect.equal state.Scrolls["second"] 2 "second page scroll survives"

                    testCase "clipped and ellipsized labels preserve graphemes across style spans"
                    <| fun () ->
                        let leading =
                            { Style.Default with
                                Foreground = Rgb(10uy, 20uy, 30uy)
                            }

                        let line =
                            [
                                Ui.span "e" leading
                                Ui.span "\u0301" Theme.Plain.Accent
                                Ui.span "中xyz" Style.Default
                            ]

                        for mode, width, expected in
                            [ Clip, 3, "e\u0301中"; Ellipsis, 4, "e\u0301中…"; Ellipsis, 2, "e\u0301…" ] do
                            let element = Ui.spans mode [ line ]

                            Expect.equal
                                (firstRow Theme.Plain width 1 "" element)
                                expected
                                "cluster width and truncation stay exact"

                        let normalized = UiLayout.graphemeSpans line
                        Expect.equal normalized.Head.Text "e\u0301" "one complete grapheme"
                        Expect.equal normalized.Head.Style leading "leading span owns the grapheme style"
                        let joined = [ Ui.span "👨" leading; Ui.span "‍👩‍👧" Theme.Plain.Accent ]

                        for mode in [ Clip; Ellipsis ] do
                            Expect.equal
                                (firstRow Theme.Plain 2 1 "" (Ui.spans mode [ joined ]))
                                "👨‍👩‍👧"
                                "joined emoji fits without ellipsis"

                    testCase "ellipsis reserves one cell without splitting wide graphemes"
                    <| fun () ->
                        let text = Ui.spans Ellipsis [ [ Ui.span "中👍🏽abcd" Style.Default ] ]

                        Expect.equal (firstRow Theme.Plain 7 1 "" text) "中👍🏽ab…" "normal marker uses one cell"

                    testCase "list dividers fill the row with the border style even under the pointer"
                    <| fun () ->
                        let spec =
                            {
                                Items = [ "Session"; "Model"; ""; "Global"; "Provider" ] |> ImmutableArray.CreateRange
                                StyledRanges = Map.empty
                                SectionHeaders = set [ 0; 3 ]
                                Dividers = set [ 2 ]
                                ActivateOnClick = true
                                ActiveWhenUnfocused = false
                                ViewKey = None
                                Selected = 2
                                OnFocus = ignore
                                OnActivate = ignore
                            }

                        let bounds = { X = 0; Y = 0; Width = 16; Height = 5 }
                        let list = Ui.listBox spec |> Ui.key "list"
                        let arranged = UiLayout.arrange UiViewState.Empty "list" list bounds bounds
                        let state = UiPrepare.update UiViewState.Empty arranged

                        let theme =
                            { Theme.Plain with
                                Border = Style.foreground (Indexed 3uy)
                                Accent = Style.foreground (Indexed 6uy)
                            }

                        let inherited = Style.Default |> Style.withBackground (Indexed 0uy)
                        let buffer = CellBuffer(bounds.Width, bounds.Height)
                        let focus = HashSet<Arranged>(HashIdentity.Reference)
                        let hover = ValueSome(struct (4, 2))

                        let identity x y = UiLayout.hoverTarget state x y arranged
                        Expect.equal (identity 4 1) (identity 5 1) "a row keeps its hover identity across columns"
                        Expect.notEqual (identity 4 1) (identity 4 4) "another row changes the target"
                        Expect.equal (identity 4 2) ValueNone "divider has no hover styling"

                        UiDraw.draw theme state "list" focus hover inherited buffer arranged |> ignore

                        Expect.isFalse (spec.IsSelectable 2) "a divider cannot be selected"
                        Expect.isFalse (spec.IsSelectable 3) "a heading cannot be selected"
                        Expect.equal (state.ListIndex("list", spec)) 1 "selection falls back to the first item"
                        Expect.equal (buffer.RowText 2) (String.replicate bounds.Width "─") "the rule has no row marker"

                        for x = 0 to bounds.Width - 1 do
                            Expect.equal
                                buffer[x, 2].Style
                                (theme.Border |> Style.withBackground inherited.Background)
                                "each divider cell uses the inherited border style"

                        Expect.equal ((buffer.RowText 3).TrimEnd()) "  Global" "the heading keeps its label"

                        Expect.equal
                            buffer[2, 3].Style
                            (theme.Muted
                             |> Style.withBackground inherited.Background
                             |> Style.withAttributes (theme.Muted.Attributes ||| TextAttributes.Bold))
                            "headings stay muted and bold"

                    testCase "a deep list viewport preserves every cell including sparse suffix styles"
                    <| fun () ->
                        let last = 4095
                        let suffix = Style.foreground (Indexed 3uy)
                        let accent = Style.foreground (Indexed 5uy)
                        let theme = { Theme.Plain with Accent = accent }

                        let items =
                            seq {
                                for _ in 0 .. last - 5 do
                                    yield "hidden"

                                yield! [ ""; "Section"; "x é"; "中!"; "last" ]
                            }
                            |> ImmutableArray.CreateRange

                        let list =
                            Ui.listBox
                                {
                                    Items = items
                                    StyledRanges =
                                        Map.ofList
                                            [
                                                last - 2, [ 2, 2, ListRangeStyle.Value suffix ]
                                                last - 1, [ 1, 1, ListRangeStyle.Styled accent ]
                                            ]
                                    SectionHeaders = Set.singleton (last - 3)
                                    Dividers = Set.singleton (last - 4)
                                    ActivateOnClick = true
                                    ActiveWhenUnfocused = false
                                    ViewKey = None
                                    Selected = last
                                    OnFocus = ignore
                                    OnActivate = ignore
                                }
                            |> Ui.key "list"

                        let expected = CellBuffer(12, 5)

                        let write x y text style =
                            expected.Write(x, y, text, style) |> ignore

                        expected.Write(0, 0, String.replicate 12 "─", theme.Border, noSelect = true)
                        |> ignore

                        write 0 1 "  Section" theme.SectionHeader
                        write 0 2 "  " theme.SecondaryAccent
                        write 2 2 "x " theme.Text
                        write 4 2 "é" suffix
                        write 0 3 "  " theme.SecondaryAccent
                        write 2 3 "中" theme.Text
                        write 4 3 "!" accent
                        write 0 4 "❯ " theme.SecondaryAccent
                        write 2 4 "last" theme.ListSelected

                        let actual = draw theme 12 5 "list" list
                        Expect.equal actual.RawCells expected.RawCells "every glyph, style and selection flag"

                    testCase "a value keeps its grapheme boundary at a clipped wide glyph"
                    <| fun () ->
                        let suffix = "́中"
                        let style = Style.foreground (Indexed 3uy)
                        let theme = Theme.Plain

                        let list =
                            Ui.listBox
                                {
                                    Items = ImmutableArray.Create("x " + suffix)
                                    StyledRanges = Map.ofList [ 0, [ 2, suffix.Length, ListRangeStyle.Value style ] ]
                                    SectionHeaders = Set.empty
                                    Dividers = Set.empty
                                    ActivateOnClick = true
                                    ActiveWhenUnfocused = false
                                    ViewKey = None
                                    Selected = -1
                                    OnFocus = ignore
                                    OnActivate = ignore
                                }

                        for width in [ 5; 6 ] do
                            let expected = CellBuffer(width, 1)
                            expected.Write(0, 0, "  ", theme.SecondaryAccent) |> ignore
                            expected.Write(2, 0, "x ", theme.Text) |> ignore
                            expected.Write(4, 0, suffix, style) |> ignore
                            let actual = draw theme width 1 "" list
                            Expect.equal actual.RawCells expected.RawCells "the value cannot combine with the label"

                    testCase "one wrapped source keeps each arranged width and the spaces skipped at a soft break"
                    <| fun () ->
                        let leading = Style.foreground (Indexed 5uy)

                        let label =
                            Ui.spans
                                Wrap
                                [
                                    [ Ui.decoration "e" leading; Ui.span "́  中文" Style.Default ]
                                    []
                                    [ Ui.span "X" Style.Default ]
                                ]

                        let pair = Ui.horizontal [ label |> Ui.fixedWidth 2; label |> Ui.fixedWidth 7 ]
                        let frame = Ui.vertical [ pair ]
                        let actual = draw Theme.Plain 9 5 "" frame

                        for y, row in List.indexed [ "é é  中文"; "中       "; "文X      "; "         "; "X        " ] do
                            Expect.equal (actual.RowText y) row "independent widths and hard blank line"

                        for x in [ 0; 2 ] do
                            Expect.equal actual[x, 0].Style leading "leading span owns the combined character"
                            Expect.isTrue actual[x, 0].NoSelect "decoration follows the complete grapheme"

                        Expect.equal actual[0, 0].SoftWrap (ValueSome(struct (0, 2))) "two spaces elided at wrap"
                        Expect.equal actual[2, 0].SoftWrap ValueNone "the wider label has no soft break"

                    testCase "scrolling up reveals headings before the selection and stops at a divider"
                    <| fun () ->
                        let spec =
                            {
                                Items =
                                    [
                                        "Session"
                                        "Working directory"
                                        ""
                                        "Assets"
                                        "Shared settings"
                                        "Model"
                                        "Materials"
                                        "Motion"
                                        "Font"
                                        "Layout"
                                    ]
                                    |> ImmutableArray.CreateRange
                                StyledRanges = Map.empty
                                SectionHeaders = set [ 0; 3; 4 ]
                                Dividers = set [ 2 ]
                                ActivateOnClick = true
                                ActiveWhenUnfocused = false
                                ViewKey = None
                                Selected = 5
                                OnFocus = ignore
                                OnActivate = ignore
                            }

                        for height in [ 1; 2; 3; 4 ] do
                            let bounds =
                                {
                                    X = 0
                                    Y = 0
                                    Width = 24
                                    Height = height
                                }

                            let list = Ui.listBox spec |> Ui.key "list"

                            let prepare state =
                                UiLayout.arrange state "list" list bounds bounds |> UiPrepare.update state

                            let movedDown, _ = UiViewState.Empty.MoveList("list", spec, 9)
                            let scrolled = prepare movedDown
                            Expect.isGreaterThan scrolled.Scrolls["list"] 5 "both section headers are offscreen"
                            let movedUp, _ = scrolled.MoveList("list", spec, 5)
                            let restored = prepare movedUp

                            Expect.equal
                                restored.Scrolls["list"]
                                (max 3 (6 - height))
                                "reveal the headings that fit with the selection"

                            Expect.equal (restored.ListIndex("list", spec)) 5 "the setting remains selected"

                    testCase "a clipped editor placeholder keeps a contiguous prefix of whole graphemes"
                    <| fun () ->
                        let editor showFocused =
                            Ui.editor
                                {
                                    Editor = TextEditor()
                                    OnChange = ignore
                                    Prompt = ">"
                                    PromptStyle = Style.Default
                                    ShowPlaceholderWhenFocused = showFocused
                                    Placeholder = "e\u0301👍🏽Z"
                                    Wrap = false
                                    Multiline = false
                                    MinimumRows = 1
                                    MaximumRows = 1
                                }
                            |> Ui.key "editor"

                        Expect.equal
                            (firstRow Theme.Plain 3 1 "" (editor false))
                            ">e\u0301 "
                            "a wide cluster cannot fit"

                        Expect.equal
                            (firstRow Theme.Plain 4 1 "" (editor false))
                            ">e\u0301👍🏽"
                            "the full wide cluster fits at the real input origin"

                        Expect.equal
                            (firstRow Theme.Plain 5 1 "" (editor false))
                            ">e\u0301👍🏽Z"
                            "the next grapheme uses the reclaimed cell"

                        Expect.equal
                            (firstRow Theme.Plain 5 1 "editor" (editor false))
                            ">    "
                            "ordinary focused inputs hide placeholders"

                        Expect.equal
                            (firstRow Theme.Plain 5 1 "editor" (editor true))
                            ">e\u0301👍🏽Z"
                            "search can keep its placeholder while focused"

                    testCase "a long border title keeps the right border and whole graphemes"
                    <| fun () ->
                        let border =
                            Ui.border
                                {
                                    Style = Style.Default
                                    FocusedStyle = None
                                    Title = "中👍🏽very long"
                                }
                                Ui.empty
                            |> Ui.fixedWidth 8
                            |> Ui.fixedHeight 3

                        let top = firstRow Theme.Plain 8 3 "" border
                        Expect.stringStarts top "╭─" "title clipping keeps the opening border"
                        Expect.stringEnds top "─╮" "title clipping reserves the closing border"
                        Expect.stringContains top "…" "a clipped title is marked"

                    testCase "prose wraps at complete graphemes and keeps Chinese punctuation with text"
                    <| fun () ->
                        Expect.equal (wrappedRows "a👨‍👩‍👧b" 2) [ "a"; "👨‍👩‍👧"; "b" ] "joined emoji remains whole"

                        let styled =
                            wrapLine
                                [
                                    Ui.span "a" Style.Default
                                    Ui.span "e" Style.Default
                                    Ui.span "\u0301" Theme.Plain.Accent
                                    Ui.span "b" Style.Default
                                ]
                                1
                            |> List.map (fun row -> row |> List.map _.Text |> String.concat "")

                        Expect.equal styled [ "a"; "e\u0301"; "b" ] "style boundaries cannot split a grapheme"
                        Expect.equal (wrappedRows "中文（测试）" 6) [ "中文"; "（测"; "试）" ] "opening punctuation moves forward"

                        Expect.equal
                            (wrappedRows "中文，测试" 4)
                            [ "中"; "文，"; "测试" ]
                            "closing punctuation stays with prior text"

                        Expect.equal
                            (wrappedRows "中文，测试" 4 |> String.concat "")
                            "中文，测试"
                            "wrapping retains source punctuation"
                ]
        ]
