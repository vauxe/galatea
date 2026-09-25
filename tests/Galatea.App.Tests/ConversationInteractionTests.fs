module Galatea.App.ConversationInteractionTests

open System
open System.Collections.Concurrent
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.App.TerminalInteractionTests
open Galatea.Tui
open Hex1b
open Hex1b.Events
open Hex1b.Widgets

let private entry id kind label text complete =
    { id = id
      kind = kind
      label = label
      text = text
      state = if complete then "complete" else "streaming"
      target = None
      complete = complete
      expanded = true }

let private waitUntil (presentation: TestPresentation) (cancellation: CancellationToken) description condition =
    while not (condition ()) do
        if cancellation.IsCancellationRequested then
            failtestf "Timed out waiting for %s. Screen: %s" description presentation.Screen

        Task.Delay(20, cancellation).GetAwaiter().GetResult()

let private sgr button column line final =
    sprintf "\u001b[<%d;%d;%d%c" button column line final

let private drag
    (presentation: TestPresentation)
    (view: TranscriptState)
    (copies: ConcurrentQueue<string>)
    startX
    startY
    endX
    endY
    cancellation
    =
    presentation.Push(sgr 0 startX startY 'M')
    waitUntil presentation cancellation "mouse selection start" (fun () -> view.Selection.IsSome)
    presentation.Push(sgr 32 endX endY 'M')
    waitUntil presentation cancellation "mouse selection extension" (fun () -> view.SelectedText <> "")
    presentation.Push(sgr 0 endX endY 'm')
    waitUntil presentation cancellation "one copy on release" (fun () -> copies.Count = 1)

let private withConversationCore width height entries visible withButton check =
    let view = TranscriptState()
    view.SetEntries entries
    let presentation = TestPresentation(width, height, TerminalCapabilities.Modern)
    let copies = ConcurrentQueue<string>()
    let expansions = ConcurrentQueue<string>()
    let buttonClicks = ConcurrentQueue<string>()
    let mutable app: Hex1bApp option = None
    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

    use terminal =
        Hex1bTerminal
            .CreateBuilder()
            .WithPresentation(presentation)
            .AddPresentationFilter(presentation)
            .WithHex1bApp(
                Action<Hex1bAppOptions>(fun options -> options.EnableDefaultCtrlCExit <- false),
                Func<Hex1bApp, Func<RootContext, Hex1bWidget>>(fun current ->
                    app <- Some current

                    Func<RootContext, Hex1bWidget>(fun ctx ->
                        let conversation =
                            ConversationView.widget view copies.Enqueue expansions.Enqueue ignore ignore ignore ignore
                            |> fun widget -> widget.MetricName("conversation").Fill()

                        if withButton then
                            ctx
                                .VStack(fun _ ->
                                    [| conversation.FillHeight()
                                       ctx
                                           .Button("Action")
                                           .OnClick(
                                               Action<ButtonClickedEventArgs>(fun _ ->
                                                   buttonClicks.Enqueue "clicked")
                                           )
                                           .FixedHeight(1) |])
                                .Fill()
                            :> Hex1bWidget
                        else
                            conversation))
            )
            .Build()

    let running = terminal.RunAsync cancellation.Token

    try
        presentation.WaitFor(visible, cancellation.Token).GetAwaiter().GetResult()

        check
            view
            presentation
            copies
            expansions
            buttonClicks
            (fun () -> app |> Option.iter _.Invalidate())
            cancellation.Token
    finally
        cancellation.Cancel()

        try
            running.GetAwaiter().GetResult() |> ignore
        with :? OperationCanceledException ->
            ()

