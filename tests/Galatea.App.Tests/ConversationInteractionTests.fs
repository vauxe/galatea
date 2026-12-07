module Galatea.App.ConversationInteractionTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.App.TerminalInteractionTests
open Galatea.Tui
open Galatea.Terminal

let private entry id kind label text complete =
    {
        id = id
        kind = kind
        summary = TranscriptSummary.plain label
        text = text
        readFailed = false
        state =
            if complete then
                Galatea.Tui.ItemState.Complete
            else
                Galatea.Tui.ItemState.Streaming
        complete = complete
        expanded = true
    }

let private toolEntry id action subject outcome state text =
    { entry id Tool "" text true with
        state = state
        summary =
            {
                parts =
                    [
                        match TranscriptPresentation.summaryBadge state with
                        | Some badge -> yield StatusPart, badge
                        | None -> ()
                        yield ActionPart, action
                        yield SubjectPart, subject
                        yield OutcomePart, outcome
                    ]
            }
    }

let private sgr button column line final =
    sprintf "\u001b[<%d;%d;%d%c" button column line final

let private drag
    (presentation: TestPresentation)
    (view: unit -> TranscriptState)
    (copies: ConcurrentQueue<string>)
    startX
    startY
    endX
    endY
    cancellation
    =
    task {
        presentation.Push(sgr 0 startX startY 'M')

        do! presentation.WaitUntil("mouse selection start", (fun () -> (view ()).Selection.IsSome), cancellation)

        presentation.Push(sgr 32 endX endY 'M')

        do! presentation.WaitUntil("mouse selection extension", (fun () -> (view ()).SelectedText <> ""), cancellation)

        presentation.Push(sgr 0 endX endY 'm')
        return! presentation.WaitUntil("one copy on release", (fun () -> copies.Count = 1), cancellation)
    }

let private withConversationActionsWithPalette palette width height entries visible withButton onLink check =
    task {
        let mutable view = TranscriptState().SetEntries(entries).Layout(width, height)
        let gate = obj ()
        let current () = lock gate (fun () -> view)
        let mutable app: UiApp option = None

        let update next =
            lock gate (fun () -> view <- next)
            app |> Option.iter _.Invalidate()

        let setEntries entries =
            app
            |> Option.iter (fun ui -> ui.Post(fun () -> update ((current ()).SetEntries entries)))

        let setEntriesWithoutRedraw entries =
            lock gate (fun () -> view <- view.SetEntries entries)

        let presentation = TestPresentation(width, height)
        let copies = ConcurrentQueue<string>()
        let expansions = ConcurrentQueue<string>()
        let buttonClicks = ConcurrentQueue<string>()

        let expand id =
            expansions.Enqueue id

            let entries =
                (current ()).Entries
                |> List.map (fun item ->
                    if item.id = id then
                        { item with
                            expanded = not item.expanded
                        }
                    else
                        item)

            update ((current ()).SetEntries entries)

        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let read action =
            let next, signals = ReaderInteraction.update action (current ())
            update next

            for signal in signals do
                match signal with
                | ReaderSignal.Copy text -> copies.Enqueue text
                | ReaderSignal.Expand id -> expand id
                | ReaderSignal.OpenLink target -> onLink target
                | _ -> ()

        let root () =
            let conversation =
                ConversationView.elementFromSnapshot "conversation" palette (current ()) read ignore
                |> Ui.region "conversation"
                |> Ui.fill

            if withButton then
                Ui.vertical
                    [
                        conversation |> Ui.fillHeight
                        Ui.button "Action" (fun () -> buttonClicks.Enqueue "clicked")
                        |> Ui.key "action"
                        |> Ui.fixedHeight 1
                    ]
                |> Ui.fill
            else
                conversation

        let runningApp, running = startView presentation root cancellation.Token
        app <- Some runningApp

        use _viewLifetime =
            { new IAsyncDisposable with
                member _.DisposeAsync() =
                    ValueTask(stopView runningApp running :> Task)
            }

        try
            do! presentation.WaitFor(visible, cancellation.Token)

            return!
                check
                    current
                    presentation
                    copies
                    expansions
                    buttonClicks
                    setEntries
                    setEntriesWithoutRedraw
                    cancellation.Token
        finally
            ()
    }

let private withConversationActions width height entries visible withButton onLink check =
    task {
        return!
            withConversationActionsWithPalette
                (TerminalTheme.createForBackground None)
                width
                height
                entries
                visible
                withButton
                onLink
                check

    }

let private withConversationCore width height entries visible withButton onLink check =
    task { return! withConversationActions width height entries visible withButton onLink check }

let private withConversation width height entries visible check =
    task {
        return!
            withConversationCore
                width
                height
                entries
                visible
                false
                ignore
                (fun view presentation copies expansions _ setEntries _ cancellation ->
                    check view presentation copies expansions setEntries cancellation)

    }

let private point (frame: TestFrame) text =
    frame.FindText text |> Option.map (fun (x, y) -> x + 1, y + 1)

let private findText (frame: TestFrame) text =
    point frame text
    |> Option.defaultWith (fun () -> failtestf "Expected %s on screen: %s" text frame.Screen)

let private waitForPoint (presentation: TestPresentation) text cancellation =
    presentation.WaitForFrame($"visible text {text}", (fun frame -> point frame text), cancellation)

let private waitForTextFrame (presentation: TestPresentation) labels cancellation =
    presentation.WaitForFrame(
        "all pointer targets in the same frame",
        (fun frame ->
            if labels |> List.forall frame.ScreenContains then
                Some frame
            else
                None),
        cancellation
    )

let private holdAcrossRepaint (presentation: TestPresentation) x y repaint =
    let app = presentation.App.Value

    presentation.OnNextActivity(fun () -> app.Post repaint)

    presentation.Push(sgr 0 x y 'M')

let private releaseThenClick (presentation: TestPresentation) x y =
    presentation.Push(sgr 0 x y 'm' + sgr 0 x y 'M' + sgr 0 x y 'm')

