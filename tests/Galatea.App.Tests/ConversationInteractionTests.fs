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
    { id = id
      kind = kind
      summary = TranscriptSummary.plain label
      text = text
      state =
        if complete then
            Galatea.Protocol.ItemState.Complete
        else
            Galatea.Protocol.ItemState.Streaming
      complete = complete
      expanded = true }

let private toolEntry id action subject outcome state text =
    { entry id Tool "" text true with
        state = state
        summary =
            { parts =
                [ match TranscriptPresentation.summaryBadge state with
                  | Some badge -> yield StatusPart, badge
                  | None -> ()
                  yield ActionPart, action
                  yield SubjectPart, subject
                  yield OutcomePart, outcome ] } }

let private waitUntil (presentation: TestPresentation) (cancellation: CancellationToken) description condition =
    task {
        while not (condition ()) do
            if cancellation.IsCancellationRequested then
                failtestf "Timed out waiting for %s. Screen: %s" description presentation.Screen

            do! Task.Delay(20, cancellation)

        return ()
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

        do! waitUntil presentation cancellation "mouse selection start" (fun () -> (view ()).Selection.IsSome)

        presentation.Push(sgr 32 endX endY 'M')

        do! waitUntil presentation cancellation "mouse selection extension" (fun () -> (view ()).SelectedText <> "")

        presentation.Push(sgr 0 endX endY 'm')
        return! waitUntil presentation cancellation "one copy on release" (fun () -> copies.Count = 1)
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
            update ((current ()).SetEntries entries)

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
                            expanded = not item.expanded }
                    else
                        item)

            update ((current ()).SetEntries entries)

        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let root () =
            let conversation =
                ConversationView.element
                    "conversation"
                    palette
                    current
                    update
                    copies.Enqueue
                    (fun () -> copies.Enqueue((current ()).SelectedText))
                    expand
                    ignore
                    onLink
                    ignore
                    ignore
                |> Ui.region "conversation"
                |> Ui.fill

            if withButton then
                Ui.vertical
                    [ conversation |> Ui.fillHeight
                      Ui.button "Action" (fun () -> buttonClicks.Enqueue "clicked")
                      |> Ui.key "action"
                      |> Ui.fixedHeight 1 ]
                |> Ui.fill
            else
                conversation

        let runningApp, running = startView presentation root cancellation.Token
        app <- Some runningApp

        use _viewLifetime =
            { new IAsyncDisposable with
                member _.DisposeAsync() =
                    ValueTask(stopView runningApp running :> Task) }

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
                (TerminalTheme.create None)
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

let private findText (presentation: TestPresentation) (text: string) =
    presentation.Screen.Split('\n')
    |> Array.mapi (fun y row -> row.IndexOf(text, StringComparison.Ordinal), y)
    |> Array.tryFind (fun (x, _) -> x >= 0)
    |> Option.defaultWith (fun () -> failtestf "Expected %s on screen: %s" text presentation.Screen)
    |> fun (x, y) -> x + 1, y + 1

