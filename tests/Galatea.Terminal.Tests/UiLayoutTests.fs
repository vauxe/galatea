module Galatea.Terminal.UiLayoutTests

open System.Collections.Generic
open Expecto
open Galatea.Terminal

let private render theme width height focused element =
    let bounds =
        { X = 0
          Y = 0
          Width = width
          Height = height }

    let arranged = UiLayout.arrange UiViewState.Empty focused element bounds bounds
    let state = UiPrepare.update UiViewState.Empty arranged
    let buffer = CellBuffer(width, height)
    let focusWithin = HashSet<Arranged>(HashIdentity.Reference)

    UiDraw.draw theme state focused focusWithin ValueNone Style.Default buffer arranged
    |> ignore

    [ for y = 0 to height - 1 do
          buffer.RowText y ]

let private wrappedRows text columns =
    UiLayout.wrapLine [ Ui.span text Style.Default ] columns
    |> List.map (fun spans -> spans |> List.map _.Text |> String.concat "")

let private firstRow theme width height focused element =
    render theme width height focused element |> List.head

let tests =
    testList
        "ui layout"
        [ testList
              "unit"
              [ testCase "simple symbols change border and selection markers while preserving user text"
                <| fun () ->
                    let simple =
                        { Theme.Plain with
                            SimpleSymbols = true }

                    let border =
                        Ui.border
                            { Style = Style.Default
                              FocusedStyle = None
                              Title = "" }
                            Ui.empty
                        |> Ui.fixedWidth 8
                        |> Ui.fixedHeight 3

                    Expect.equal (render simple 8 3 "" border) [ "+------+"; "|      |"; "+------+" ] "ASCII border"
                    Expect.equal (firstRow Theme.Plain 8 3 "" border) "╭──────╮" "normal border"

                    let list =
                        Ui.listBox
                            { Items = [ "› … literal" ]
                              ValueColumns = []
                              ActiveWhenUnfocused = false
                              ViewKey = None
                              Selected = 0
                              OnFocus = ignore
                              OnActivate = ignore }
                        |> Ui.key "list"

                    let selectedRow = render simple 16 1 "list" list |> List.head
                    Expect.equal (selectedRow.TrimEnd()) "> › … literal" "only marker changes"

                testCase "pages sharing a list control retain independent selection and scroll"
                <| fun () ->
                    let spec page =
                        { Items = [ for index in 0..19 -> string index ]
                          ValueColumns = []
                          ActiveWhenUnfocused = false
                          ViewKey = Some page
                          Selected = 0
                          OnFocus = ignore
                          OnActivate = ignore }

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

                testCase "simple ellipsis reserves three cells without splitting wide graphemes"
                <| fun () ->
                    let text = Ui.spans Ellipsis [ [ Ui.span "中👍🏽abcd" Style.Default ] ]

                    let simple =
                        { Theme.Plain with
                            SimpleSymbols = true }

                    Expect.equal (firstRow simple 7 1 "" text) "中👍🏽..." "whole wide clusters precede ASCII marker"
                    Expect.equal (firstRow Theme.Plain 7 1 "" text) "中👍🏽ab…" "normal marker uses one cell"
                    Expect.equal (firstRow simple 2 1 "" text) ".." "marker adapts to a two-cell viewport"

                testCase "a long border title keeps the right border and whole graphemes"
                <| fun () ->
                    let border =
                        Ui.border
                            { Style = Style.Default
                              FocusedStyle = None
                              Title = "中👍🏽very long" }
                            Ui.empty
                        |> Ui.fixedWidth 8
                        |> Ui.fixedHeight 3

                    let simple =
                        { Theme.Plain with
                            SimpleSymbols = true }

                    Expect.equal (firstRow simple 8 3 "" border) "+- ...-+" "title clipping reserves the closing border"

                testCase "prose wraps at complete graphemes and keeps Chinese punctuation with text"
                <| fun () ->
                    Expect.equal (wrappedRows "a👨‍👩‍👧b" 2) [ "a"; "👨‍👩‍👧"; "b" ] "joined emoji remains whole"

                    let styled =
                        UiLayout.wrapLine
                            [ Ui.span "a" Style.Default
                              Ui.span "e" Style.Default
                              Ui.span "\u0301" Theme.Plain.Accent
                              Ui.span "b" Style.Default ]
                            1
                        |> List.map (fun row -> row |> List.map _.Text |> String.concat "")

                    Expect.equal styled [ "a"; "e\u0301"; "b" ] "style boundaries cannot split a grapheme"
                    Expect.equal (wrappedRows "中文（测试）" 6) [ "中文"; "（测"; "试）" ] "opening punctuation moves forward"
                    Expect.equal (wrappedRows "中文，测试" 4) [ "中"; "文，"; "测试" ] "closing punctuation stays with prior text"

                    Expect.equal
                        (wrappedRows "中文，测试" 4 |> String.concat "")
                        "中文，测试"
                        "wrapping retains source punctuation" ] ]