let tests =
    testList
        "conversation interaction"
        [
            testList
                "unit"
                [
                    testCase "pressing at the live bottom preserves stationary targets until actual drag"
                    <| fun () ->
                        let width, height = 64, 12

                        let entries =
                            [
                                entry "prompt" UserMessage "" (String.replicate 280 "long question ") true
                                { entry "tool" Tool "Run command" "line one\nline two\nline three\nline four" true with
                                    expanded = false
                                }
                                entry
                                    "answer"
                                    AssistantMessage
                                    ""
                                    "[first](src/A.fs) and the rest\n\n```text\ncopy source\n```"
                                    true
                            ]

                        let layout width height reader =
                            let viewport = ConversationView.layout true false width height reader
                            viewport.reader, viewport.topInset

                        let shown, inset = TranscriptState().SetEntries entries |> layout width height
                        Expect.isTrue shown.Follow "starts at the live bottom"
                        Expect.isGreaterThan shown.Top 0 "earlier prompt is scrolled above the viewport"
                        Expect.equal inset 0 "no sticky prompt while following"

                        let pointAt column row =
                            {
                                displayed = shown
                                column = column
                                row = row
                                width = width
                                height = height
                                topInset = inset
                                screenPoint = struct (column, row)
                            }

                        let target (text: string) =
                            let row = shown.VisibleRows |> Array.findIndex (fun row -> row.text.Contains text)
                            pointAt (shown.VisibleRows[row].text.IndexOf(text, StringComparison.Ordinal)) row

                        let read = ReaderInteraction.updateWithLayout layout
                        let header = target "command"
                        let link = target "first"

                        for point, expected in
                            [ header, ReaderSignal.Expand "tool"; link, ReaderSignal.OpenLink "src/A.fs" ] do
                            let pressed, signals = read (ReaderAction.BeginDrag point) shown
                            Expect.isEmpty signals "press does not activate the target"
                            Expect.isTrue pressed.Follow "press keeps the live viewport"
                            let redrawn, inset = layout width height pressed
                            Expect.equal inset 0 "redraw keeps the target under the pointer"

                            let release =
                                { point with
                                    displayed = redrawn
                                    topInset = inset
                                }

                            let finished, signals = read (ReaderAction.FinishDrag(point, release)) redrawn
                            Expect.isEmpty signals "stationary release does not copy a selection"
                            let _, signals = read (ReaderAction.Click release) finished
                            Expect.equal signals [ expected ] "release validates and activates the same target"

                        let codeRow =
                            shown.VisibleRows |> Array.findIndex (fun row -> row.style = CodeHeader)

                        let copy = pointAt (width - ReaderInteraction.copyCodeLabel.Length) codeRow
                        let pressed, _ = read (ReaderAction.BeginDrag copy) shown
                        let redrawn, inset = layout width height pressed
                        Expect.equal inset 0 "the Copy button also stays in place"
                        let release = { copy with displayed = redrawn }
                        let finished, _ = read (ReaderAction.FinishDrag(copy, release)) redrawn
                        let _, signals = read (ReaderAction.Click release) finished
                        Expect.equal signals [ ReaderSignal.Copy "copy source" ] "stationary Copy still copies the code"

                        let pressed, _ = read (ReaderAction.BeginDrag header) shown

                        let moved =
                            { header with
                                column = header.column + 3
                                screenPoint = struct (header.column + 3, header.row)
                            }

                        let dragged, _ = read (ReaderAction.Drag(header, moved)) pressed
                        Expect.isFalse dragged.Follow "drag movement pauses following"
                        Expect.equal dragged.SelectedText "comm" "drag extends the source selection"
                        let redrawn, inset = layout width height dragged
                        Expect.equal inset 1 "the sticky prompt appears after the drag"

                        let released =
                            { moved with
                                displayed = redrawn
                                topInset = inset
                                row = moved.row - inset
                            }

                        let _, signals = read (ReaderAction.FinishDrag(header, released)) redrawn
                        Expect.equal signals [ ReaderSignal.Copy "comm" ] "drag release copies the selected text"

                    testCase "wheel drag extends through a user divider in the scroll direction"
                    <| fun () ->
                        let user = entry "prompt" UserMessage "" "question" true

                        let reply =
                            entry "answer" AssistantMessage "" "first\nsecond\nthird\nfourth\nfifth" true

                        let shown =
                            TranscriptState().SetEntries([ user; reply ]).Layout(32, 5).MoveToStart().Scroll 3

                        let scrolled = shown.Scroll(-3)

                        let row =
                            scrolled.VisibleRows |> Array.findIndexBack (fun row -> row.style = UserDivider)

                        let point =
                            {
                                displayed = shown
                                column = 3
                                row = row
                                width = 32
                                height = 5
                                topInset = 0
                                screenPoint = struct (3, row)
                            }

                        Expect.isNone (scrolled.HitTest(point.column, row)) "the wheel lands on the divider"
                        Expect.isSome (shown.HitTest(point.column, row)) "the drag starts on the reply"
                        let started, _ = ReaderInteraction.update (ReaderAction.BeginDrag point) shown

                        let extended, _ =
                            ReaderInteraction.update (ReaderAction.ScrollDrag(-3, point, point)) started

                        Expect.isTrue (extended.SelectedText.Contains "uestion") "the endpoint advances to the prompt"

                        let _, signals =
                            ReaderInteraction.update (ReaderAction.FinishDrag(point, point)) extended

                        Expect.equal
                            signals
                            [ ReaderSignal.Copy extended.SelectedText ]
                            "release copies the extended range"

                    testCase "drag wheel follows screen coordinates when the sticky row disappears"
                    <| fun () ->
                        let prompt = entry "prompt" UserMessage "" "question" true

                        let answer =
                            entry
                                "answer"
                                AssistantMessage
                                ""
                                "first\nsecond\nthird\nfourth\nfifth\nsixth\nseventh"
                                true

                        let width, height = 32, 6

                        let layout width height reader =
                            let viewport = ConversationView.layout true false width height reader
                            viewport.reader, viewport.topInset

                        let shown, inset =
                            TranscriptState().SetEntries([ prompt; answer ]).Layout(width, height).MoveToStart().Scroll
                                3
                            |> layout width height

                        Expect.equal inset 1 "the earlier prompt is pinned"

                        let origin =
                            {
                                displayed = shown
                                column = 3
                                row = 1
                                width = width
                                height = height
                                topInset = inset
                                screenPoint = struct (3, 2)
                            }

                        let sticky =
                            { origin with
                                row = -1
                                screenPoint = struct (3, 0)
                            }

                        let read = ReaderInteraction.updateWithLayout layout
                        let started, _ = read (ReaderAction.BeginDrag origin) shown
                        let extended, _ = read (ReaderAction.ScrollDrag(-3, origin, sticky)) started
                        Expect.equal extended.Top 0 "wheel reaches the first prompt"

                        Expect.isNone
                            (extended.PreviousUserAtHeight(height - 1))
                            "sticky row disappears at the opening divider"

                        Expect.stringStarts
                            extended.SelectedText
                            "uestion"
                            "screen coordinates resolve through the opening divider"

                        let _, signals = read (ReaderAction.FinishDrag(origin, sticky)) extended
                        Expect.equal signals [ ReaderSignal.Copy extended.SelectedText ] "one source-only copy"

                    testCaseTask "a stale disclosure release leaves the next click at the same cell fresh"
                    <| fun () ->
                        let tool id label =
                            { entry id Tool label (label + " output") true with
                                expanded = false
                            }

                        let alpha, bravo = tool "alpha" "Alpha", tool "bravo" "Bravo"

                        withConversation
                            42
                            12
                            [ alpha; bravo ]
                            "▸ Alpha"
                            (fun _ terminal _ expansions setEntries token ->
                                task {
                                    let! x, y = waitForPoint terminal "▸ Alpha" token
                                    holdAcrossRepaint terminal x y (fun () -> setEntries [ bravo; alpha ])

                                    do!
                                        terminal.WaitForFrame(
                                            "Bravo at the held disclosure",
                                            (fun frame -> if point frame "▸ Bravo" = Some(x, y) then Some() else None),
                                            token
                                        )

                                    releaseThenClick terminal x y

                                    do!
                                        terminal.WaitUntil(
                                            "fresh disclosure click",
                                            (fun () -> expansions.Count > 0),
                                            token
                                        )

                                    Expect.sequenceEqual expansions [ "bravo" ] "only the fresh click expands an entry"
                                })

                    testCaseTask "a stale code-copy release leaves the next click at the same cell fresh"
                    <| fun () ->
                        let code id =
                            entry id Message "" ("```" + id + "\n" + id + " body\n```") true

                        let alpha, bravo = code "alpha", code "bravo"
                        let width = 42

                        withConversation width 12 [ alpha; bravo ] "[Copy]" (fun _ terminal copies _ setEntries token ->
                            task {
                                let! _, y = waitForPoint terminal "─ alpha" token
                                let! x, copyRow = waitForPoint terminal "[Copy]" token
                                Expect.equal copyRow y "Copy shares the code header row"

                                let underlined () =
                                    (terminal.Cell(x - 1, y - 1) |> Option.get).Attributes.HasFlag
                                        TextAttributes.Underline

                                Expect.isFalse (underlined ()) "Copy rests without an underline"
                                terminal.Push(sgr 35 x y 'M')
                                do! terminal.WaitUntil("code Copy highlighted", underlined, token)
                                terminal.Push(sgr 35 (x - 1) y 'M')
                                do! terminal.WaitUntil("hover leaves the Copy label", (underlined >> not), token)

                                holdAcrossRepaint terminal x y (fun () -> setEntries [ bravo; alpha ])

                                do!
                                    terminal.WaitForFrame(
                                        "Bravo at the held code header",
                                        (fun frame ->
                                            point frame "─ bravo"
                                            |> Option.filter (fun (_, row) -> row = y)
                                            |> Option.map ignore),
                                        token
                                    )

                                releaseThenClick terminal x y
                                do! terminal.WaitUntil("fresh code-copy click", (fun () -> copies.Count > 0), token)
                                Expect.sequenceEqual copies [ "bravo body" ] "only the fresh click copies a block"
                            })

                    testCaseTask "a transcript drag copies through the unprocessed release coordinate"
                    <| fun () ->
                        withConversation
                            42
                            8
                            [ entry "message" Message "" "hello world" true ]
                            "hello world"
                            (fun view terminal copies _ _ token ->
                                task {
                                    let! x, y = waitForPoint terminal "hello world" token
                                    terminal.Push(sgr 0 x y 'M' + sgr 32 (x + 2) y 'M' + sgr 0 (x + 7) y 'm')

                                    do!
                                        terminal.WaitUntil(
                                            "copy through offset eight",
                                            (fun () -> copies.Count = 1),
                                            token
                                        )

                                    Expect.sequenceEqual
                                        copies
                                        [ "hello wo" ]
                                        "release extends the selection past the last move"

                                    Expect.equal
                                        (view ()).Cursor.Value.Offset
                                        8
                                        "the exclusive source endpoint includes the release cell"
                                })
                ]

            testList
                "integration"
                [
                    testCaseTask "a stationary link click opens its target only on release and drag still copies"
                    <| fun () ->
                        task {
                            let links = ConcurrentQueue<string>()

                            do!
                                withConversationCore
                                    50
                                    5
                                    [ entry "links" Message "" "[first](src/A.fs) and [second](src/B.fs)" true ]
                                    "first"
                                    false
                                    links.Enqueue
                                    (fun view presentation copies _ _ setEntries _ cancellation ->
                                        task {
                                            let! x, y = waitForPoint presentation "first" cancellation
                                            presentation.Push(sgr 0 x y 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "link press",
                                                    (fun () -> (view ()).Selection.IsSome),
                                                    cancellation
                                                )

                                            Expect.equal links.Count 0 "press alone does not open a link"
                                            presentation.Push(sgr 0 x y 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "link release",
                                                    (fun () -> links.Count = 1),
                                                    cancellation
                                                )


                                            Expect.equal
                                                (links.ToArray())
                                                [| "src/A.fs" |]
                                                "click passes the literal target"

                                            do! drag presentation view copies (x + 1) y (x + 3) y cancellation
                                            Expect.equal links.Count 1 "dragging over the link does not open it"
                                            let! otherX, otherY = waitForPoint presentation "second" cancellation
                                            presentation.Push(sgr 0 (x + 2) y 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "second link press",
                                                    (fun () -> (view ()).Selection.IsSome),
                                                    cancellation
                                                )

                                            presentation.Push(sgr 0 otherX otherY 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "mismatched release processed",
                                                    (fun () -> copies.Count = 2),
                                                    cancellation
                                                )


                                            Expect.equal
                                                links.Count
                                                1
                                                "release on another link does not open the pressed link"

                                            presentation.Push(sgr 0 (x + 4) y 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "link press before update",
                                                    (fun () -> (view ()).Selection.IsSome),
                                                    cancellation
                                                )


                                            setEntries
                                                [
                                                    entry
                                                        "links"
                                                        Message
                                                        ""
                                                        "[first](src/C.fs) and [second](src/B.fs)"
                                                        true
                                                ]

                                            presentation.Push(sgr 0 (x + 4) y 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "changed link release processed",
                                                    (fun () -> (view ()).Selection.IsNone),
                                                    cancellation
                                                )


                                            return
                                                Expect.equal
                                                    links.Count
                                                    1
                                                    "a retargeted link cannot open from an old press"
                                        })

                        }
                    testCaseTask "a link changed before the next frame cannot open from stale coordinates"
                    <| fun () ->
                        task {
                            let links = ConcurrentQueue<string>()

                            do!
                                withConversationCore
                                    50
                                    5
                                    [ entry "links" Message "" "[first](src/A.fs) old" true ]
                                    "first"
                                    false
                                    links.Enqueue
                                    (fun view presentation _ _ _ _ setEntriesWithoutRedraw cancellation ->
                                        task {
                                            let! x, y = waitForPoint presentation "first" cancellation

                                            presentation.OnNextActivity(fun () ->
                                                setEntriesWithoutRedraw
                                                    [ entry "links" Message "" "[first](src/B.fs) updated" true ])

                                            presentation.Push(sgr 0 x y 'M' + sgr 0 x y 'm')
                                            do! presentation.WaitFor("updated", cancellation)

                                            Expect.isEmpty
                                                (links.ToArray())
                                                "stale coordinates cannot open the new target"

                                            return
                                                Expect.isNone
                                                    (view ()).Cursor
                                                    "stale coordinates cannot move the new cursor"
                                        })

                        }
                    testCaseTask "rightward summary drags copy visible text without opening details"
                    <| fun () ->
                        task {
                            for kind in [ Reasoning; Tool ] do
                                for expanded in [ false; true ] do
                                    let item =
                                        { entry "detail" kind "Detail" "hidden body" true with
                                            expanded = expanded
                                        }

                                    do!
                                        withConversation
                                            24
                                            5
                                            [ item ]
                                            "Detail"
                                            (fun view presentation copies expansions _ cancellation ->
                                                task {
                                                    let! x, y = waitForPoint presentation "Detail" cancellation
                                                    presentation.Push(sgr 0 x y 'M')

                                                    do!
                                                        presentation.WaitUntil(
                                                            "header press",
                                                            (fun () -> (view ()).Selection.IsSome),
                                                            cancellation
                                                        )

                                                    presentation.Push(sgr 32 (x + 1) y 'M' + sgr 0 (x + 1) y 'm')

                                                    do!
                                                        presentation.WaitUntil(
                                                            "summary copy",
                                                            (fun () -> copies.Count = 1),
                                                            cancellation
                                                        )


                                                    Expect.equal
                                                        (copies.ToArray())
                                                        [| "De" |]
                                                        "summary selection copies only its text"

                                                    return
                                                        Expect.equal
                                                            expansions.Count
                                                            0
                                                            "drag does not toggle the detail"
                                                })

                        }
                    testCaseTask "the header and expanded body toggle on release and preserve link and Copy priority"
                    <| fun () ->
                        let links = ConcurrentQueue<string>()
                        let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                        let output =
                            "line01\nline02\nline03\n\n[link](src/A.fs)\n\n```text\ncopy source\n```"

                        let item =
                            { entry "tool" Tool "Run" output true with
                                expanded = false
                            }

                        withConversationActionsWithPalette
                            palette
                            60
                            24
                            [ item ]
                            "▸ Run"
                            false
                            links.Enqueue
                            (fun view presentation copies expansions _ _ _ cancellation ->
                                task {
                                    let! frame = waitForTextFrame presentation [ "Run" ] cancellation
                                    let x, y = findText frame "Run"

                                    let title () =
                                        presentation.Cell(x - 1, y - 1) |> Option.get

                                    let ordinary = frame.Cell(x - 1, y - 1) |> Option.get
                                    presentation.Push(sgr 35 60 y 'M')

                                    do!
                                        presentation.WaitUntil(
                                            "hovered title",
                                            (fun () -> (title ()).Foreground <> ordinary.Foreground),
                                            cancellation
                                        )

                                    Expect.equal
                                        (title ()).Background
                                        ordinary.Background
                                        "hover changes only foreground"

                                    presentation.Push(sgr 35 60 24 'M')

                                    do!
                                        presentation.WaitUntil(
                                            "hover left title",
                                            (fun () -> (title ()).Foreground = ordinary.Foreground),
                                            cancellation
                                        )

                                    presentation.Push(sgr 0 60 y 'M')

                                    Expect.isFalse
                                        (view ()).Entries.Head.expanded
                                        "press alone leaves the block folded"

                                    presentation.Push(sgr 0 60 y 'm')
                                    do! presentation.WaitFor("line01", cancellation)
                                    Expect.equal expansions.Count 1 "blank title space expands the block"

                                    let bodyLine = y + 1
                                    presentation.Push(sgr 35 1 bodyLine 'M')

                                    do!
                                        presentation.WaitUntil(
                                            "hovered body rail",
                                            (fun () ->
                                                (title ()).Foreground <> ordinary.Foreground
                                                && (presentation.Cell(0, bodyLine - 1) |> Option.get).Foreground =
                                                    (title ()).Foreground),
                                            cancellation
                                        )

                                    Expect.notEqual
                                        (title ()).Foreground
                                        ordinary.Foreground
                                        "body hover brightens the title"

                                    Expect.equal
                                        (title ()).Background
                                        ordinary.Background
                                        "body hover keeps the backdrop"

                                    presentation.Push(sgr 35 60 24 'M')

                                    do!
                                        presentation.WaitUntil(
                                            "hover removed",
                                            (fun () -> (title ()).Foreground = ordinary.Foreground),
                                            cancellation
                                        )

                                    do! presentation.ClickText("link", cancellation)

                                    do!
                                        presentation.WaitUntil(
                                            "link opened",
                                            (fun () -> links.Count = 1),
                                            cancellation
                                        )

                                    Expect.equal (links.ToArray()) [| "src/A.fs" |] "link retains its target"

                                    do! presentation.ClickText("[Copy]", cancellation)

                                    do!
                                        presentation.WaitUntil(
                                            "code copied",
                                            (fun () -> copies.Count = 1),
                                            cancellation
                                        )

                                    Expect.equal (copies.ToArray()) [| "copy source" |] "Copy wins over the fold"
                                    Expect.equal expansions.Count 1 "link and Copy leave the block expanded"

                                    do! presentation.ClickText("line02", cancellation)

                                    do!
                                        presentation.WaitUntil(
                                            "body collapsed",
                                            (fun () -> not (view ()).Entries.Head.expanded),
                                            cancellation
                                        )

                                    Expect.equal (view ()).Rows.Length 1 "collapse restores the header alone"
                                    do! presentation.WaitForAbsent("line01", cancellation)

                                    do! presentation.ClickText("Run", cancellation)
                                    do! presentation.WaitFor("line01", cancellation)
                                    Expect.equal expansions.Count 3 "clicking the folded header expands it again"
                                })

                    testCaseTask "right-click without a selection preserves the cursor and clipboard"
                    <| fun () ->
                        task {
                            do!
                                withConversationActions
                                    24
                                    5
                                    [ entry "first" Message "" "alpha" true; entry "second" Message "" "beta" true ]
                                    "beta"
                                    true
                                    ignore
                                    (fun view presentation copies _ clicks _ _ cancellation ->
                                        task {
                                            let before = view ()

                                            let! frame =
                                                waitForTextFrame presentation [ "beta"; "Action" ] cancellation

                                            let x, y = findText frame "beta"
                                            let buttonX, buttonY = findText frame "Action"

                                            presentation.Push(
                                                sgr 2 x y 'M' + sgr 0 buttonX buttonY 'M' + sgr 0 buttonX buttonY 'm'
                                            )

                                            do!
                                                presentation.WaitUntil(
                                                    "input after right click",
                                                    (fun () -> clicks.Count = 1),
                                                    cancellation
                                                )

                                            Expect.isEmpty copies "an empty selection never writes the clipboard"

                                            Expect.equal
                                                (view ()).Cursor
                                                before.Cursor
                                                "right click does not retarget the cursor"

                                            return
                                                Expect.equal
                                                    (view ()).Top
                                                    before.Top
                                                    "reading position stays unchanged"
                                        })

                        }
                    testCaseTask "right-click leaves the semantic selection and clipboard alone"
                    <| fun () ->
                        task {
                            do!
                                withConversationActions
                                    24
                                    5
                                    [ entry "first" Message "" "alpha" true; entry "second" Message "" "beta" true ]
                                    "beta"
                                    true
                                    ignore
                                    (fun view presentation copies _ clicks _ _ cancellation ->
                                        task {
                                            let! frame = waitForTextFrame presentation [ "alpha"; "beta" ] cancellation
                                            let firstX, firstY = findText frame "alpha"
                                            let secondX, secondY = findText frame "beta"
                                            presentation.Push(sgr 0 firstX firstY 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "selection start",
                                                    (fun () -> (view ()).Selection.IsSome),
                                                    cancellation
                                                )

                                            presentation.Push(sgr 32 (firstX + 2) firstY 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "selection extension",
                                                    (fun () -> (view ()).SelectedText = "alp"),
                                                    cancellation
                                                )

                                            presentation.Push(sgr 0 (firstX + 2) firstY 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "automatic copy",
                                                    (fun () -> copies.Count = 1),
                                                    cancellation
                                                )

                                            let before = view ()
                                            let selection = before.Selection
                                            let cursor = before.Cursor
                                            let top = before.Top
                                            let horizontal = before.HorizontalOffset
                                            let follow = before.Follow
                                            let! buttonX, buttonY = waitForPoint presentation "Action" cancellation

                                            presentation.Push(
                                                sgr 2 secondX secondY 'M'
                                                + sgr 0 buttonX buttonY 'M'
                                                + sgr 0 buttonX buttonY 'm'
                                            )

                                            do!
                                                presentation.WaitUntil(
                                                    "input after right click",
                                                    (fun () -> clicks.Count = 1),
                                                    cancellation
                                                )


                                            Expect.equal
                                                (copies.ToArray())
                                                [| "alp" |]
                                                "right click leaves the clipboard alone"

                                            Expect.equal
                                                (view ()).Selection
                                                selection
                                                "right click retains the original selection"

                                            Expect.equal
                                                (view ()).Cursor
                                                cursor
                                                "right click does not retarget the reading cursor"

                                            Expect.equal
                                                (view ()).Top
                                                top
                                                "right click does not move the reading viewport"

                                            Expect.equal
                                                (view ()).HorizontalOffset
                                                horizontal
                                                "right click keeps horizontal reading position"

                                            return
                                                Expect.equal
                                                    (view ()).Follow
                                                    follow
                                                    "right click does not follow newer output"
                                        })

                        }
                    testCaseTask "cross-line drag direction follows text order rather than screen columns"
                    <| fun () ->
                        task {
                            for startX, startY, endX, endY, expected in [ 3, 1, 2, 2, "cd\nef"; 2, 2, 3, 1, "cd\ne" ] do
                                do!
                                    withConversation
                                        24
                                        4
                                        [ entry "text" Message "" "abcd\nefgh" true ]
                                        "abcd"
                                        (fun view presentation copies _ _ cancellation ->
                                            task {
                                                do! drag presentation view copies startX startY endX endY cancellation


                                                return
                                                    Expect.equal
                                                        (copies.ToArray())
                                                        [| expected |]
                                                        "selection uses document order"
                                            })

                        }
                    testCaseTask "long code remains reachable by Ctrl+End and arrows, and copies exact code text"
                    <| fun () ->
                        task {
                            let code = "0123456789ABCDEFGHIJ-tail"

                            do!
                                withConversation
                                    16
                                    4
                                    [ entry "code" Message "" ("```fsharp\n" + code + "\n```") true ]
                                    "0123456789"
                                    (fun view presentation copies _ _ cancellation ->
                                        task {
                                            presentation.Push("\u001b[1;5F")
                                            let! x, y = waitForPoint presentation "-tail" cancellation
                                            do! drag presentation view copies x y (x + 4) y cancellation

                                            Expect.equal
                                                (copies.ToArray())
                                                [| "-tail" |]
                                                "mouse copy preserves code punctuation"

                                            presentation.Push("\u001b[1;5H")
                                            do! presentation.WaitFor("0123456789", cancellation)
                                            presentation.Push(String.replicate 24 "\u001b[C")
                                            return! presentation.WaitFor("-tail", cancellation)
                                        })

                        }
                    testCaseTask "wide table end and beginning are both reachable by keyboard"
                    <| fun () ->
                        task {
                            let table =
                                "| Name | Very long heading | Final |\n| --- | --- | --- |\n| A | 123456789012345 | WIDE_END |"

                            do!
                                withConversation
                                    18
                                    4
                                    [ entry "table" Message "" table true ]
                                    "Name"
                                    (fun _ presentation _ _ _ cancellation ->
                                        task {
                                            presentation.Push("\u001b[1;5F")
                                            do! presentation.WaitFor("WIDE_END", cancellation)
                                            presentation.Push("\u001b[1;5H")
                                            return! presentation.WaitFor("Name", cancellation)
                                        })

                        }
                    testCaseTask
                        "SGR drag copies across messages once and keeps source range after streaming and resize"
                    <| fun () ->
                        task {
                            let first = entry "a" Message "" "alpha" true
                            let second = entry "b" Message "" "beta" false

                            do!
                                withConversation
                                    24
                                    4
                                    [ first; second ]
                                    "alpha"
                                    (fun view presentation copies _ setEntries cancellation ->
                                        task {
                                            let! frame = waitForTextFrame presentation [ "alpha"; "beta" ] cancellation
                                            let alphaX, alphaY = findText frame "alpha"
                                            let betaX, betaY = findText frame "beta"

                                            do!
                                                drag
                                                    presentation
                                                    view
                                                    copies
                                                    alphaX
                                                    alphaY
                                                    (betaX + 3)
                                                    betaY
                                                    cancellation

                                            Expect.equal
                                                (copies.ToArray())
                                                [| "alpha\n\nbeta" |]
                                                "one copy from source ranges"

                                            let selection = (view ()).Selection
                                            setEntries [ first; { second with text = "beta later" } ]
                                            do! presentation.WaitFor("beta later", cancellation)
                                            presentation.Resize(3, 9)
                                            do! presentation.WaitFor("alp", cancellation)

                                            Expect.equal
                                                (view ()).Selection
                                                selection
                                                "actual reflow preserves source endpoints"

                                            Expect.equal
                                                (view ()).SelectedText
                                                "alpha\n\nbeta"
                                                "append and resize retain selection"

                                            return Expect.equal copies.Count 1 "redraw and stream do not copy again"
                                        })

                        }
                    testCaseTask "dragging over expandable tool text does not activate its click action"
                    <| fun () ->
                        task {
                            do!
                                withConversation
                                    24
                                    4
                                    [
                                        entry "tool" Tool "Tool" "tool body" true
                                        entry "reply" Message "" "reply" true
                                    ]
                                    "tool body"
                                    (fun view presentation copies expansions _ cancellation ->
                                        task {
                                            let! frame =
                                                waitForTextFrame presentation [ "tool body"; "reply" ] cancellation

                                            let bodyX, bodyY = findText frame "tool body"
                                            let replyX, replyY = findText frame "reply"

                                            do!
                                                drag
                                                    presentation
                                                    view
                                                    copies
                                                    bodyX
                                                    bodyY
                                                    (replyX + 2)
                                                    replyY
                                                    cancellation

                                            Expect.equal expansions.Count 0 "drag did not expand the tool"
                                            return Expect.equal copies.Count 1 "drag still selected text"
                                        })

                        }
                    testCaseTask "known input surface and emphasis colors follow conversation roles"
                    <| fun () ->
                        task {
                            let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                            let rgb color =
                                match color with
                                | Rgb(r, g, b) -> TestColor.FromRgb(r, g, b)
                                | _ -> failtest "explicit appearance should use RGB colors"

                            let user = entry "user" UserMessage "" "request" true

                            let answer =
                                entry
                                    "answer"
                                    AssistantMessage
                                    ""
                                    "A **bold** [link](https://example.org)\n# Heading"
                                    true

                            let reason = entry "reason" Reasoning "Thinking" "**quiet**" true

                            let tool =
                                toolEntry "tool" "Read" "src/A.fs" "1 result" Galatea.Tui.ItemState.Complete "result"

                            let refused =
                                toolEntry "refused" "Read" "secret.txt" "denied" Galatea.Tui.ItemState.Refused "denied"

                            let blocked =
                                toolEntry "blocked" "Run" "test" "approval" Galatea.Tui.ItemState.Blocked "pending"

                            do!
                                withConversationActionsWithPalette
                                    palette
                                    60
                                    24
                                    [
                                        user
                                        answer
                                        reason
                                        tool
                                        refused
                                        blocked
                                        { entry "notice" Notice "" "# **Failure notice**" true with
                                            state = Galatea.Tui.ItemState.Failed
                                        }
                                    ]
                                    "approval"
                                    false
                                    ignore
                                    (fun _ presentation _ _ _ _ _ _ ->
                                        task {

                                            let frame = presentation.Frame.Value

                                            let cellAt value =
                                                let x, y = findText frame value
                                                frame.Cell(x - 1, y - 1) |> Option.get

                                            let requestX, requestY = findText frame "request"
                                            let divider = frame.Cell(0, requestY) |> Option.get
                                            Expect.equal divider.Text "─" "a full-width rule follows the input"

                                            Expect.equal
                                                divider.Foreground.Value
                                                (rgb palette.Hairline)
                                                "rule is subtle"

                                            Expect.isFalse
                                                divider.Background.HasValue
                                                "the rule sits on the native canvas"

                                            Expect.isFalse
                                                (cellAt "request").Background.HasValue
                                                "user source sits directly on native canvas without block fill"

                                            Expect.isTrue
                                                ((cellAt "request").Attributes.HasFlag TextAttributes.Bold)
                                                "user source uses bold emphasis"

                                            Expect.isFalse
                                                divider.Background.HasValue
                                                "divider does not obscure the native terminal canvas"

                                            Expect.equal
                                                (cellAt "bold").Foreground.Value
                                                (rgb palette.Foreground)
                                                "strong prose retains the row foreground"

                                            Expect.equal
                                                (cellAt "Heading").Foreground.Value
                                                (rgb palette.Heading)
                                                "heading uses its semantic color"

                                            Expect.equal
                                                (cellAt "link").Foreground.Value
                                                (rgb palette.Link)
                                                "link keeps its link color"

                                            Expect.equal
                                                (cellAt "quiet").Foreground.Value
                                                (rgb palette.Placeholder)
                                                "strong reasoning uses the subtle theme ink"

                                            Expect.equal
                                                (cellAt "Read").Foreground.Value
                                                (rgb palette.Accent)
                                                "tool action uses accent"

                                            Expect.equal
                                                (cellAt "refused").Foreground.Value
                                                (rgb palette.Error)
                                                "failure status overrides accent"

                                            Expect.equal
                                                (cellAt "blocked").Foreground.Value
                                                (rgb palette.Attention)
                                                "blocked status overrides accent"

                                            Expect.equal
                                                (cellAt "Failure notice").Foreground.Value
                                                (rgb palette.Error)
                                                "strong notice headings retain their failure color"

                                            Expect.isGreaterThan requestX 1 "indent precedes the user source"
                                        })

                        }
                    testCaseTask "unknown terminal background keeps semantic foregrounds native canvas and source copy"
                    <| fun () ->
                        task {
                            let palette = TerminalTheme.createForBackground None

                            let user = entry "user" UserMessage "" "Request" true
                            let reason = entry "reason" Reasoning "Thinking" "check" true

                            let tool =
                                toolEntry "tool" "Read" "src/A.fs" "1 result" Galatea.Tui.ItemState.Complete "result"

                            let refused =
                                toolEntry "refused" "Read" "secret.txt" "denied" Galatea.Tui.ItemState.Refused "denied"

                            let blocked =
                                toolEntry "blocked" "Run" "test" "approval" Galatea.Tui.ItemState.Blocked "pending"

                            let answer = entry "answer" AssistantMessage "" "Done" true

                            do!
                                withConversationActionsWithPalette
                                    palette
                                    40
                                    20
                                    [ user; reason; tool; refused; blocked; answer ]
                                    "Done"
                                    false
                                    ignore
                                    (fun view presentation copies _ _ _ _ cancellation ->
                                        task {
                                            Expect.stringContains
                                                presentation.Screen
                                                "▐ Request"
                                                "user source retains its prompt"

                                            Expect.stringContains
                                                presentation.Screen
                                                "▾ Thinking"
                                                "reasoning heading is visible"

                                            Expect.stringContains presentation.Screen "┆ result" "tool rail is visible"

                                            Expect.stringContains
                                                presentation.Screen
                                                "  Done"
                                                "assistant prose is visible"

                                            let frame = presentation.Frame.Value

                                            let cellAt value =
                                                let x, y = findText frame value
                                                frame.Cell(x - 1, y - 1) |> Option.get

                                            let hasBold (cell: TestCell) =
                                                cell.Attributes.HasFlag TextAttributes.Bold

                                            let reasoning = cellAt "Thinking"
                                            let action = cellAt "Read · src/A.fs"
                                            let target = cellAt "src/A.fs"
                                            let outcome = cellAt "1 result"
                                            let failure = cellAt "refused · Read"
                                            let blockedStatus = cellAt "blocked · Run"
                                            let _, requestY = findText frame "Request"
                                            let divider = frame.Cell(0, requestY) |> Option.get
                                            Expect.equal divider.Text "─" "unknown background retains the user divider"
                                            Expect.isTrue divider.Foreground.HasValue "the divider uses an ANSI color"

                                            Expect.isFalse
                                                divider.Background.HasValue
                                                "the divider keeps the native background"

                                            Expect.isTrue
                                                reasoning.Foreground.HasValue
                                                "unknown background reasoning uses semantic muted color"

                                            Expect.isFalse
                                                reasoning.Background.HasValue
                                                "unknown background reasoning keeps native terminal background"

                                            Expect.isFalse (hasBold reasoning) "reasoning label stays quiet"
                                            Expect.isTrue (hasBold action) "tool action remains emphasized"
                                            Expect.isFalse (hasBold target) "tool path remains ordinary text"
                                            Expect.isFalse (hasBold outcome) "tool outcome remains ordinary text"

                                            Expect.isTrue (hasBold failure) "failure state remains emphasized"

                                            Expect.isTrue (hasBold blockedStatus) "blocked state remains emphasized"

                                            Expect.isFalse
                                                (hasBold (cellAt "secret.t"))
                                                "failed tool target remains ordinary"

                                            Expect.isFalse
                                                (hasBold (cellAt "approval"))
                                                "blocked outcome remains ordinary"

                                            let! answerX, answerY = waitForPoint presentation "Done" cancellation

                                            do!
                                                drag
                                                    presentation
                                                    view
                                                    copies
                                                    answerX
                                                    answerY
                                                    (answerX + 2)
                                                    answerY
                                                    cancellation


                                            return
                                                Expect.equal
                                                    (copies.ToArray())
                                                    [| "Don" |]
                                                    "copy contains only assistant source"
                                        })

                        }
                    testCaseTask "dragging beyond the right edge scrolls code and copies offscreen source"
                    <| fun () ->
                        task {
                            let code = "0123456789ABCDEFGHIJ"

                            do!
                                withConversation
                                    12
                                    3
                                    [ entry "code" Message "" ("```\n" + code + "\n```") true ]
                                    "0123456789"
                                    (fun view presentation copies _ _ cancellation ->
                                        task {
                                            let! _, codeY = waitForPoint presentation "0123456789" cancellation
                                            presentation.Push(sgr 0 1 codeY 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "mouse selection start",
                                                    (fun () -> (view ()).Selection.IsSome),
                                                    cancellation
                                                )


                                            for column in [ 13; 14; 13; 14; 13; 14; 13; 14 ] do
                                                presentation.Push(sgr 32 column codeY 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "right edge scrolling",
                                                    (fun () -> (view ()).HorizontalOffset >= 8),
                                                    cancellation
                                                )

                                            do! presentation.WaitFor("HIJ", cancellation)
                                            presentation.Push(sgr 0 14 codeY 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "copy after edge drag",
                                                    (fun () -> copies.Count = 1),
                                                    cancellation
                                                )


                                            return
                                                Expect.equal
                                                    (copies.ToArray())
                                                    [| code |]
                                                    "copy includes offscreen code"
                                        })

                        }
                    testCase "snapshot transcript copy joins only source soft wraps"
                    <| fun () ->
                        let text = "abcdefghijklmnopqrstuvwx\n\nSecond paragraph"
                        let entries = [ entry "wrapped" UserMessage "" text true ]
                        let bounds = { X = 0; Y = 0; Width = 18; Height = 7 }
                        let buffer = CellBuffer(bounds.Width, bounds.Height)
                        let transcript = TranscriptState().SetEntries(entries)

                        let view =
                            ConversationView.elementFromSnapshot
                                "conversation"
                                (TerminalTheme.createForBackground None)
                                transcript
                                ignore
                                ignore

                        let tree = UiLayout.arrange UiViewState.Empty "" view bounds bounds

                        UiDraw.draw
                            Theme.Plain
                            UiViewState.Empty
                            ""
                            (System.Collections.Generic.HashSet())
                            ValueNone
                            Style.Default
                            buffer
                            tree
                        |> ignore

                        let first =
                            seq { 0 .. bounds.Height - 1 }
                            |> Seq.find (fun y -> (buffer.RowText y).Contains "abcd")

                        let last =
                            seq { first .. bounds.Height - 1 }
                            |> Seq.findBack (fun y -> (buffer.RowText y).Contains "paragraph")

                        Expect.equal
                            ((CellSelection.Snapshot buffer).Extract(struct (0, first), struct (bounds.Width - 1, last)))
                            (Some text)
                            "copy excludes the user's accent rail and preserves the real blank line"

                    testCaseTask "SGR wheel while pressed extends a transcript selection across screens"
                    <| fun () ->
                        let lines = [ for i in 1..18 -> $"line %02d{i}" ]
                        let source = String.concat "\n" lines
                        let message = entry "wheel" AssistantMessage "" source true

                        withConversation
                            32
                            6
                            [ message ]
                            "line 18"
                            (fun view terminal copies expansions _ cancellation ->
                                task {
                                    let! x, y = waitForPoint terminal "line 17" cancellation
                                    terminal.Push(sgr 0 x y 'M')

                                    do!
                                        terminal.WaitUntil(
                                            "wheel drag anchor",
                                            (fun () -> (view ()).Selection.IsSome),
                                            cancellation
                                        )

                                    let before = (view ()).Top

                                    terminal.Push(String.replicate 3 (sgr 96 x y 'M'))

                                    do!
                                        terminal.WaitUntil(
                                            "wheel extends the source range",
                                            (fun () ->
                                                (view ()).Top <= before - 9
                                                && (view ()).SelectedText.Contains "line 09"),
                                            cancellation
                                        )

                                    Expect.isEmpty copies "wheel motion holds the selection until release"
                                    terminal.Push(sgr 0 x y 'm')

                                    do!
                                        terminal.WaitUntil(
                                            "wheel drag copies once",
                                            (fun () -> copies.Count = 1),
                                            cancellation
                                        )

                                    Expect.stringContains
                                        (copies |> Seq.exactlyOne)
                                        "line 09"
                                        "copy includes text outside the initial screen"

                                    Expect.isEmpty expansions "release does not open a disclosure"
                                })

                    testCaseTask "reverse drag across a soft wrap keeps joined emoji intact without a newline"
                    <| fun () ->
                        task {
                            do!
                                withConversation
                                    4
                                    4
                                    [ entry "unicode" Message "" "ab👩‍💻cd" true ]
                                    "ab"
                                    (fun view presentation copies _ _ cancellation ->
                                        task {
                                            Expect.equal (view ()).Rows.Length 2 "text wraps after the joined emoji"
                                            do! drag presentation view copies 2 2 2 1 cancellation

                                            return
                                                Expect.equal
                                                    (copies.ToArray())
                                                    [| "b👩‍💻c" |]
                                                    "reverse range uses source graphemes"
                                        })

                        }
                    testCaseTask "empty click and redraw do not copy; drag over a button does not activate it"
                    <| fun () ->
                        task {
                            let item = entry "a" Message "" "alpha" true

                            do!
                                withConversationCore
                                    20
                                    4
                                    [ item ]
                                    "alpha"
                                    true
                                    ignore
                                    (fun view presentation copies _ buttonClicks setEntries _ cancellation ->
                                        task {
                                            presentation.Push(sgr 0 2 1 'M')
                                            presentation.Push(sgr 0 2 1 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "empty click",
                                                    (fun () -> (view ()).Cursor.IsSome && (view ()).Selection.IsNone),
                                                    cancellation
                                                )

                                            Expect.equal copies.Count 0 "empty click does not invoke copy"
                                            setEntries [ { item with text = "alpha later" } ]
                                            do! presentation.WaitFor("alpha later", cancellation)
                                            Expect.equal copies.Count 0 "stream redraw does not invoke copy"
                                            let! buttonX, buttonY = waitForPoint presentation "Action" cancellation
                                            presentation.Push(sgr 0 1 1 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "drag selection start",
                                                    (fun () -> (view ()).Selection.IsSome),
                                                    cancellation
                                                )

                                            presentation.Push(sgr 32 (buttonX + 2) buttonY 'M')

                                            do!
                                                presentation.WaitUntil(
                                                    "drag selection extension",
                                                    (fun () -> (view ()).SelectedText <> ""),
                                                    cancellation
                                                )

                                            presentation.Push(sgr 0 (buttonX + 2) buttonY 'm')

                                            do!
                                                presentation.WaitUntil(
                                                    "copy on drag release",
                                                    (fun () -> copies.Count = 1),
                                                    cancellation
                                                )

                                            return
                                                Expect.equal
                                                    buttonClicks.Count
                                                    0
                                                    "button does not activate during drag"
                                        })

                        }
                ]
        ]