let tests =
    testList
        "conversation interaction"
        [ testList
              "integration"
              [ testCaseTask "host review frames update without suggesting execution or requiring color"
                <| fun () ->
                    task {
                        let preferences =
                            { ClientPreferences.defaults with
                                colorEnabled = false }

                        let palette = TerminalTheme.createForPreferences preferences Palette16 None

                        let summary: Galatea.Protocol.ToolSummary =
                            { action = "Run on host"
                              subject = Some "pwd"
                              outcome = None
                              detail = None }

                        let reviewing =
                            { entry "review" Tool "" "Checking the host command." false with
                                state = Galatea.Protocol.ItemState.Running
                                summary =
                                    TranscriptPresentation.toolSummary
                                        "shell"
                                        (Some summary)
                                        Galatea.Protocol.ItemState.Running
                                    |> TranscriptPresentation.withApproval (
                                        Some
                                            { reviewer = "model"
                                              status = "reviewing"
                                              rationale = "" }
                                    ) }

                        let approved =
                            { reviewing with
                                complete = true
                                state = Galatea.Protocol.ItemState.Returned
                                summary =
                                    TranscriptPresentation.toolSummary
                                        "shell"
                                        (Some summary)
                                        Galatea.Protocol.ItemState.Returned
                                    |> TranscriptPresentation.withApproval (
                                        Some
                                            { reviewer = "model"
                                              status = "approved"
                                              rationale = "Within scope." }
                                    )
                                text = "Within scope." }

                        for width, height in [ 120, 40; 80, 24; 60, 40; 160, 16; 40, 12 ] do
                            do!
                                withConversationActionsWithPalette
                                    palette
                                    width
                                    height
                                    [ reviewing ]
                                    "Reviewing"
                                    false
                                    ignore
                                    (fun _ presentation copies expansions clicks setEntries _ cancellation ->
                                        task {
                                            setEntries [ approved ]
                                            do! presentation.WaitFor("Approved", cancellation)
                                            do! presentation.WaitFor("Within scope.", cancellation)

                                            Expect.isFalse
                                                (presentation.Screen.Contains "exit 0")
                                                "approval is not execution success"

                                            let denied =
                                                { reviewing with
                                                    complete = true
                                                    state = Galatea.Protocol.ItemState.Failed
                                                    summary =
                                                        TranscriptPresentation.toolSummary
                                                            "shell"
                                                            (Some
                                                                { summary with
                                                                    outcome = Some "Host review denied: outside scope" })
                                                            Galatea.Protocol.ItemState.Failed
                                                        |> TranscriptPresentation.withApproval (
                                                            Some
                                                                { reviewer = "model"
                                                                  status = "denied"
                                                                  rationale = "outside scope" }
                                                        )
                                                    text = "Host review denied: outside scope" }

                                            setEntries [ denied ]
                                            do! presentation.WaitFor("Approval denied", cancellation)
                                            Expect.equal copies.Count 0 "redraw does not copy"
                                            Expect.equal expansions.Count 0 "redraw does not change disclosure"
                                            return Expect.equal clicks.Count 0 "redraw does not activate controls"
                                        })

                    }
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
                                        let x, y = findText presentation "first"
                                        presentation.Push(sgr 0 x y 'M')

                                        do!
                                            waitUntil presentation cancellation "link press" (fun () ->
                                                (view ()).Selection.IsSome)

                                        Expect.equal links.Count 0 "press alone does not open a link"
                                        presentation.Push(sgr 0 x y 'm')

                                        do!
                                            waitUntil presentation cancellation "link release" (fun () ->
                                                links.Count = 1)


                                        Expect.equal
                                            (links.ToArray())
                                            [| "src/A.fs" |]
                                            "click passes the literal target"

                                        do! drag presentation view copies (x + 1) y (x + 3) y cancellation
                                        Expect.equal links.Count 1 "dragging over the link does not open it"
                                        let otherX, otherY = findText presentation "second"
                                        presentation.Push(sgr 0 (x + 2) y 'M')

                                        do!
                                            waitUntil presentation cancellation "second link press" (fun () ->
                                                (view ()).Selection.IsSome)

                                        presentation.Push(sgr 0 otherX otherY 'm')

                                        do!
                                            waitUntil
                                                presentation
                                                cancellation
                                                "mismatched release processed"
                                                (fun () -> (view ()).Selection.IsNone)


                                        Expect.equal
                                            links.Count
                                            1
                                            "release on another link does not open the pressed link"

                                        presentation.Push(sgr 0 (x + 4) y 'M')

                                        do!
                                            waitUntil presentation cancellation "link press before update" (fun () ->
                                                (view ()).Selection.IsSome)


                                        setEntries
                                            [ entry "links" Message "" "[first](src/C.fs) and [second](src/B.fs)" true ]

                                        presentation.Push(sgr 0 (x + 4) y 'm')

                                        do!
                                            waitUntil
                                                presentation
                                                cancellation
                                                "changed link release processed"
                                                (fun () -> (view ()).Selection.IsNone)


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
                                        let x, y = findText presentation "first"

                                        setEntriesWithoutRedraw
                                            [ entry "links" Message "" "[first](src/B.fs) updated" true ]

                                        presentation.Push(sgr 0 x y 'M' + sgr 0 x y 'm')
                                        do! presentation.WaitFor("updated", cancellation)
                                        Expect.isEmpty (links.ToArray()) "stale coordinates cannot open the new target"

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
                                        expanded = expanded }

                                do!
                                    withConversation
                                        24
                                        5
                                        [ item ]
                                        "Detail"
                                        (fun view presentation copies expansions _ cancellation ->
                                            task {
                                                let x, y = findText presentation "Detail"
                                                presentation.Push(sgr 0 x y 'M')

                                                do!
                                                    waitUntil presentation cancellation "header press" (fun () ->
                                                        (view ()).Selection.IsSome)

                                                presentation.Push(sgr 32 (x + 1) y 'M' + sgr 0 (x + 1) y 'm')

                                                do!
                                                    waitUntil presentation cancellation "summary copy" (fun () ->
                                                        copies.Count = 1)


                                                Expect.equal
                                                    (copies.ToArray())
                                                    [| "De" |]
                                                    "summary selection copies only its text"

                                                return
                                                    Expect.equal expansions.Count 0 "drag does not toggle the detail"
                                            })

                    }
                testCaseTask "clicking an omission expands long tool output"
                <| fun () ->
                    task {
                        let output = [ 1..24 ] |> List.map (sprintf "line%02d") |> String.concat "\n"

                        let item =
                            { entry "tool" Tool "Run" output true with
                                expanded = false }

                        do!
                            withConversation
                                40
                                24
                                [ item ]
                                "4 more lines"
                                (fun view presentation _ expansions _ cancellation ->
                                    task {
                                        Expect.equal (view ()).Rows[21].style Omission "output is previewed initially"

                                        Expect.equal
                                            (view ()).Rows[21].text
                                            "    … 4 more lines (expand)"
                                            "count matches hidden rows"

                                        let x, y = findText presentation "4 more lines"
                                        presentation.Push(sgr 0 x y 'M' + sgr 0 x y 'm')

                                        do!
                                            waitUntil presentation cancellation "omission expansion" (fun () ->
                                                (view ()).Entries.Head.expanded)

                                        do! presentation.WaitFor("line21", cancellation)

                                        Expect.equal
                                            (expansions.ToArray())
                                            [| "tool" |]
                                            "omission activates the tool detail"

                                        return
                                            Expect.equal
                                                (view ()).Rows[21].text
                                                "    line21"
                                                "expansion shows the omitted source"
                                    })

                    }
                testCaseTask "an inset header expands only from its disclosure"
                <| fun () ->
                    task {
                        let output = [ 1..21 ] |> List.map (sprintf "line%02d") |> String.concat "\n"

                        let item =
                            { entry "tool" Tool "Run" output true with
                                expanded = false }

                        do!
                            withConversation
                                40
                                24
                                [ item ]
                                "▸ Run"
                                (fun view presentation _ expansions _ cancellation ->
                                    task {
                                        let x, y = findText presentation "▸ Run"
                                        Expect.equal x 3 "disclosure follows the two-column inset"
                                        presentation.Push(sgr 0 1 y 'M' + sgr 0 1 y 'm')
                                        presentation.Push(sgr 0 x y 'M' + sgr 0 x y 'm')

                                        do!
                                            waitUntil presentation cancellation "header expansion" (fun () ->
                                                (view ()).Entries.Head.expanded)


                                        return
                                            Expect.equal
                                                (expansions.ToArray())
                                                [| "tool" |]
                                                "only the disclosure toggles the detail"
                                    })

                    }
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
                                        let x, y = findText presentation "beta"
                                        let buttonX, buttonY = findText presentation "Action"

                                        presentation.Push(
                                            sgr 2 x y 'M' + sgr 0 buttonX buttonY 'M' + sgr 0 buttonX buttonY 'm'
                                        )

                                        do!
                                            waitUntil presentation cancellation "input after right click" (fun () ->
                                                clicks.Count = 1)

                                        Expect.isEmpty copies "an empty selection never writes the clipboard"

                                        Expect.equal
                                            (view ()).Cursor
                                            before.Cursor
                                            "right click does not retarget the cursor"

                                        return Expect.equal (view ()).Top before.Top "reading position stays unchanged"
                                    })

                    }
                testCaseTask "right-click requests the existing selection without clearing it before confirmation"
                <| fun () ->
                    task {
                        do!
                            withConversationActions
                                24
                                5
                                [ entry "first" Message "" "alpha" true; entry "second" Message "" "beta" true ]
                                "beta"
                                false
                                ignore
                                (fun view presentation copies _ _ _ _ cancellation ->
                                    task {
                                        let firstX, firstY = findText presentation "alpha"
                                        let secondX, secondY = findText presentation "beta"
                                        presentation.Push(sgr 0 firstX firstY 'M')

                                        do!
                                            waitUntil presentation cancellation "selection start" (fun () ->
                                                (view ()).Selection.IsSome)

                                        presentation.Push(sgr 32 (firstX + 2) firstY 'M')

                                        do!
                                            waitUntil presentation cancellation "selection extension" (fun () ->
                                                (view ()).SelectedText = "alp")

                                        presentation.Push(sgr 0 (firstX + 2) firstY 'm')

                                        do!
                                            waitUntil presentation cancellation "automatic copy" (fun () ->
                                                copies.Count = 1)

                                        let before = view ()
                                        let selection = before.Selection
                                        let cursor = before.Cursor
                                        let top = before.Top
                                        let horizontal = before.HorizontalOffset
                                        let follow = before.Follow
                                        presentation.Push(sgr 2 secondX secondY 'M')

                                        do!
                                            waitUntil presentation cancellation "explicit right-click copy" (fun () ->
                                                copies.Count = 2)


                                        Expect.equal
                                            (copies.ToArray())
                                            [| "alp"; "alp" |]
                                            "right click copies only the existing selection"

                                        Expect.equal
                                            (view ()).Selection
                                            selection
                                            "right click retains the original selection"

                                        Expect.equal
                                            (view ()).Cursor
                                            cursor
                                            "right click does not retarget the reading cursor"

                                        Expect.equal (view ()).Top top "right click does not move the reading viewport"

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
                                        do! presentation.WaitFor("-tail", cancellation)
                                        let x, y = findText presentation "-tail"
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
                testCaseTask "SGR drag copies across messages once and keeps source range after streaming and resize"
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
                                        do! drag presentation view copies 1 1 4 2 cancellation

                                        Expect.equal
                                            (copies.ToArray())
                                            [| "alpha\n\nbeta" |]
                                            "one copy from source ranges"

                                        let selection = (view ()).Selection
                                        setEntries [ first; { second with text = "beta later" } ]
                                        do! presentation.WaitFor("beta later", cancellation)
                                        presentation.Resize(3, 5)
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
                                [ entry "tool" Tool "Tool" "tool body" true
                                  entry "reply" Message "" "reply" true ]
                                "tool body"
                                (fun view presentation copies expansions _ cancellation ->
                                    task {
                                        let bodyX, bodyY = findText presentation "tool body"
                                        let replyX, replyY = findText presentation "reply"

                                        do! drag presentation view copies bodyX bodyY (replyX + 2) replyY cancellation

                                        Expect.equal expansions.Count 0 "drag did not expand the tool"
                                        return Expect.equal copies.Count 1 "drag still selected text"
                                    })

                    }
                testCaseTask "known input surface and emphasis colors follow conversation roles"
                <| fun () ->
                    task {
                        let palette = TerminalTheme.createWithAppearance HighContrastDark None

                        let rgb color =
                            match color with
                            | Rgb(r, g, b) -> TestColor.FromRgb(r, g, b)
                            | _ -> failtest "explicit appearance should use RGB colors"

                        let user = entry "user" UserMessage "" "request" true

                        let answer =
                            entry "answer" AssistantMessage "" "A **bold** [link](https://example.org)\n# Heading" true

                        let reason = entry "reason" Reasoning "Thinking" "**quiet**" true

                        let tool =
                            toolEntry "tool" "Read" "src/A.fs" "1 result" Galatea.Protocol.ItemState.Complete "result"

                        let refused =
                            toolEntry "refused" "Read" "secret.txt" "denied" Galatea.Protocol.ItemState.Refused "denied"

                        let waiting =
                            toolEntry "waiting" "Run" "test" "approval" Galatea.Protocol.ItemState.Waiting "pending"

                        do!
                            withConversationActionsWithPalette
                                palette
                                60
                                24
                                [ user
                                  answer
                                  reason
                                  tool
                                  refused
                                  waiting
                                  { entry "notice" Notice "" "# **Failure notice**" true with
                                      state = Galatea.Protocol.ItemState.Failed } ]
                                "approval"
                                false
                                ignore
                                (fun _ presentation _ _ _ _ _ _ ->
                                    task {

                                        let cellAt value =
                                            let x, y = findText presentation value
                                            presentation.Cell(x - 1, y - 1) |> Option.get

                                        let requestX, requestY = findText presentation "request"
                                        let topPadding = presentation.Cell(0, requestY - 2) |> Option.get
                                        let bottomPadding = presentation.Cell(0, requestY) |> Option.get
                                        let gap = presentation.Cell(0, requestY + 1) |> Option.get
                                        let prompt = presentation.Cell(0, requestY - 1) |> Option.get

                                        Expect.equal
                                            topPadding.Background.Value
                                            (rgb palette.Surface)
                                            "top input padding uses the surface"

                                        Expect.equal
                                            bottomPadding.Background.Value
                                            (rgb palette.Surface)
                                            "bottom input padding uses the surface"

                                        Expect.equal
                                            (cellAt "request").Background.Value
                                            (rgb palette.Surface)
                                            "user source uses the same surface"

                                        Expect.equal
                                            gap.Background.Value
                                            (rgb palette.Background)
                                            "inter-entry spacing keeps the canvas"

                                        Expect.equal
                                            prompt.Foreground.Value
                                            (rgb palette.Accent)
                                            "user prompt uses accent"

                                        Expect.equal
                                            (cellAt "bold").Foreground.Value
                                            (rgb palette.Accent)
                                            "strong prose uses accent"

                                        Expect.equal
                                            (cellAt "Heading").Foreground.Value
                                            (rgb palette.Accent)
                                            "heading uses accent"

                                        Expect.equal
                                            (cellAt "link").Foreground.Value
                                            (rgb palette.Link)
                                            "link keeps its link color"

                                        Expect.equal
                                            (cellAt "quiet").Foreground.Value
                                            (rgb palette.Muted)
                                            "strong reasoning stays muted"

                                        Expect.equal
                                            (cellAt "Read · src/A.fs").Foreground.Value
                                            (rgb palette.Accent)
                                            "tool action uses accent"

                                        Expect.equal
                                            (cellAt "refused").Foreground.Value
                                            (rgb palette.Error)
                                            "failure status overrides accent"

                                        Expect.equal
                                            (cellAt "waiting").Foreground.Value
                                            (rgb palette.Attention)
                                            "waiting status overrides accent"

                                        Expect.equal
                                            (cellAt "Failure notice").Foreground.Value
                                            (rgb palette.Error)
                                            "strong notice headings retain their failure color"

                                        Expect.isGreaterThan requestX 1 "user prompt precedes the source"
                                    })

                    }
                testCaseTask "color Off leaves the conversation hierarchy and source copy usable"
                <| fun () ->
                    task {
                        let preferences =
                            { ClientPreferences.defaults with
                                colorEnabled = false }

                        let palette = TerminalTheme.createForPreferences preferences Palette16 None
                        let user = entry "user" UserMessage "" "Request" true
                        let reason = entry "reason" Reasoning "Thinking" "check" true

                        let tool =
                            toolEntry "tool" "Read" "src/A.fs" "1 result" Galatea.Protocol.ItemState.Complete "result"

                        let refused =
                            toolEntry "refused" "Read" "secret.txt" "denied" Galatea.Protocol.ItemState.Refused "denied"

                        let waiting =
                            toolEntry "waiting" "Run" "test" "approval" Galatea.Protocol.ItemState.Waiting "pending"

                        let answer = entry "answer" AssistantMessage "" "Done" true

                        do!
                            withConversationActionsWithPalette
                                palette
                                40
                                20
                                [ user; reason; tool; refused; waiting; answer ]
                                "Done"
                                false
                                ignore
                                (fun view presentation copies _ _ _ _ cancellation ->
                                    task {
                                        Expect.stringContains
                                            presentation.Screen
                                            "> Request"
                                            "user source retains its prompt"

                                        Expect.stringContains
                                            presentation.Screen
                                            "  Thinking"
                                            "reasoning heading is visible"

                                        Expect.stringContains presentation.Screen "  └ result" "tool branch is visible"

                                        Expect.stringContains
                                            presentation.Screen
                                            "• Done"
                                            "assistant marker is visible"

                                        let cellAt value =
                                            let x, y = findText presentation value
                                            presentation.Cell(x - 1, y - 1) |> Option.get

                                        let hasBold (cell: TestCell) =
                                            cell.Attributes.HasFlag TextAttributes.Bold

                                        let reasoning = cellAt "Thinking"
                                        let action = cellAt "Read · src/A.fs"
                                        let target = cellAt "src/A.fs"
                                        let outcome = cellAt "1 result"
                                        let failure = cellAt "refused · Read"
                                        let waitingStatus = cellAt "waiting · Run"
                                        let _, requestY = findText presentation "Request"
                                        let topPadding = presentation.Cell(0, requestY - 2) |> Option.get
                                        let bottomPadding = presentation.Cell(0, requestY) |> Option.get
                                        Expect.equal topPadding.Text "─" "color Off marks the upper input boundary"
                                        Expect.equal bottomPadding.Text "─" "color Off marks the lower input boundary"

                                        Expect.isFalse
                                            topPadding.Background.HasValue
                                            "color Off input boundary keeps the default background"

                                        Expect.isFalse
                                            bottomPadding.Background.HasValue
                                            "color Off input boundary keeps the default background"

                                        Expect.isFalse
                                            reasoning.Foreground.HasValue
                                            "color Off uses terminal foreground"

                                        Expect.isFalse
                                            reasoning.Background.HasValue
                                            "color Off uses terminal background"

                                        Expect.isFalse (hasBold reasoning) "reasoning label stays quiet without color"
                                        Expect.isTrue (hasBold action) "tool action remains emphasized without color"
                                        Expect.isFalse (hasBold target) "tool path remains ordinary text"
                                        Expect.isFalse (hasBold outcome) "tool outcome remains ordinary text"

                                        Expect.isTrue
                                            (hasBold failure)
                                            "failure state remains emphasized without color"

                                        Expect.isTrue
                                            (hasBold waitingStatus)
                                            "waiting state remains emphasized without color"

                                        Expect.isFalse
                                            (hasBold (cellAt "secret.txt"))
                                            "failed tool target remains ordinary"

                                        Expect.isFalse (hasBold (cellAt "approval")) "waiting outcome remains ordinary"
                                        let answerX, answerY = findText presentation "Done"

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
                                        presentation.Push(sgr 0 1 1 'M')

                                        do!
                                            waitUntil presentation cancellation "mouse selection start" (fun () ->
                                                (view ()).Selection.IsSome)


                                        for column in [ 13; 14; 13; 14; 13; 14; 13; 14 ] do
                                            presentation.Push(sgr 32 column 1 'M')

                                        do!
                                            waitUntil presentation cancellation "right edge scrolling" (fun () ->
                                                (view ()).HorizontalOffset >= 8)

                                        do! presentation.WaitFor("HIJ", cancellation)
                                        presentation.Push(sgr 0 14 1 'm')

                                        do!
                                            waitUntil presentation cancellation "copy after edge drag" (fun () ->
                                                copies.Count = 1)


                                        return
                                            Expect.equal (copies.ToArray()) [| code |] "copy includes offscreen code"
                                    })

                    }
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
                                            waitUntil presentation cancellation "empty click" (fun () ->
                                                (view ()).Cursor.IsSome && (view ()).Selection.IsNone)

                                        Expect.equal copies.Count 0 "empty click does not invoke copy"
                                        setEntries [ { item with text = "alpha later" } ]
                                        do! presentation.WaitFor("alpha later", cancellation)
                                        Expect.equal copies.Count 0 "stream redraw does not invoke copy"
                                        let buttonX, buttonY = findText presentation "Action"
                                        presentation.Push(sgr 0 1 1 'M')

                                        do!
                                            waitUntil presentation cancellation "drag selection start" (fun () ->
                                                (view ()).Selection.IsSome)

                                        presentation.Push(sgr 32 (buttonX + 2) buttonY 'M')

                                        do!
                                            waitUntil presentation cancellation "drag selection extension" (fun () ->
                                                (view ()).SelectedText <> "")

                                        presentation.Push(sgr 0 (buttonX + 2) buttonY 'm')

                                        do!
                                            waitUntil presentation cancellation "copy on drag release" (fun () ->
                                                copies.Count = 1)

                                        return Expect.equal buttonClicks.Count 0 "button does not activate during drag"
                                    })

                    } ] ]