let private withConversation width height entries visible check =
    withConversationCore
        width
        height
        entries
        visible
        false
        (fun view presentation copies expansions _ invalidate cancellation ->
            check view presentation copies expansions invalidate cancellation)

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
              [ testCase "long code remains reachable by Ctrl+End and arrows, and copies exact code text"
                <| fun _ ->
                    let code = "0123456789ABCDEFGHIJ-tail"

                    withConversation
                        16
                        4
                        [ entry "code" Message "" ("```fsharp\n" + code + "\n```") true ]
                        "0123456789"
                        (fun view presentation copies _ _ cancellation ->
                            presentation.Push("\u001b[1;5F")
                            presentation.WaitFor("-tail", cancellation).GetAwaiter().GetResult()
                            let x, y = findText presentation "-tail"
                            drag presentation view copies x y (x + 4) y cancellation
                            Expect.equal (copies.ToArray()) [| "-tail" |] "mouse copy preserves code punctuation"

                            presentation.Push("\u001b[1;5H")
                            presentation.WaitFor("0123456789", cancellation).GetAwaiter().GetResult()
                            presentation.Push(String.replicate 24 "\u001b[C")
                            presentation.WaitFor("-tail", cancellation).GetAwaiter().GetResult())
                testCase "wide table end and beginning are both reachable by keyboard"
                <| fun _ ->
                    let table =
                        "| Name | Very long heading | Final |\n| --- | --- | --- |\n| A | 123456789012345 | WIDE_END |"

                    withConversation
                        18
                        4
                        [ entry "table" Message "" table true ]
                        "Name"
                        (fun _ presentation _ _ _ cancellation ->
                            presentation.Push("\u001b[1;5F")
                            presentation.WaitFor("WIDE_END", cancellation).GetAwaiter().GetResult()
                            presentation.Push("\u001b[1;5H")
                            presentation.WaitFor("Name", cancellation).GetAwaiter().GetResult())
                testCase "SGR drag copies across messages once and keeps source range after streaming and resize"
                <| fun _ ->
                    let first = entry "a" Message "" "alpha" true
                    let second = entry "b" Message "" "beta" false

                    withConversation
                        24
                        4
                        [ first; second ]
                        "alpha"
                        (fun view presentation copies _ invalidate cancellation ->
                            drag presentation view copies 1 1 4 2 cancellation
                            Expect.equal (copies.ToArray()) [| "alpha\n\nbeta" |] "one copy from source ranges"
                            let selection = view.Selection
                            view.SetEntries [ first; { second with text = "beta later" } ]
                            invalidate ()
                            presentation.WaitFor("beta later", cancellation).GetAwaiter().GetResult()
                            presentation.Resize(3, 5)
                            waitUntil presentation cancellation "resize render" (fun () -> view.Rows[0].text = "alp")
                            Expect.equal view.Selection selection "actual reflow preserves source endpoints"
                            Expect.equal view.SelectedText "alpha\n\nbeta" "append and resize retain selection"
                            Expect.equal copies.Count 1 "redraw and stream do not copy again")
                testCase "dragging over expandable tool text does not activate its click action"
                <| fun _ ->
                    withConversation
                        24
                        4
                        [ entry "tool" Tool "Tool" "tool body" true
                          entry "reply" Message "" "reply" true ]
                        "tool body"
                        (fun view presentation copies expansions _ cancellation ->
                            drag presentation view copies 1 2 4 3 cancellation
                            Expect.equal expansions.Count 0 "drag did not expand the tool"
                            Expect.equal copies.Count 1 "drag still selected text")
                testCase "dragging beyond the right edge scrolls code and copies offscreen source"
                <| fun _ ->
                    let code = "0123456789ABCDEFGHIJ"

                    withConversation
                        12
                        3
                        [ entry "code" Message "" ("```\n" + code + "\n```") true ]
                        "0123456789"
                        (fun view presentation copies _ _ cancellation ->
                            presentation.Push(sgr 0 1 1 'M')

                            waitUntil presentation cancellation "mouse selection start" (fun () ->
                                view.Selection.IsSome)

                            for column in [ 13; 14; 13; 14; 13; 14; 13; 14 ] do
                                presentation.Push(sgr 32 column 1 'M')

                            waitUntil presentation cancellation "right edge scrolling" (fun () ->
                                view.HorizontalOffset >= 8)

                            presentation.WaitFor("HIJ", cancellation).GetAwaiter().GetResult()
                            presentation.Push(sgr 0 14 1 'm')
                            waitUntil presentation cancellation "copy after edge drag" (fun () -> copies.Count = 1)
                            Expect.equal (copies.ToArray()) [| code |] "copy includes offscreen code")
                testCase "reverse drag across a soft wrap keeps joined emoji intact without a newline"
                <| fun _ ->
                    withConversation
                        4
                        4
                        [ entry "unicode" Message "" "ab👩‍💻cd" true ]
                        "ab"
                        (fun view presentation copies _ _ cancellation ->
                            Expect.equal view.Rows.Length 2 "text wraps after the joined emoji"
                            drag presentation view copies 2 2 2 1 cancellation
                            Expect.equal (copies.ToArray()) [| "b👩‍💻c" |] "reverse range uses source graphemes")
                testCase "empty click and redraw do not copy; drag over a button does not activate it"
                <| fun _ ->
                    let item = entry "a" Message "" "alpha" true

                    withConversationCore
                        20
                        4
                        [ item ]
                        "alpha"
                        true
                        (fun view presentation copies _ buttonClicks invalidate cancellation ->
                            presentation.Push(sgr 0 2 1 'M')
                            presentation.Push(sgr 0 2 1 'm')

                            waitUntil presentation cancellation "empty click" (fun () ->
                                view.Cursor.IsSome && view.Selection.IsNone)

                            Expect.equal copies.Count 0 "empty click does not invoke copy"

                            view.SetEntries [ { item with text = "alpha later" } ]
                            invalidate ()
                            presentation.WaitFor("alpha later", cancellation).GetAwaiter().GetResult()
                            Expect.equal copies.Count 0 "stream redraw does not invoke copy"

                            let buttonX, buttonY = findText presentation "Action"
                            presentation.Push(sgr 0 1 1 'M')

                            waitUntil presentation cancellation "drag selection start" (fun () ->
                                view.Selection.IsSome)

                            presentation.Push(sgr 32 (buttonX + 2) buttonY 'M')

                            waitUntil presentation cancellation "drag selection extension" (fun () ->
                                view.SelectedText <> "")

                            presentation.Push(sgr 0 (buttonX + 2) buttonY 'm')
                            waitUntil presentation cancellation "copy on drag release" (fun () -> copies.Count = 1)
                            Expect.equal buttonClicks.Count 0 "button does not activate during drag") ] ]
