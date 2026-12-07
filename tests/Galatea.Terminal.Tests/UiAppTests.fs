module Galatea.Terminal.UiAppTests

open System.Collections.Immutable
open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Terminal

let private waitUntil (description: string) (condition: unit -> bool) =
    task {
        let timer = Stopwatch.StartNew()

        while not (condition ()) do
            if timer.Elapsed > TimeSpan.FromSeconds 5. then
                failtestf "Timed out waiting for %s" description

            do! System.Threading.Tasks.Task.Delay(10)

        return ()
    }

let private waitScreen (device: TestTerminalDevice) (text: string) =
    task {
        let timer = Stopwatch.StartNew()

        while not (device.Contains text) do
            if timer.Elapsed > TimeSpan.FromSeconds 5. then
                failtestf "Timed out waiting for %O. Screen:\n%s" text device.Text

            do! System.Threading.Tasks.Task.Delay(10)

        return ()
    }

let private observeScreen (device: TestTerminalDevice) =
    let mutable committed: string array = [||]

    let commitFrame (timing, layout: PresentedLayout) =
        device.ReadFrame(timing, layout.Root.Bounds, fun screen -> Array.init screen.Height screen.RowText)
        |> Option.iter (fun rows -> Volatile.Write(&committed, rows))

    let waitForFrame (expected: string) =
        task {
            let mutable rows = [||]

            do!
                waitUntil $"committed text {expected}" (fun () ->
                    rows <- Volatile.Read(&committed)

                    rows
                    |> Array.exists (fun row -> row.Contains(expected, StringComparison.Ordinal)))

            return rows
        }

    commitFrame, waitForFrame

let private onDedicatedThread action =
    Task.Factory.StartNew(
        Action(action),
        CancellationToken.None,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default
    )

// F12 follows the tested input through the same decoder and dispatch queue.
type private InputCheckpoint(device: TestTerminalDevice) =
    let reached = new SemaphoreSlim(0, 1)
    let mutable onActivity: Action | null = null

    member _.OnNextActivity action =
        Volatile.Write(&onActivity, Action action)

    member _.Activity() =
        Interlocked.Exchange(&onActivity, null)
        |> Option.ofObj
        |> Option.iter _.Invoke()

    member _.Bind element =
        element
        |> Ui.bind (fun bindings -> bindings.Bind("F12", fun () -> reached.Release() |> ignore))

    member _.Push input =
        task {
            device.Push(input + "\u001b[24~")
            let! handled = reached.WaitAsync(TimeSpan.FromSeconds 3.)
            Expect.isTrue handled "input was dispatched through the checkpoint"
        }

    interface IDisposable with
        member _.Dispose() = reached.Dispose()

type private Sample() =
    member val Editor = TextEditor() with get, set
    member val Activated = ResizeArray<string>()
    member val Selected = 0 with get, set
    member val Dialog = false with get, set
    member val Dismissed = 0 with get, set

let private view (sample: Sample) () =
    let navigation (bindings: Bindings) =
        bindings.Bind("Tab", bindings.Focus.FocusNext)
        bindings.Bind("Shift+Tab", bindings.Focus.FocusPrevious)

    let screen =
        Ui.vertical
            [
                Ui.text "Title"
                Ui.editor
                    {
                        Editor = sample.Editor
                        OnChange = fun editor -> sample.Editor <- editor
                        Prompt = "> "
                        PromptStyle = Style.Default
                        ShowPlaceholderWhenFocused = false
                        Placeholder = "Type here"
                        Wrap = true
                        Multiline = true
                        MinimumRows = 1
                        MaximumRows = 3
                    }
                |> Ui.key "editor"
                |> Ui.region "composer"
                Ui.button "OK" (fun () -> sample.Activated.Add "ok") |> Ui.key "ok"
                Ui.listBox
                    {
                        Items = [ "first"; "second"; "third" ] |> ImmutableArray.CreateRange
                        StyledRanges = Map.empty
                        ValueColumns = ImmutableArray.Empty
                        SectionHeaders = Set.empty
                        Dividers = Set.empty
                        ActivateOnClick = true
                        ActiveWhenUnfocused = false
                        ViewKey = None
                        Selected = sample.Selected
                        OnFocus = fun index -> sample.Selected <- index
                        OnActivate = fun index -> sample.Activated.Add(sprintf "item %d" index)
                    }
                |> Ui.key "list"
                |> Ui.fixedHeight 3
            ]
        |> Ui.fill

    let layers =
        [
            Ui.layer screen
            if sample.Dialog then
                Ui.scrimModal
                    (Some(fun () ->
                        sample.Dismissed <- sample.Dismissed + 1
                        sample.Dialog <- false))
                    (Ui.placed
                        10
                        2
                        (Ui.border
                            {
                                Style = Style.Default
                                FocusedStyle = None
                                Title = ""
                            }
                            (Ui.button "Close" (fun () -> sample.Dialog <- false) |> Ui.key "close")
                         |> Ui.fixedWidth 12
                         |> Ui.fixedHeight 3))
        ]

    Ui.layers layers |> Ui.bind navigation

let private start (device: TestTerminalDevice) (sample: Sample) =
    let commitFrame, waitForFrame = observeScreen device

    let app =
        UiApp(device, (fun () -> UiFrame.Plain(view sample ())), frameCommitted = commitFrame)

    let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
    let running = app.RunAsync cancellation.Token
    app, running, cancellation, waitForFrame

let private finish (app: UiApp) (running: Task) (cancellation: CancellationTokenSource) =
    task {
        use _owned = cancellation
        app.Stop()

        let! awaited3 =
            Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

        if not (awaited3) then
            failtest "The loop did not stop."

    }

let private withRunning app running cancellation action =
    withAsyncCleanup action (fun () -> finish app running cancellation)

type private FaultingDevice
    (
        inner: TestTerminalDevice,
        ?failStart: bool,
        ?failRead: bool,
        ?failRestoreWrite: bool,
        ?onRead: CancellationToken -> unit
    ) =
    let mutable stopped = false

    member _.Stopped = stopped

    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size

        member _.Start() =
            if defaultArg failStart false then
                raise (IO.IOException "startup failed")

            (inner :> ITerminalDevice).Start()

        member _.Stop() =
            stopped <- true
            (inner :> ITerminalDevice).Stop()

        member _.Read(token) =
            onRead |> Option.iter (fun register -> register token)

            if defaultArg failRead false then
                Task.FromException<byte array>(IO.IOException "input failed")
            else
                (inner :> ITerminalDevice).Read token

        member _.Write(text, cancellation) =
            if defaultArg failRestoreWrite false && text.Contains "\u001b[?1049l" then
                raise (IO.IOException "output failed during restore")

            (inner :> ITerminalDevice).Write(text, cancellation)

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

type private LifecycleDevice(inner: TestTerminalDevice, onStart: unit -> unit, onStop: unit -> unit) =
    let mutable starts = 0
    let mutable stops = 0
    member _.Starts = Volatile.Read(&starts)
    member _.Stops = Volatile.Read(&stops)

    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size

        member _.Start() =
            Interlocked.Increment(&starts) |> ignore
            onStart ()
            (inner :> ITerminalDevice).Start()

        member _.Stop() =
            Interlocked.Increment(&stops) |> ignore
            onStop ()
            (inner :> ITerminalDevice).Stop()

        member _.Read(token) = (inner :> ITerminalDevice).Read token

        member _.Write(text, token) =
            (inner :> ITerminalDevice).Write(text, token)

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

let private awaitRun (running: Task) =
    task { return! running.WaitAsync(TimeSpan.FromSeconds 5.) }

let private hold (entered: ManualResetEventSlim) (release: ManualResetEventSlim) () =
    entered.Set()
    Expect.isTrue (release.Wait(TimeSpan.FromSeconds 5.)) "lifecycle gate is released"

// These fixtures deliberately block synchronous device startup; they must not wait for a shared pool worker.
let private startBlocked (app: UiApp) token =
    Task.Factory
        .StartNew(
            Func<Task>(fun () -> app.RunAsync token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        )
        .Unwrap()

type private BlockingFrameDevice
    (
        inner: TestTerminalDevice,
        writing: ManualResetEventSlim,
        release: ManualResetEventSlim,
        ?failFrame: bool,
        ?frameMarker: string,
        ?partialOutput: string
    ) =
    let threads = Collections.Concurrent.ConcurrentDictionary<int, byte>()
    let mutable active = 0
    let mutable stopped = false
    let mutable overlap = false
    let mutable stoppedDuringWrite = false
    member _.WriterThreads = threads.Count
    member _.Overlapped = overlap
    member _.Stopped = stopped
    member _.StoppedDuringWrite = stoppedDuringWrite

    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size
        member _.Start() = (inner :> ITerminalDevice).Start()

        member _.Stop() =
            stoppedDuringWrite <- Volatile.Read(&active) <> 0
            stopped <- true
            (inner :> ITerminalDevice).Stop()

        member _.Read(token) = (inner :> ITerminalDevice).Read token

        member _.Write(text, cancellation) =
            threads.TryAdd(Environment.CurrentManagedThreadId, 0uy) |> ignore

            if Interlocked.Increment(&active) <> 1 then
                overlap <- true

            try
                if text.Contains(defaultArg frameMarker "BLOCK", StringComparison.Ordinal) then
                    writing.Set()
                    release.Wait(cancellation)

                    if defaultArg failFrame false then
                        (inner :> ITerminalDevice)
                            .Write(defaultArg partialOutput "\u001b[?2026h\u001b[2J", cancellation)

                        raise (IO.IOException "partial frame failed")

                (inner :> ITerminalDevice).Write(text, cancellation)
            finally
                Interlocked.Decrement(&active) |> ignore

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

type private CountingInputDevice(inner: TestTerminalDevice, onRead: int -> unit) =
    let mutable reads = 0

    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size
        member _.Start() = (inner :> ITerminalDevice).Start()
        member _.Stop() = (inner :> ITerminalDevice).Stop()

        member _.Read(token) =
            task {
                let! bytes = (inner :> ITerminalDevice).Read token

                if bytes.Length = 8192 then
                    onRead (Interlocked.Increment(&reads))

                return bytes
            }

        member _.Write(text, token) =
            (inner :> ITerminalDevice).Write(text, token)

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

let private withClipboardApp (app: UiApp) exercise =
    task {
        use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
        let running = app.RunAsync lifetime.Token

        do!
            withAsyncCleanup (fun () -> exercise lifetime.Token) (fun () ->
                task {
                    app.Stop()
                    do! running.WaitAsync(TimeSpan.FromSeconds 2.)
                })
    }


let private selectionTests =
    let press x y =
        sprintf "\u001b[<0;%d;%dM" (x + 1) (y + 1)

    let release x y =
        sprintf "\u001b[<0;%d;%dm" (x + 1) (y + 1)

    let drag x y =
        sprintf "\u001b[<32;%d;%dM" (x + 1) (y + 1)

    let isSelected (device: TestTerminalDevice) x y =
        device.Read(fun screen -> (screen[x, y].Style.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))

    let run view action =
        task {
            let device = TestTerminalDevice(32, 5)
            let copies = Collections.Concurrent.ConcurrentQueue<string>()
            use checkpoint = new InputCheckpoint(device)
            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
            let commitFrame, waitForFrame = observeScreen device

            let app =
                UiApp(
                    device,
                    (fun () -> UiFrame.Plain(view () |> checkpoint.Bind)),
                    onCopyFrameText = copies.Enqueue,
                    userActivity = checkpoint.Activity,
                    frameCommitted = commitFrame
                )

            let running = app.RunAsync cancellation.Token

            do!
                withAsyncCleanup (fun () -> action device app checkpoint copies waitForFrame) (fun () ->
                    task {
                        app.Stop()
                        do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                    })
        }

    testList
        "frame selection/unit"
        [
            testCaseTask "stationary click waits for release and moved releases copy once"
            <| fun () ->
                let mutable clicks = 0

                let view () =
                    Ui.button "alpha beta" (fun () -> clicks <- clicks + 1) |> Ui.key "button"

                run view (fun device _ checkpoint copies waitForFrame ->
                    task {
                        let! _ = waitForFrame "alpha beta"
                        do! checkpoint.Push(press 1 0)
                        Expect.equal clicks 0 "press alone does not activate"
                        // The synchronization key cancels the held gesture; start a fresh click.
                        device.Push(press 1 0 + release 1 0)
                        do! waitUntil "stationary click" (fun () -> clicks = 1)

                        device.Push(press 1 0 + release 5 0)
                        do! waitUntil "copy without a motion packet" (fun () -> copies.Count = 1)
                        Expect.equal (copies.ToArray()) [| "alpha" |] "copy uses the inclusive release coordinate"
                        Expect.equal clicks 1 "drag suppresses activation"

                        device.Push(press 3 0 + drag 5 0 + drag 3 0 + release 3 0)
                        do! waitUntil "latched drag returning to its origin" (fun () -> copies.Count = 2)
                        Expect.equal (copies.ToArray()) [| "alpha"; "p" |] "returning to the anchor selects one cell"
                        Expect.equal clicks 1 "a returned drag cannot turn into a click"
                    })

            testCaseTask "outside-modal presses are stationary dismissals or drags"
            <| fun () ->
                let mutable dismissals = 0

                let view () =
                    Ui.layers
                        [
                            Ui.layer (Ui.text "behind modal")
                            Ui.scrimModal
                                (Some(fun () -> dismissals <- dismissals + 1))
                                (Ui.placed 17 1 (Ui.text "Modal" |> Ui.fixedWidth 5 |> Ui.focusScope |> Ui.key "modal"))
                        ]

                run view (fun device _ _ copies waitForFrame ->
                    task {
                        let! _ = waitForFrame "Modal"
                        device.Push(press 0 0 + release 5 0)
                        do! waitUntil "outside drag copy" (fun () -> copies.Count = 1)
                        Expect.equal dismissals 0 "drag never dismisses the modal"
                        device.Push(press 3 0 + release 3 0)
                        do! waitUntil "stationary outside release" (fun () -> dismissals = 1)
                    })

            testCaseTask "a frame drag shows a highlight and cancels copy after a committed text mutation"
            <| fun () ->
                let mutable label = "alpha beta"
                let view () = Ui.text label

                run view (fun device app checkpoint copies waitForFrame ->
                    task {
                        let! _ = waitForFrame "alpha beta"
                        device.Push(press 0 0 + drag 4 0)
                        do! waitUntil "live highlight" (fun () -> isSelected device 2 0)
                        app.Post(fun () -> label <- "omega beta")
                        let! _ = waitForFrame "omega beta"
                        do! checkpoint.Push(release 4 0)
                        Expect.isEmpty copies "selected cells changed after press"
                        Expect.isFalse (isSelected device 2 0) "stale highlight disappears"
                    })

            testCaseTask "clicking a repainted passive word starts a new click sequence"
            <| fun () ->
                let mutable label = "alpha"

                run (fun () -> Ui.text label) (fun device app checkpoint copies waitForFrame ->
                    task {
                        let! _ = waitForFrame "alpha"

                        checkpoint.OnNextActivity(fun () -> app.Post(fun () -> label <- "omega"))

                        let click = press 2 0 + release 2 0
                        device.Push click
                        let! _ = waitForFrame "omega"
                        do! checkpoint.Push click
                        Expect.isEmpty copies "the two clicks hit different words"

                        device.Push(click + click)
                        do! waitUntil "double click on the same word" (fun () -> copies.Count = 1)
                        Expect.sequenceEqual copies [ "omega" ] "a fresh double click copies the new word"
                    })

            testCaseTask "passive double click copies one word and selection clears across input boundaries"
            <| fun () ->
                let mutable modal = false

                let view () =
                    Ui.layers
                        [
                            Ui.layer (Ui.text "alpha /tmp/a_b.fs 中文")
                            if modal then
                                Ui.scrimModal None (Ui.placed 17 1 (Ui.text "Modal" |> Ui.fixedWidth 5))
                        ]

                run view (fun device app checkpoint copies waitForFrame ->
                    task {
                        let! _ = waitForFrame "alpha /tmp/a_b.fs"

                        let select count =
                            task {
                                device.Push(press 6 0 + release 16 0)
                                do! waitUntil "selection copied" (fun () -> copies.Count = count)
                                do! waitUntil "retained highlight" (fun () -> isSelected device 8 0)
                            }

                        let cleared () =
                            waitUntil "highlight cleared" (fun () -> not (isSelected device 8 0))

                        let click = press 8 0 + release 8 0
                        device.Push(click + click)
                        do! waitUntil "double-click copy" (fun () -> copies.Count = 1)
                        Expect.equal (copies.ToArray()) [| "/tmp/a_b.fs" |] "double click copies the whole path"
                        do! waitUntil "word highlight" (fun () -> isSelected device 8 0)
                        do! checkpoint.Push ""
                        do! cleared ()

                        do! select 2
                        device.Push "\u001b[O"
                        do! cleared ()
                        device.Push "\u001b[I"

                        do! select 3
                        device.Resize(31, 5)
                        do! cleared ()

                        do! select 4
                        app.Post(fun () -> modal <- true)
                        let! _ = waitForFrame "Modal"
                        do! cleared ()
                    })

            testCaseTask "replacing an identically rendered list row cancels its pending activation"
            <| fun () ->
                let mutable rowKey = "first"
                let mutable activated = []
                let mutable marker = "initial"

                let view () =
                    let key = rowKey

                    Ui.vertical
                        [
                            Ui.listBox
                                {
                                    Items = [ "identical row" ] |> ImmutableArray.CreateRange
                                    SectionHeaders = Set.empty
                                    Dividers = Set.empty
                                    ActivateOnClick = true
                                    StyledRanges = Map.empty
                                    ValueColumns = ImmutableArray.Empty
                                    ActiveWhenUnfocused = false
                                    ViewKey = None
                                    Selected = 0
                                    OnFocus = ignore
                                    OnActivate = fun _ -> activated <- key :: activated
                                }
                            |> Ui.key "list"
                            |> Ui.pointerRows [ Some key ]
                            Ui.text marker
                        ]

                run view (fun device app checkpoint _ waitForFrame ->
                    task {
                        let! _ = waitForFrame "initial"

                        let pressed =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        checkpoint.OnNextActivity(fun () -> pressed.TrySetResult() |> ignore)
                        device.Push(press 4 0)
                        do! pressed.Task.WaitAsync(TimeSpan.FromSeconds 3.)

                        app.Post(fun () ->
                            rowKey <- "second"
                            marker <- "updated")

                        let! _ = waitForFrame "updated"
                        do! checkpoint.Push(release 4 0)
                        Expect.isEmpty activated "a reused list key and label do not identify the same row"

                        device.Push(press 4 0 + release 4 0)
                        do! waitUntil "new row activation" (fun () -> activated = [ "second" ])
                    })

            testCaseTask "an element's drag handles a moved release before frame fallback"
            <| fun () ->
                let moves = Collections.Concurrent.ConcurrentQueue<MouseArgs>()
                let mutable finishes = 0

                let view () =
                    Ui.canvas
                        {
                            Measure = fun _ -> 1
                            Focusable = true
                            Draw = fun painter -> painter.Write(0, 0, "owned text", Style.Default) |> ignore
                        }
                    |> Ui.key "stage"
                    |> Ui.bind (fun bindings ->
                        bindings.Drag <-
                            Some(fun _ ->
                                Some
                                    {
                                        Move = moves.Enqueue
                                        Wheel = None
                                        Finish = fun _ -> finishes <- finishes + 1
                                    }))

                run view (fun device _ _ copies waitForFrame ->
                    task {
                        let! _ = waitForFrame "owned text"
                        device.Push("\u001b[<4;1;1M\u001b[<36;6;1M\u001b[<4;7;1m")
                        do! waitUntil "owned finish" (fun () -> finishes = 1)
                        Expect.equal moves.Count 1 "the frame fallback does not synthesize owned drag motion"
                        let moved = moves.ToArray()[0]

                        Expect.equal
                            (moved.LocalColumn, moved.Modifiers)
                            (5, Modifiers.Shift)
                            "stage pan keeps its modifiers"

                        Expect.isEmpty copies "the frame does not copy an owned drag"
                    })
        ]

let tests =
    testList
        "ui app"
        [
            selectionTests
            testList
                "unit"
                [
                    testCaseTask "keypress arranges once and same-button hover reuses the committed frame"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 5)
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            use updated = new SemaphoreSlim(0)
                            let commitFrame, waitForFrame = observeScreen device
                            let mutable label = "Before"
                            let mutable layouts = 0

                            let observed =
                                TaskCompletionSource<int * int64>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable composition = fun () -> 0L

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        Interlocked.Increment(&layouts) |> ignore

                                        Ui.vertical
                                            [
                                                Ui.button label ignore |> Ui.key "button"
                                                Ui.button "Second" ignore |> Ui.key "second"
                                            ]
                                        |> Ui.bind (fun bindings ->
                                            bindings.Bind("F2", fun () -> label <- "After")
                                            bindings.Bind("F3", fun () -> observed.SetResult(layouts, composition ())))
                                        |> UiFrame.Plain),
                                    afterUpdate = (fun () -> updated.Release() |> ignore),
                                    frameInterval = TimeSpan.Zero,
                                    frameCommitted = commitFrame
                                )

                            composition <- fun () -> app.CompositionSequence
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! _ = waitForFrame "Before"
                                        let initial = Volatile.Read(&layouts)
                                        device.Push "OQ"
                                        let! _ = waitForFrame "After"

                                        Expect.equal
                                            (Volatile.Read(&layouts) - initial)
                                            1
                                            "input and render share one layout"

                                        do! updated.WaitAsync cancellation.Token

                                        let move x y =
                                            task {
                                                device.Push(sprintf "[<35;%d;%dM" x y)
                                                do! updated.WaitAsync cancellation.Token
                                            }

                                        let beforeHover = app.CompositionSequence
                                        do! move 1 1

                                        do!
                                            waitUntil "first hover frame" (fun () ->
                                                app.CompositionSequence > beforeHover)

                                        let entered = app.CompositionSequence
                                        let hoveredLayouts = Volatile.Read(&layouts)
                                        do! move 2 1
                                        device.Push "\u001bOR"
                                        let! layoutsAtKey, within = observed.Task.WaitAsync cancellation.Token
                                        Expect.equal within entered "moving inside the button did not compose a frame"

                                        Expect.equal
                                            layoutsAtKey
                                            hoveredLayouts
                                            "the next key reused the cached layout"

                                        do! updated.WaitAsync cancellation.Token
                                        let beforeSecond = app.CompositionSequence
                                        do! move 2 2

                                        do!
                                            waitUntil "second hover frame" (fun () ->
                                                app.CompositionSequence > beforeSecond)
                                    })
                        }

                    testCase "pointer selection uses the current prompt with a retained editor binding"
                    <| fun () ->
                        let bounds = { X = 0; Y = 0; Width = 20; Height = 1 }
                        let mutable editor = TextEditor "one two"

                        let arrange prompt =
                            Ui.editor
                                {
                                    Editor = editor
                                    OnChange = fun next -> editor <- next
                                    Prompt = prompt
                                    PromptStyle = Style.Default
                                    ShowPlaceholderWhenFocused = false
                                    Placeholder = ""
                                    Wrap = false
                                    Multiline = false
                                    MinimumRows = 1
                                    MaximumRows = 1
                                }
                            |> Ui.key "editor"
                            |> fun element -> UiLayout.arrange UiViewState.Empty "editor" element bounds bounds

                        let focus =
                            { new IFocusControl with
                                member _.FocusNext() = ()
                                member _.FocusPrevious() = ()
                                member _.FocusVertical _ = ()
                                member _.FocusHorizontal _ = ()
                                member _.Focus _ = ()
                            }

                        let bindings = Bindings(focus, bounds)
                        let interaction = UiInteractionState.Empty

                        UiDefaults.bind
                            (fun () -> arrange ">>> ")
                            ignore
                            (fun () -> interaction)
                            interaction.View
                            ignore
                            (arrange "")
                            bindings

                        let mouse =
                            {
                                Column = 4
                                Row = 0
                                LocalColumn = 4
                                LocalRow = 0
                                Bounds = bounds
                                Button = MouseButton.Left
                                Modifiers = Modifiers.None
                                ClickCount = 1
                            }

                        Expect.isSome (bindings.Drag.Value mouse) "the current editor accepts the press"
                        Expect.equal editor.Cursor 0 "drag starts at the first character after the live prompt"
                        bindings.DoubleClick.Value { mouse with ClickCount = 2 }
                        Expect.equal editor.SelectedText "one" "double-click selects the word under the live prompt"

                    testCase "a wide cell straddling a zero-width clip leaves both columns untouched"
                    <| fun () ->
                        let buffer = CellBuffer(4, 1)
                        buffer.Write(0, 0, "abcd", Style.Default) |> ignore
                        let bounds = { X = 0; Y = 0; Width = 4; Height = 1 }
                        let painter = Painter(buffer, bounds, { bounds with X = 2; Width = 0 })

                        painter.PlaceCell(
                            1,
                            0,
                            { Cell.blank with
                                Text = "界"
                                Width = 2
                            }
                        )

                        Expect.equal buffer[1, 0].Text "b" "left side of the empty clip"
                        Expect.equal buffer[2, 0].Text "c" "right side of the empty clip"
                ]
            testList
                "integration"
                [
                    testCaseTask "lifecycle admits startup posts but rejects idle and stopped posts"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 3)
                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            use executed = new ManualResetEventSlim(false)
                            let device = LifecycleDevice(inner, hold entered release, ignore)
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                            Expect.isFalse (app.TryPost ignore) "idle work is refused"
                            Expect.throwsT<InvalidOperationException> (fun () -> app.Post ignore) "Post reports refusal"
                            app.Stop()
                            app.Invalidate()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = startBlocked app cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! awaited4 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    entered.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited4) "startup entered"
                                            Expect.isFalse app.Running "startup is not active presentation"
                                            Expect.isTrue (app.TryPost executed.Set) "startup work belongs to this run"
                                            release.Set()

                                            let! awaited5 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    executed.WaitHandle,
                                                    TimeSpan.FromSeconds 3.
                                                )

                                            Expect.isTrue (awaited5) "startup work executes"
                                            return! waitScreen inner "READY"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            release.Set()
                                            return! awaitRun running
                                        }))

                            Expect.isFalse (app.TryPost ignore) "stopped work is refused"
                            Expect.equal device.Stops 1 "device restored once"
                        }

                    testCaseTask "lifecycle rejects duplicate startup and preserves stop during Start"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 3)
                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = LifecycleDevice(inner, hold entered release, ignore)
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = startBlocked app cancellation.Token
                            let mutable executed = false

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! awaited7 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    entered.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited7) "startup entered"

                                            do!
                                                (Galatea.TestSupport.throwsTask<InvalidOperationException>
                                                    (fun () ->
                                                        task {
                                                            return! awaitRun (app.RunAsync CancellationToken.None)
                                                        })
                                                    "a second run cannot replace the first inbox")

                                            Expect.isTrue
                                                (app.TryPost(fun () -> executed <- true))
                                                "original inbox remains open"

                                            app.Stop()

                                            return
                                                Expect.isFalse
                                                    (app.TryPost ignore)
                                                    "Stop closes admission synchronously"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            release.Set()
                                            return! awaitRun running
                                        }))

                            Expect.equal device.Starts 1 "duplicate did not touch the device"
                            Expect.equal device.Stops 1 "partial startup was restored"
                            Expect.equal inner.Output "" "cancelled Start never enters terminal modes"
                            Expect.isFalse executed "stop abandons pending work"
                            Expect.isFalse app.Running "run finished"
                        }

                    testCaseTask "lifecycle keeps the render failure when stopping input also fails"
                    <| fun () ->
                        task {
                            let primary = IO.IOException "Render failed."
                            let secondary = InvalidOperationException "Input stop failed."
                            let inner = TestTerminalDevice(24, 3)

                            let device =
                                FaultingDevice(
                                    inner,
                                    onRead = (fun token -> token.Register(fun () -> raise secondary) |> ignore)
                                )

                            let app = UiApp(device, (fun () -> raise primary), environment = (fun _ -> None))

                            try
                                do! awaitRun (app.RunAsync CancellationToken.None)
                                failtest "The render error should reach the caller."
                            with :? IO.IOException as observed ->
                                Expect.isTrue (obj.ReferenceEquals(observed, primary)) "stop preserves the render error"
                                let cleanup = nonNull observed.Data["Terminal stop"] :?> AggregateException
                                Expect.equal cleanup.InnerException secondary "the stop failure remains available"

                            Expect.isTrue device.Stopped "device cleanup ran"
                            Expect.isFalse (inner.Read _.AlternateScreen) "the terminal was restored"
                        }

                    testCaseTask "lifecycle retains ownership through cleanup and isolates old parent cancellation"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 3)
                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = LifecycleDevice(inner, ignore, hold entered release)
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                            use firstCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let first = app.RunAsync firstCancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen inner "READY"

                                            do!
                                                (Galatea.TestSupport.throwsTask<InvalidOperationException>
                                                    (fun () ->
                                                        task {
                                                            return! awaitRun (app.RunAsync CancellationToken.None)
                                                        })
                                                    "an active run retains ownership")

                                            app.Stop()

                                            // The blocked device.Stop holds the pool worker that resumes the run.
                                            // Observe cleanup from a dedicated thread, then release the gate.
                                            do!
                                                Task.Factory.StartNew(
                                                    Action(fun () ->
                                                        try
                                                            Expect.isTrue
                                                                (entered.Wait(TimeSpan.FromSeconds 2.))
                                                                "cleanup entered"

                                                            Expect.isFalse app.Running "stopping is not running"
                                                            Expect.isFalse (app.TryPost ignore) "cleanup refuses work"

                                                            Expect.throwsT<InvalidOperationException>
                                                                (fun () ->
                                                                    (awaitRun (app.RunAsync CancellationToken.None))
                                                                        .GetAwaiter()
                                                                        .GetResult())
                                                                "cleanup retains ownership"
                                                        finally
                                                            release.Set()),
                                                    CancellationToken.None,
                                                    TaskCreationOptions.LongRunning,
                                                    TaskScheduler.Default
                                                )
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            release.Set()
                                            return! awaitRun first
                                        }))

                            use secondCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            use executed = new ManualResetEventSlim(false)
                            let second = app.RunAsync secondCancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitUntil "second run active" (fun () -> app.Running)
                                            firstCancellation.Cancel()

                                            Expect.isTrue
                                                (app.TryPost executed.Set)
                                                "old token cannot close the new inbox"

                                            let! awaited11 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    executed.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            return Expect.isTrue (awaited11) "new run still dispatches"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            return! awaitRun second
                                        }))

                            Expect.equal device.Starts 2 "only admitted runs start"
                            Expect.equal device.Stops 2 "each run restores the device"
                        }

                    testCaseTask "lifecycle releases ownership after startup failure"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 3)
                            let mutable fail = true

                            let start () =
                                if fail then
                                    raise (IO.IOException "startup failed")

                            let device = LifecycleDevice(inner, start, ignore)
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))

                            do!
                                (Galatea.TestSupport.throwsTask<IO.IOException>
                                    (fun () -> task { return! awaitRun (app.RunAsync CancellationToken.None) })
                                    "startup failure propagates")

                            Expect.isFalse (app.TryPost ignore) "failed run closes admission"
                            fail <- false
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () -> task { return! waitScreen inner "READY" })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            return! awaitRun running
                                        }))

                            Expect.equal device.Starts 2 "retry acquires ownership"
                            Expect.equal device.Stops 2 "failed and successful runs both clean up"
                        }

                    testCaseTask "lifecycle handles parent cancellation before and during startup"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 3)
                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = LifecycleDevice(inner, hold entered release, ignore)
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                            use cancelled = new CancellationTokenSource()
                            cancelled.Cancel()

                            let! rejected =
                                task {
                                    try
                                        do! awaitRun (app.RunAsync cancelled.Token)
                                        return false
                                    with :? OperationCanceledException ->
                                        return true
                                }

                            Expect.isTrue rejected "cancelled admission is reported"
                            Expect.equal device.Starts 0 "cancelled admission never starts"
                            Expect.equal device.Stops 0 "cancelled admission never stops an unused device"
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = startBlocked app cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! awaited13 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    entered.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited13) "startup entered"
                                            cancellation.Cancel()

                                            return
                                                Expect.isFalse
                                                    (app.TryPost ignore)
                                                    "parent cancellation closes admission"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            release.Set()
                                            return! awaitRun running
                                        }))

                            Expect.equal inner.Output "" "cancelled startup writes no terminal escapes"
                            Expect.equal device.Stops 1 "cancelled startup restores the device"
                        }

                    testCaseTask "lifecycle joins pending cancellation callbacks when stopping during suspension"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 3)
                            let device = LifecycleDevice(inner, ignore, ignore)
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text "READY")))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token
                            let mutable callbackRan = false
                            let mutable editorResultApplied = false
                            let mutable registration = Unchecked.defaultof<CancellationTokenRegistration>

                            do!
                                Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen inner "READY"

                                            app.Post(fun () ->
                                                app.Suspend(fun token ->
                                                    registration <- token.Register(fun () -> callbackRan <- true)
                                                    app.Stop()
                                                    Task.FromResult(fun () -> editorResultApplied <- true))
                                                |> ignore)

                                            do! awaitRun running

                                            Expect.isTrue
                                                callbackRan
                                                "run completion waits for the cancellation callback"

                                            Expect.equal device.Stops 1 "suspension restores the terminal once"

                                            Expect.isFalse
                                                editorResultApplied
                                                "stopping discards a completed editor result"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            do! awaitRun running
                                            registration.Dispose()
                                        })
                        }

                    testCaseTask "input layout and dragging never prepare a frame while output is pending"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(40, 10)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release)
                            use checkpoint = new InputCheckpoint(inner)
                            let sample = Sample()
                            let mutable marker = "READY"
                            let mutable clickedSnapshot = None
                            let mutable layouts, frames, beforeFrames, drags = 0, 0, 0, 0

                            let tree () =
                                let painted = marker

                                Ui.vertical
                                    [
                                        Ui.text marker
                                        Ui.canvas
                                            {
                                                Measure = (fun _ -> 1)
                                                Focusable = false
                                                Draw = ignore
                                            }
                                        |> Ui.key "drag"
                                        |> Ui.bind (fun bindings ->
                                            bindings.Drag <-
                                                Some(fun _ ->
                                                    Some
                                                        {
                                                            Move = (fun _ -> drags <- drags + 1)
                                                            Wheel = None
                                                            Finish = ignore
                                                        }))
                                        Ui.canvas
                                            {
                                                Measure = (fun _ -> 1)
                                                Focusable = false
                                                Draw = ignore
                                            }
                                        |> Ui.key "pixels"
                                        |> Ui.bind (fun bindings ->
                                            bindings.Click <- Some(fun _ -> clickedSnapshot <- Some painted))
                                        view sample ()
                                    ]
                                |> checkpoint.Bind

                            let beforeFrame = fun () -> beforeFrames <- beforeFrames + 1
                            let commitFrame, waitForFrame = observeScreen inner

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        layouts <- layouts + 1
                                        UiFrame.Plain(tree ())),
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true),
                                    frameDrawn = (fun _ -> frames <- frames + 1),
                                    frameCommitted = commitFrame
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "READY"
                                            app.Post(fun () -> marker <- "BLOCK")

                                            let! blocked =
                                                TestWait.ForSignal(writing.WaitHandle, TimeSpan.FromSeconds 3.)

                                            Expect.isTrue blocked "the next frame is waiting for output"
                                            let prepared = frames
                                            let preparedBeforeFrames = beforeFrames
                                            let oldLayouts = layouts
                                            do! checkpoint.Push "ab\u001b[D\u001b[200~c\u001b[201~"
                                            let bounds = app.Bounds("drag").Value
                                            let x, y = bounds.X + 1, bounds.Y + 1

                                            do!
                                                checkpoint.Push(
                                                    sprintf
                                                        "\u001b[<0;%d;%dM\u001b[<32;%d;%dM\u001b[<0;%d;%dm"
                                                        x
                                                        y
                                                        (x + 1)
                                                        y
                                                        (x + 1)
                                                        y
                                                )

                                            let pixelBounds = app.Bounds("pixels").Value

                                            do!
                                                checkpoint.Push(
                                                    sprintf
                                                        "\u001b[<0;%d;%dM\u001b[<0;%d;%dm"
                                                        (pixelBounds.X + 1)
                                                        (pixelBounds.Y + 1)
                                                        (pixelBounds.X + 1)
                                                        (pixelBounds.Y + 1)
                                                )

                                            Expect.equal
                                                clickedSnapshot
                                                (Some "READY")
                                                "pixel hit handlers belong to the displayed frame"

                                            Expect.equal
                                                sample.Editor.Text
                                                "acb"
                                                "keyboard and paste use current editor state"

                                            Expect.equal drags 1 "the displayed pointer target still owns the drag"
                                            Expect.isGreaterThan layouts oldLayouts "input rebuilt the current layout"
                                            Expect.equal frames prepared "input never draws another frame"

                                            Expect.equal
                                                beforeFrames
                                                preparedBeforeFrames
                                                "input does not invoke before-frame"

                                            release.Set()
                                            let! _ = waitForFrame "acb"
                                            return ()
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            app.Stop()
                                            do! awaitRun running
                                        }))
                        }

                    testCaseTask "updates publish before drawing and completion follows output"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 3)
                            let mutable value, published = 0, 0
                            let mutable completed = Unchecked.defaultof<UiFrameTiming>
                            use updated = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            use written = new ManualResetEventSlim(false)

                            let afterUpdate =
                                fun () ->
                                    published <- value

                                    if value = 42 then
                                        hold updated release ()

                            let firstFrame =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable composedValue = 0
                            let beforeFrame () = composedValue <- published

                            let frameCommitted (timing, layout: PresentedLayout) =
                                Expect.isSome
                                    (UiLayout.tryFind (fun node -> node.Element.Key = "value") layout.Root)
                                    "completion sees the committed frame"

                                if composedValue = 0 then
                                    firstFrame.TrySetResult() |> ignore

                                if composedValue = 42 then
                                    Expect.isTrue (device.Contains "42") "output has reached the device"
                                    completed <- timing
                                    written.Set()

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        UiFrame.Plain(((fun () -> Ui.text (string published) |> Ui.key "value")) ())),
                                    afterUpdate = afterUpdate,
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true),
                                    frameCommitted = frameCommitted
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! firstFrame.Task.WaitAsync(cancellation.Token)

                                            do!
                                                onDedicatedThread (fun () ->
                                                    try
                                                        app.Post(fun () -> value <- 42)

                                                        Expect.isTrue
                                                            (updated.Wait(TimeSpan.FromSeconds 2.))
                                                            "mutation is published without requiring a frame"

                                                        Expect.isSome
                                                            (app.Bounds "value")
                                                            "can observe committed layout during a paused update"

                                                        Expect.equal published 42 "the input snapshot is current"

                                                        Expect.isFalse
                                                            (device.Contains "42")
                                                            "drawing has not started"
                                                    finally
                                                        release.Set())

                                            let! awaited16 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    written.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited16) "the completed frame is observed"

                                            Expect.isTrue
                                                (completed.StartedAt <= completed.ComposedAt
                                                 && completed.ComposedAt <= completed.WrittenAt)
                                                "timestamps preserve stage order"

                                            return
                                                Expect.isGreaterThan
                                                    completed.OutputCharacters
                                                    0
                                                    "the observation describes actual output"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            app.Stop()

                                            let! awaited17 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited17) "loop stops"
                                        }))
                        }

                    testCaseTask "before-frame consumes the latest update before composition"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 3)
                            let mutable latest, consumed, callbacks = 0, -1, 0

                            use composing = new ManualResetEventSlim(false)
                            use observed = new ManualResetEventSlim(false)

                            let extraFrame =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let beforeFrame =
                                fun () ->
                                    consumed <- Volatile.Read(&latest)

                                    if consumed = 100 then
                                        hold composing observed ()

                                    if Interlocked.Increment(&callbacks) > 2 then
                                        extraFrame.TrySetResult() |> ignore

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        UiFrame.Plain(((fun () -> Ui.text (string consumed) |> Ui.key "value")) ())),
                                    frameInterval = TimeSpan.FromMilliseconds 100.,
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true)
                                )

                            use posted = new ManualResetEventSlim(false)
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen device "0"

                                            let observation =
                                                onDedicatedThread (fun () ->
                                                    try
                                                        Expect.isTrue
                                                            (composing.Wait(TimeSpan.FromSeconds 3.))
                                                            "before-frame reached"

                                                        Expect.isSome
                                                            (app.Bounds "value")
                                                            "display queries complete while composition is paused"
                                                    finally
                                                        observed.Set())

                                            app.Post(fun () ->
                                                for value in 1..100 do
                                                    Volatile.Write(&latest, value)
                                                    app.Invalidate()

                                                Expect.equal consumed 0 "notifications do not eagerly consume updates"
                                                posted.Set())

                                            let! awaited19 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    posted.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited19) "updates reach the UI loop"
                                            do! observation
                                            do! waitScreen device "100"
                                            let! redrew = TestWait.ForTask(extraFrame.Task, 150)
                                            Expect.isFalse redrew "idle output does not call the hook"

                                            Expect.equal
                                                (Volatile.Read(&callbacks))
                                                2
                                                "one scheduled frame consumes all pending updates"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited22 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited22) "loop stops"
                                        }))
                        }

                    testCaseTask "frame interval validates bounds and zero remains idle without changes"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 3)

                            for invalid in [ TimeSpan.FromTicks -1L; TimeSpan.FromSeconds 2. ] do
                                Expect.throwsT<ArgumentException>
                                    (fun () ->
                                        UiApp(
                                            device,
                                            (fun () -> UiFrame.Plain(((fun () -> Ui.text "idle")) ())),
                                            frameInterval = invalid
                                        )
                                        |> ignore)
                                    "invalid interval is rejected"

                            let mutable label = "idle"
                            let mutable idleFrames = 0

                            let extraFrame =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let beforeFrame =
                                fun () ->
                                    if label = "idle" then
                                        idleFrames <- idleFrames + 1

                                        if idleFrames > 1 then
                                            extraFrame.TrySetResult() |> ignore

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text label)) ())),
                                    frameInterval = TimeSpan.Zero,
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true)
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen device "idle"
                                            let! redrew = TestWait.ForTask(extraFrame.Task, 60)
                                            Expect.isFalse redrew "zero interval does not continuously redraw"

                                            app.Post(fun () -> label <- "updated")
                                            return! waitScreen device "updated"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited26 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited26) "zero interval still stops"
                                        }))
                        }

                    testCaseTask "pre-run invalidation cannot suppress an update after startup"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 3)
                            let mutable label = "before"
                            let app = UiApp(device, (fun () -> UiFrame.Plain(Ui.text label)))
                            app.Invalidate()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen device "before"
                                            label <- "after"
                                            app.Invalidate()
                                            return! waitScreen device "after"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited29 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited29) "loop stops"
                                        }))
                        }

                    testCaseTask "vertical editor movement keeps a cell column across short rows and reaches draft ends"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 5)
                            let mutable editor = (TextEditor "abcdef\nx\nabcdef").SetCursor 5

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange = fun next -> editor <- next
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 3
                                    }
                                |> Ui.key "editor"
                                |> Ui.fixedHeight 3

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            let press sequence position description =
                                task {
                                    device.Push sequence
                                    return! waitUntil description (fun () -> editor.Cursor = position)
                                }

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen device "abcdef"
                                            do! press "\u001b[B" 8 "down clamps to the short row"
                                            do! press "\u001b[B" 14 "down restores the preferred column"
                                            do! press "\u001b[A" 8 "up clamps to the short row"
                                            do! press "\u001b[A" 5 "up restores the preferred column"
                                            do! press "\u001b[D" 4 "left resets the preferred column"
                                            do! press "\u001b[B" 8 "down clamps after horizontal movement"
                                            do! press "\u001b[B" 13 "down uses the new preferred column"

                                            do! press "\u001b[B" 15 "down from the last row reaches the draft end"

                                            do! press "\u001b[A" 8 "up still traverses the short row"
                                            do! press "\u001b[A" 4 "up returns to the new preferred column"

                                            return! press "\u001b[A" 0 "up from the first row reaches the draft start"

                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited43 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited43) "loop stops"
                                        }))
                        }

                    testCaseTask "vertical movement crosses soft wraps at grapheme cell boundaries"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(4, 4)
                            let mutable editor = (TextEditor "a中e\u0301z123").SetCursor 2

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange = fun next -> editor <- next
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 4
                                    }
                                |> Ui.key "editor"
                                |> Ui.fixedHeight 4

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen device "a中"
                                            device.Push "\u001b[B"

                                            do!
                                                waitUntil "down to the same cell column after soft wrap" (fun () ->
                                                    editor.Cursor = 7)

                                            device.Push "\u001b[A"

                                            return!
                                                waitUntil "up to the boundary after the wide grapheme" (fun () ->
                                                    editor.Cursor = 2)

                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited47 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited47) "loop stops"
                                        }))
                        }

                    testCaseTask "the runtime probes, draws, edits, and places the terminal cursor for input methods"
                    <| fun () ->
                        task {
                            let device =
                                TestTerminalDevice(40, 10, background = (30uy, 37uy, 46uy), keyboard = true)

                            let sample = Sample()
                            let app, running, cancellation, _ = start device sample

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "> "

                                        Expect.equal
                                            app.Capabilities.Background
                                            (Some(30uy, 37uy, 46uy))
                                            "OSC 11 background"

                                        Expect.equal app.Capabilities.KeyboardFlags (Some 0) "keyboard flags answered"
                                        Expect.isTrue app.Capabilities.Output.SynchronizedOutput "DECRPM answered"
                                        Expect.isTrue (device.Read _.AlternateScreen) "alternate screen"

                                        Expect.equal
                                            (device.Read _.KeyboardFlags)
                                            5
                                            "disambiguation and alternate keys pushed"

                                        Expect.equal app.FocusedKey "editor" "first focusable element"
                                        Expect.equal app.FocusedRegion (Some "composer") "region of focus"

                                        Expect.isFalse
                                            (device.Contains "Type here")
                                            "focused empty input has no placeholder beneath IME"

                                        device.Push "\t"
                                        do! waitScreen device "Type here"
                                        device.Push "\u001b[Z"

                                        do!
                                            waitUntil "composer focus restored" (fun () ->
                                                app.FocusedKey = "editor" && not (device.Contains "Type here"))

                                        device.Push "中文 ok"
                                        do! waitScreen device "> 中文 ok"
                                        Expect.equal sample.Editor.Text "中文 ok" "typed text"

                                        do!
                                            waitUntil "cursor" (fun () ->
                                                device.Read(fun screen ->
                                                    screen.Cursor = struct (9, 1) && screen.CursorVisible))

                                        Expect.isFalse
                                            (device.Contains "Type here")
                                            "the placeholder hides while typing"

                                        device.Push "\u001b[D\u001b[D\u007f"
                                        do! waitUntil "deletion" (fun () -> sample.Editor.Text = "中文ok")
                                    })

                            Expect.isFalse (device.Read _.AlternateScreen) "main screen restored"
                            Expect.isTrue (device.Read _.CursorVisible) "cursor restored"
                            Expect.equal (device.Read _.KeyboardFlags) 0 "keyboard flags popped"
                            Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 1006)) "mouse reporting off"
                        }

                    testCaseTask "first frame draws resolved focus and traversal uses its replacement button"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(32, 4)
                            let mutable focusedKey = fun () -> ""

                            let view () =
                                let key = focusedKey ()
                                let second = if key = "" then "old" else "new"

                                Ui.vertical
                                    [
                                        Ui.text ("focus=" + key)
                                        Ui.button "First" ignore |> Ui.key "first"
                                        Ui.button second ignore |> Ui.key second
                                    ]

                            let mutable focusNext = ignore

                            let firstFrame =
                                TaskCompletionSource<string * string>(
                                    TaskCreationOptions.RunContinuationsAsynchronously
                                )

                            let frameCompleted _ =
                                if not firstFrame.Task.IsCompleted then
                                    focusNext ()
                                    firstFrame.SetResult((device.Text, focusedKey ()))

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCompleted = frameCompleted)

                            focusedKey <- fun () -> app.FocusedKey
                            focusNext <- app.FocusNext

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! screen, key = firstFrame.Task.WaitAsync cancellation.Token

                                        Expect.stringContains
                                            screen
                                            "focus=first"
                                            "the first committed frame draws the resolved key"

                                        Expect.isSome (app.Bounds "new") "the replacement button was drawn"
                                        Expect.equal key "new" "traversal uses the final layout"
                                    })
                        }

                    testCaseTask "posted focus changes are live inside the callback and published on return"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(32, 4)
                            let mutable state = UiInteractionState.Empty

                            let view () =
                                Ui.vertical [ for key in [ "one"; "two" ] -> Ui.button key ignore |> Ui.key key ]

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view ())),
                                    interaction = (fun () -> state),
                                    onInteractionChange = (fun next -> state <- next),
                                    frameCommitted = commitFrame
                                )


                            let inside =
                                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                            use release = new ManualResetEventSlim()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! _ = waitForFrame "one"

                                        try
                                            app.Post(fun () ->
                                                state <- { state with FocusedKey = "two" }
                                                inside.SetResult(app.FocusedKey)
                                                release.Wait cancellation.Token)

                                            let! key = inside.Task.WaitAsync cancellation.Token
                                            Expect.equal key "two" "the loop reads the current interaction owner"

                                            Expect.equal
                                                app.FocusedKey
                                                "one"
                                                "other threads see the last published snapshot"
                                        finally
                                            release.Set()

                                        do! waitUntil "posted focus published" (fun () -> app.FocusedKey = "two")
                                    })
                        }

                    testCaseTask "resolving focus publishes key, region, and bounds together"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            let mutable state = UiInteractionState.Empty
                            let changes = ResizeArray<string * string * Rect>()

                            let focus (state: UiInteractionState) =
                                state.FocusedKey, state.FocusedRegion, state.FocusedBounds

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view sample ())),
                                    interaction = (fun () -> state),
                                    onInteractionChange =
                                        (fun next ->
                                            let updated = focus next

                                            if updated <> focus state then
                                                changes.Add updated

                                            state <- next)
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup (fun () -> waitScreen device "> ") (fun () ->
                                    finish app running cancellation)

                            let target = app.FocusedTarget |> Option.get

                            Expect.equal
                                (List.ofSeq changes)
                                [ "editor", "composer", target.Bounds ]
                                "one complete focus update"
                        }

                    testCaseTask "keys reach the focused control first and bubble to ancestors"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            let app, running, cancellation, _ = start device sample

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "[OK]"
                                        device.Push "\t"
                                        do! waitUntil "button focus" (fun () -> app.FocusedKey = "ok")
                                        device.Push "\r"
                                        do! waitUntil "activation" (fun () -> sample.Activated.Contains "ok")
                                        device.Push "\t\u001b[B\u001b[B"
                                        do! waitUntil "list movement" (fun () -> sample.Selected = 2)
                                        do! waitScreen device "❯ third"
                                        device.Push "\r"
                                        do! waitUntil "list activation" (fun () -> sample.Activated.Contains "item 2")
                                        device.Push "\u001b[Z\u001b[Z"
                                        do! waitUntil "reverse traversal" (fun () -> app.FocusedKey = "editor")
                                    })
                        }

                    testCaseTask "pointer-only buttons highlight and activate without taking keyboard focus"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 5)
                            let mutable activated = 0
                            let hover = Indexed 4uy
                            let commitFrame, waitForFrame = observeScreen device

                            let root =
                                Ui.vertical
                                    [
                                        Ui.button "First" ignore |> Ui.key "first"
                                        Ui.vertical
                                            [
                                                Ui.inlineClickButton Style.Default "[Help]" (fun () ->
                                                    Interlocked.Increment(&activated) |> ignore)
                                                |> Ui.key "help"
                                            ]
                                        |> Ui.focusable
                                        |> Ui.skipVertical
                                        |> Ui.key "container"
                                        Ui.button "Last" ignore |> Ui.key "last"
                                    ]
                                |> Ui.region "controls"
                                |> Ui.bind (fun bindings ->
                                    bindings.Bind("Tab", bindings.Focus.FocusNext)
                                    bindings.Bind("Shift+Tab", bindings.Focus.FocusPrevious))

                            let bounds = { X = 0; Y = 0; Width = 24; Height = 5 }
                            let tree = UiLayout.arrange UiViewState.Empty "" root bounds bounds
                            let keys = UiLayout.focusables tree "" |> List.map _.Key
                            Expect.equal keys [ "first"; "container"; "last" ] "focus order"

                            let help =
                                UiLayout.tryFind (fun node -> node.Element.Key = "help") tree |> Option.get

                            Expect.isTrue
                                (UiLayout.hoverTarget UiViewState.Empty 0 1 help |> ValueOption.isSome)
                                "pointer-only hover target"

                            let theme =
                                { Theme.Plain with
                                    Hover = Style.Default |> Style.withBackground hover
                                }

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        { UiFrame.Plain root with
                                            Theme = theme
                                        }),
                                    frameCommitted = commitFrame
                                )

                            let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! _ = waitForFrame "[Help]"
                                        Expect.equal app.FocusedKey "first" "initial focus"
                                        device.Push "\u001b[<35;1;2M"

                                        do!
                                            waitUntil "pointer-only hover painted" (fun () ->
                                                let style = device.Cell(0, 1).Style

                                                style.Background = hover
                                                && style.Attributes &&& TextAttributes.Underline =
                                                    TextAttributes.Underline)

                                        device.Push "\u001b[<0;1;2M\u001b[<0;1;2m"
                                        do! waitUntil "click activates Help" (fun () -> Volatile.Read(&activated) = 1)
                                        Expect.equal app.FocusedKey "first" "click leaves focus outside the container"

                                        device.Push "\t"
                                        do! waitUntil "Tab reaches container" (fun () -> app.FocusedKey = "container")
                                        device.Push "\t"
                                        do! waitUntil "Tab skips Help" (fun () -> app.FocusedKey = "last")
                                        device.Push "\u001b[Z"
                                        do! waitUntil "Shift+Tab skips Help" (fun () -> app.FocusedKey = "container")
                                        device.Push "\u001b[Z"
                                        do! waitUntil "Shift+Tab returns to First" (fun () -> app.FocusedKey = "first")
                                        device.Push "\u001b[B"
                                        do! waitUntil "Down skips Help" (fun () -> app.FocusedKey = "last")
                                    })
                        }

                    testCaseTask "ListBox Down stops at the last selectable row while Up exits upward"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            use checkpoint = new InputCheckpoint(device)
                            let mutable selected = 1

                            let view () =
                                Ui.vertical
                                    [
                                        Ui.button "Top" ignore |> Ui.key "top"
                                        Ui.listBox
                                            {
                                                Items =
                                                    [ "HEADER"; "alpha"; "beta"; "FOOTER" ]
                                                    |> ImmutableArray.CreateRange
                                                StyledRanges = Map.empty
                                                ValueColumns = ImmutableArray.Empty
                                                SectionHeaders = set [ 0; 3 ]
                                                Dividers = Set.empty
                                                ActivateOnClick = false
                                                ActiveWhenUnfocused = false
                                                ViewKey = None
                                                Selected = selected
                                                OnFocus = fun index -> selected <- index
                                                OnActivate = ignore
                                            }
                                        |> Ui.key "list"
                                        |> Ui.fixedHeight 4
                                        Ui.button "Bottom" ignore |> Ui.key "bottom"
                                    ]
                                |> Ui.region "panel"
                                |> Ui.bind (fun bindings ->
                                    bindings.Bind(KeyPress.Of Key.Tab, bindings.Focus.FocusNext)
                                    bindings.Bind(KeyPress.Of(Key.Tab, Modifiers.Shift), bindings.Focus.FocusPrevious))
                                |> checkpoint.Bind

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "[Bottom]"
                                        app.Focus "list"
                                        do! waitUntil "list focused" (fun () -> app.FocusedKey = "list")
                                        do! checkpoint.Push "\u001b[B"
                                        Expect.equal (app.FocusedKey, selected) ("list", 2) "Down selects last item"
                                        do! checkpoint.Push "\u001b[B\u001b[B"

                                        Expect.equal
                                            (app.FocusedKey, selected)
                                            ("list", 2)
                                            "Down at the last selectable item stops instead of escaping downward"

                                        do! checkpoint.Push "\t"

                                        Expect.equal
                                            (app.FocusedKey, selected)
                                            ("bottom", 2)
                                            "Tab reaches lower control while preserving selection"

                                        do! checkpoint.Push "\u001b[Z"
                                        Expect.equal app.FocusedKey "list" "Shift+Tab returns to list"
                                        do! checkpoint.Push "\u001b[A"
                                        Expect.equal (app.FocusedKey, selected) ("list", 1) "Up selects first item"
                                        do! checkpoint.Push "\u001b[A"

                                        Expect.equal
                                            app.FocusedKey
                                            "top"
                                            "Up at the first selectable item moves focus upward"
                                    })
                        }

                    testCaseTask "enhanced Space and Shift Space insert text after explicit bindings"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            use checkpoint = new InputCheckpoint(device)
                            let mutable bound = false
                            let mutable activations = 0

                            let view () =
                                view sample ()
                                |> Ui.bind (fun bindings ->
                                    if bound then
                                        bindings.Bind("Shift+Space", fun () -> activations <- activations + 1))
                                |> checkpoint.Bind

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitUntil "editor focus" (fun () -> app.FocusedKey = "editor")
                                            do! checkpoint.Push "a\u001b[32;2ub\u001b[32;1uc\u001b[32;5u\u001b[32;3u"

                                            Expect.equal
                                                sample.Editor.Text
                                                "a b c"
                                                "only plain and shifted spaces insert text"

                                            app.Post(fun () -> bound <- true)
                                            do! checkpoint.Push "\u001b[32;2u"
                                            Expect.equal activations 1 "explicit Shift Space binding takes precedence"
                                            Expect.equal sample.Editor.Text "a b c" "bound Space is consumed"
                                            app.Post(fun () -> bound <- false)
                                            do! checkpoint.Push "\t\u001b[32;1u"

                                            Expect.equal
                                                (List.ofSeq sample.Activated)
                                                [ "ok" ]
                                                "Space still activates a button"
                                        })
                                    (fun () -> finish app running cancellation)
                        }

                    testCaseTask "typed runs commit together and a bound character redirects the remaining batch"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 5)
                            let mutable first = TextEditor()
                            let mutable second = TextEditor()
                            let mutable firstChanges = 0
                            let mutable secondChanges = 0

                            let editor key value change =
                                Ui.editor
                                    {
                                        Editor = value
                                        OnChange = change
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key key
                                |> Ui.fixedHeight 1

                            let view () =
                                Ui.vertical
                                    [
                                        editor "first" first (fun next ->
                                            first <- next
                                            firstChanges <- firstChanges + 1)
                                        |> Ui.bind (fun bindings ->
                                            bindings.Bind("x", fun () -> bindings.Focus.Focus "second"))
                                        editor "second" second (fun next ->
                                            second <- next
                                            secondChanges <- secondChanges + 1)
                                    ]

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitUntil "first editor focus" (fun () -> app.FocusedKey = "first")

                                            device.Push "abxCD"

                                            do! waitUntil "batch routed across focus" (fun () -> second.Text = "CD")

                                            Expect.equal first.Text "ab" "bound x does not enter the first editor"
                                            Expect.equal firstChanges 1 "adjacent text uses one editor commit"

                                            Expect.equal
                                                secondChanges
                                                1
                                                "remaining adjacent text uses one editor commit"

                                            return
                                                Expect.equal (first.Undo().Text) "" "bulk typing stays one undo step"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited63 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited63) "loop stops"
                                        }))
                        }

                    testCaseTask "custom text handlers still receive individual graphemes"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let received = Collections.Concurrent.ConcurrentQueue<string>()

                            let view () =
                                Ui.editor
                                    {
                                        Editor = TextEditor()
                                        OnChange = ignore
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key "editor"
                                |> Ui.bind (fun bindings ->
                                    bindings.Text <-
                                        Some(fun part ->
                                            received.Enqueue part
                                            true))

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitUntil "editor focus" (fun () -> app.FocusedKey = "editor")
                                            device.Push "a中b"

                                            do! waitUntil "individual text callbacks" (fun () -> received.Count = 3)


                                            return
                                                Expect.equal
                                                    (received.ToArray())
                                                    [| "a"; "中"; "b" |]
                                                    "overriding Text disables bulk insertion"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited66 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited66) "loop stops"
                                        }))
                        }

                    testCaseTask "large raw text uses bounded commits and one undo step"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 4)
                            let input = String('q', 4096)
                            let mutable editor = TextEditor()
                            let mutable changes = 0

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange =
                                            fun next ->
                                                editor <- next
                                                changes <- changes + 1
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 2
                                    }
                                |> Ui.key "editor"

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitUntil "editor focus" (fun () -> app.FocusedKey = "editor")
                                            device.Push input

                                            do!
                                                waitUntil "large raw input committed" (fun () ->
                                                    editor.Length = input.Length)

                                            Expect.equal editor.Text input "all input is retained in order"

                                            Expect.equal
                                                changes
                                                4
                                                "four bounded text commits replace grapheme-by-grapheme commits"

                                            return
                                                Expect.equal
                                                    (editor.Undo().Text)
                                                    ""
                                                    "chunk boundaries retain typing undo coalescing"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited69 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited69) "loop stops"
                                        }))
                        }

                    testCaseTask "self-posting work presents intermediate frames"
                    <| fun () ->
                        let device = TestTerminalDevice(30, 3)
                        let count = ref 0
                        let sawIntermediate = ref false

                        let completed =
                            TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                        let app =
                            UiApp(device, (fun () -> UiFrame.Plain(Ui.text (sprintf "count=%06d" count.Value))))

                        // Spend time inside the synchronous posted action to exercise frame fairness.
                        let rec work () =
                            count.Value <- count.Value + 1
                            Thread.Sleep 1

                            if count.Value = 64 then
                                sawIntermediate.Value <- not (device.Contains "count=000000")

                            if count.Value < 256 then
                                app.Post work
                            else
                                completed.TrySetResult() |> ignore

                        task {
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen device "count=000000"
                                            app.Post work

                                            let! awaited72 =
                                                Galatea.TestSupport.TestWait.ForTask(
                                                    completed.Task,
                                                    TimeSpan.FromSeconds 5.
                                                )

                                            Expect.isTrue (awaited72) "queued work completes"
                                            do! waitScreen device "count=000256"

                                            return
                                                Expect.isTrue
                                                    sawIntermediate.Value
                                                    "rendering proceeds while later work is queued"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited74 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited74) "loop stops"
                                        }))
                        }

                    testCaseTask "input backpressure stops device reads and cancellation releases admission"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4)
                            use full = new ManualResetEventSlim(false)
                            use overflow = new ManualResetEventSlim(false)

                            let device =
                                CountingInputDevice(
                                    inner,
                                    fun count ->
                                        if count = 33 then
                                            full.Set()
                                        elif count > 33 then
                                            overflow.Set()
                                )

                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)

                            let view () =
                                Ui.editor
                                    {
                                        Editor = TextEditor()
                                        OnChange = ignore
                                        Prompt = "ready"
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key "input"
                                |> Ui.bind (fun bindings ->
                                    bindings.Text <-
                                        Some(fun _ ->
                                            hold entered release ()
                                            true))

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            let running = app.RunAsync CancellationToken.None

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! waitScreen inner "ready"

                                            do!
                                                onDedicatedThread (fun () ->
                                                    try
                                                        inner.Push(String('q', 8192 * 96))

                                                        Expect.isTrue
                                                            (entered.Wait(TimeSpan.FromSeconds 2.))
                                                            "input dispatch begins"

                                                        Expect.isTrue
                                                            (full.Wait(TimeSpan.FromSeconds 2.))
                                                            "32 admitted reads and one awaiting admission"

                                                        Expect.isFalse
                                                            (overflow.Wait(TimeSpan.FromMilliseconds 100.))
                                                            "full admission prevents the next read"

                                                        app.Stop()
                                                    finally
                                                        release.Set())

                                            let! awaited80 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 2.)

                                            return
                                                Expect.isTrue
                                                    (awaited80)
                                                    "shutdown cancels a reader waiting for capacity"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            app.Stop()

                                            let! awaited81 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 2.)

                                            return Expect.isTrue (awaited81) "loop stops"
                                        }))
                        }

                    testCaseTask "resize commits a frame from the middle of a long input batch"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 4)
                            let mutable handled = 0
                            use entered = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)

                            let resized =
                                TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let initial =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable frame = 0, 0
                            let frameDrawn = fun (buffer: CellBuffer) -> frame <- buffer.Width, handled

                            let frameCompleted =
                                fun _ ->
                                    match frame with
                                    | 24, 0 -> initial.TrySetResult() |> ignore
                                    | 30, keys -> resized.TrySetResult(keys) |> ignore
                                    | _ -> ()

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        UiFrame.Plain(
                                            ((fun () ->
                                                Ui.text (sprintf "keys=%d" handled)
                                                |> Ui.key "root"
                                                |> Ui.bind (fun bindings ->
                                                    bindings.Bind(
                                                        "Left",
                                                        fun () ->
                                                            if Interlocked.Increment(&handled) = 8 then
                                                                hold entered release ()
                                                    )))) ()
                                        )),
                                    frameInterval = TimeSpan.Zero,
                                    frameDrawn = frameDrawn,
                                    frameCompleted = frameCompleted
                                )


                            let running = app.RunAsync CancellationToken.None

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! initial.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                            do!
                                                onDedicatedThread (fun () ->
                                                    try
                                                        device.Push(String.replicate 1024 "\u001b[D")

                                                        Expect.isTrue
                                                            (entered.Wait(TimeSpan.FromSeconds 2.))
                                                            "input is held mid-batch"

                                                        device.Resize(30, 5)
                                                    finally
                                                        release.Set())

                                            let! handledAtResize = resized.Task.WaitAsync(TimeSpan.FromSeconds 5.)

                                            Expect.isGreaterThanOrEqual
                                                handledAtResize
                                                8
                                                "resize follows the mid-batch gate"

                                            Expect.isLessThan
                                                handledAtResize
                                                1024
                                                "the committed resize frame includes only part of the input batch"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited85 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 2.)

                                            return Expect.isTrue (awaited85) "stop bypasses input backlog"
                                        }))
                        }

                    testCaseTask "terminal frame output allows observation and posted actions"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(20, 3)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release)

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text "BLOCK" |> Ui.key "pending")) ()))
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! awaited86 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    writing.WaitHandle,
                                                    TimeSpan.FromSeconds 5.
                                                )

                                            Expect.isTrue (awaited86) "frame write begins"

                                            let observed =
                                                TaskCompletionSource<_>(
                                                    TaskCreationOptions.RunContinuationsAsynchronously
                                                )

                                            app.Post(fun () -> observed.SetResult(app.Bounds "pending"))
                                            let! bounds = observed.Task.WaitAsync(TimeSpan.FromSeconds 1.)

                                            Expect.isNone
                                                bounds
                                                "the loop processes work while its first frame is still unwritten"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            app.Stop()

                                            let! awaited88 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited88) "loop stops"
                                        }))
                        }

                    testCaseTask "backpressure coalesces state while input uses the completed layout"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4, colorUpdates = true)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release)
                            let mutable label = ""
                            let mutable clicks = 0
                            let mutable frames = 0
                            let mutable completions = 0

                            let beforeFrame = fun () -> frames <- frames + 1
                            let frameCompleted = fun _ -> completions <- completions + 1

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        UiFrame.Plain(
                                            ((fun () ->
                                                Ui.vertical
                                                    [
                                                        if label <> "" then
                                                            Ui.text label
                                                        Ui.button "Target" (fun () -> clicks <- clicks + 1)
                                                        |> Ui.key "target"
                                                    ])) ()
                                        )),
                                    frameInterval = TimeSpan.Zero,
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true),
                                    frameCompleted = frameCompleted
                                )

                            let running = app.RunAsync CancellationToken.None

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                waitUntil "first committed frame" (fun () ->
                                                    Volatile.Read(&completions) = 1)

                                            app.Post(fun () -> label <- "BLOCK")

                                            let! awaited90 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    writing.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited90) "second frame blocks"

                                            Expect.equal
                                                (app.Bounds("target").Value.Y)
                                                0
                                                "unwritten layout is not published"

                                            use updated = new ManualResetEventSlim(false)

                                            app.Post(fun () ->
                                                for index in 1..100 do
                                                    label <- sprintf "LATEST %03d" index
                                                    app.Invalidate()

                                                updated.Set())

                                            let! awaited91 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    updated.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited91) "posted work proceeds during output"
                                            inner.Push "\u001b[<0;2;1M\u001b[<0;2;1m"

                                            do!
                                                waitUntil "click on the displayed row" (fun () ->
                                                    Volatile.Read(&clicks) = 1)


                                            Expect.equal
                                                (Volatile.Read(&frames))
                                                2
                                                "dirty states are not composed while output is busy"

                                            Expect.equal
                                                (Volatile.Read(&completions))
                                                1
                                                "blocked output has no completion"

                                            inner.Push "\u001b[?997;1n"
                                            inner.Resize(30, 5)
                                            use resized = new ManualResetEventSlim(false)
                                            app.Post(fun () -> resized.Set())

                                            let! awaited93 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    resized.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited93) "resize does not wait for output"
                                            release.Set()
                                            do! waitScreen inner "LATEST 100"

                                            do!
                                                waitUntil "new layout committed" (fun () ->
                                                    app.Bounds("target") |> Option.exists (fun bounds -> bounds.Y = 1))


                                            Expect.isFalse
                                                (inner.Contains "BLOCK")
                                                "diff removes the last successfully written contents"

                                            return
                                                Expect.isFalse
                                                    device.Overlapped
                                                    "control and frame writes never overlap"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited96 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 2.)

                                            return Expect.isTrue (awaited96) "loop stops"
                                        }))

                            Expect.equal device.WriterThreads 1 "startup, frames, queries and cleanup share one writer"
                            Expect.isFalse device.StoppedDuringWrite "writer returns before device shutdown"
                        }

                    testCaseTask "clipboard admission, withdrawal and consecutive writes behind a blocked frame"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release)

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text "BLOCK")) ())),
                                    environment = (fun _ -> None)
                                )

                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let running = app.RunAsync lifetime.Token

                            let exercise () =
                                task {
                                    do! waitUntil "blocked frame" (fun () -> writing.IsSet)
                                    let write = app.ClipboardWriter
                                    use cancel = new CancellationTokenSource()
                                    let withdrawn = write "withdrawn" cancel.Token
                                    let! busy = write "extra" lifetime.Token
                                    Expect.isError busy "pending slot cannot be overwritten"
                                    cancel.Cancel()
                                    let! cancelled = withdrawn
                                    Expect.isError cancelled "caller cancellation withdraws the request"
                                    let first = write "first" lifetime.Token
                                    Expect.isFalse first.IsCompleted "frame holds the single writer"
                                    release.Set()
                                    let! delivered = first.WaitAsync(lifetime.Token)
                                    Expect.equal delivered (Ok()) "first control written"
                                    let! next = (write "第二\n行" lifetime.Token).WaitAsync(TimeSpan.FromSeconds 1.5)
                                    Expect.equal next (Ok()) "no notification cooldown"

                                    Expect.equal
                                        (inner.Read _.Clipboard)
                                        [ "first"; "第二\n行" ]
                                        "only admitted content reaches the emulator"

                                    Expect.isFalse device.Overlapped "frames and controls serialize"
                                }

                            let cleanup () =
                                task {
                                    app.Stop()
                                    do! running.WaitAsync(TimeSpan.FromSeconds 2.)
                                }

                            do! withAsyncCleanup exercise cleanup
                        }

                    testCaseTask "caller cancellation during a clipboard write waits for the device receipt"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4)
                            use writing = new ManualResetEventSlim()
                            use release = new ManualResetEventSlim()

                            let device =
                                BlockingFrameDevice(inner, writing, release, frameMarker = "\u001b]52;c;")

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text "ready")) ())),
                                    environment = (fun _ -> None)
                                )

                            do!
                                withClipboardApp app (fun token ->
                                    task {
                                        do! waitScreen inner "ready"
                                        let write = app.ClipboardWriter
                                        use caller = new CancellationTokenSource()
                                        let pending = write "in flight" caller.Token
                                        do! waitUntil "clipboard device write" (fun () -> writing.IsSet)
                                        caller.Cancel()
                                        let! busy = write "another" token

                                        Expect.equal
                                            busy
                                            (Error "Terminal clipboard is busy.")
                                            "writing still owns the slot"

                                        Expect.isFalse
                                            pending.IsCompleted
                                            "caller cancellation cannot acknowledge the device write"

                                        release.Set()
                                        let! result = pending.WaitAsync(token)
                                        Expect.equal result (Ok()) "receipt follows device success"

                                        Expect.equal
                                            (inner.Read _.Clipboard)
                                            [ "in flight" ]
                                            "device completes the original copy"
                                    })
                        }

                    testCaseTask "clipboard receipts end with their terminal occupancy on suspend and stop"
                    <| fun () ->
                        task {
                            for suspend in [ true; false ] do
                                for inFlight in [ true; false ] do
                                    let inner = TestTerminalDevice(24, 4)
                                    use writing = new ManualResetEventSlim(false)
                                    use release = new ManualResetEventSlim(false)
                                    let marker = if inFlight then "\u001b]52;c;" else "BLOCK"
                                    let device = BlockingFrameDevice(inner, writing, release, frameMarker = marker)

                                    let app =
                                        UiApp(
                                            device,
                                            (fun () -> UiFrame.Plain(((fun () -> Ui.text "BLOCK")) ())),
                                            environment = (fun _ -> None)
                                        )

                                    use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                                    let running = app.RunAsync lifetime.Token

                                    let exercise () =
                                        task {
                                            do! waitUntil "running" (fun () -> app.Running)
                                            let write = app.ClipboardWriter
                                            let pending = write "old" lifetime.Token
                                            do! waitUntil "writer held" (fun () -> writing.IsSet)
                                            let! busy = write "overwrite" lifetime.Token
                                            Expect.isError busy "active slot remains reserved"
                                            Expect.isFalse pending.IsCompleted "unwritten bytes have no success receipt"

                                            let editor =
                                                TaskCompletionSource<unit>(
                                                    TaskCreationOptions.RunContinuationsAsynchronously
                                                )

                                            let resume =
                                                TaskCompletionSource<unit>(
                                                    TaskCreationOptions.RunContinuationsAsynchronously
                                                )

                                            if suspend then
                                                app.Post(fun () ->
                                                    app.Suspend(fun token ->
                                                        task {
                                                            editor.SetResult()
                                                            do! resume.Task.WaitAsync(token)
                                                            return ignore
                                                        })
                                                    |> ignore)
                                            else
                                                app.Stop()

                                            let! ended = pending.WaitAsync(lifetime.Token)
                                            Expect.isError ended "ownership loss settles receipt"

                                            if suspend then
                                                do! editor.Task.WaitAsync(lifetime.Token)
                                                Expect.isTrue device.Stopped "device released before editor starts"
                                                let! unavailable = app.ClipboardWriter "suspended" lifetime.Token
                                                Expect.isError unavailable "no admission during editor"
                                                release.Set()
                                                resume.SetResult()
                                                do! waitUntil "new occupancy" (fun () -> app.Running)

                                            let! late = write "delayed worker" lifetime.Token
                                            Expect.isError late "old worker cannot use the resumed terminal"

                                            if suspend then
                                                let! current = app.ClipboardWriter "new" lifetime.Token
                                                Expect.equal current (Ok()) "new occupancy accepts copy"

                                            Expect.equal
                                                (inner.Read _.Clipboard)
                                                (if suspend then [ "new" ] else [])
                                                "no late output"

                                            Expect.isFalse device.StoppedDuringWrite "handoff joins active transport"
                                        }

                                    let cleanup () =
                                        task {
                                            app.Stop()
                                            do! running.WaitAsync(TimeSpan.FromSeconds 2.)
                                        }

                                    do! withAsyncCleanup exercise cleanup
                        }

                    testCaseTask "partial clipboard write is terminated before a full repaint"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(true)
                            let partial = "\u001b]52;c;Yn"

                            let device =
                                BlockingFrameDevice(
                                    inner,
                                    writing,
                                    release,
                                    failFrame = true,
                                    frameMarker = "YnJva2Vu",
                                    partialOutput = partial
                                )

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text "visible")) ())),
                                    environment = (fun _ -> None)
                                )

                            use lifetime = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let running = app.RunAsync lifetime.Token

                            let exercise () =
                                task {
                                    do! waitScreen inner "visible"
                                    let! failure = app.ClipboardWriter "broken" lifetime.Token
                                    Expect.isError failure "partial device failure completes the receipt"

                                    do!
                                        waitUntil "full repaint after terminator" (fun () ->
                                            let output = inner.Output

                                            let start =
                                                output.IndexOf(partial + "\u0018\u001b\\", StringComparison.Ordinal)

                                            start >= 0
                                            && output.IndexOf("visible", start, StringComparison.Ordinal) > start)

                                    let! next = app.ClipboardWriter "recovered" lifetime.Token
                                    Expect.equal next (Ok()) "loop remains responsive"
                                    Expect.equal (inner.Read _.Clipboard) [ "recovered" ] "next copy is complete"
                                }

                            let cleanup () =
                                task {
                                    app.Stop()
                                    do! running.WaitAsync(TimeSpan.FromSeconds 2.)
                                }

                            do! withAsyncCleanup exercise cleanup
                        }

                    testCaseTask "stop cancels an active frame and permits a clean restart"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release)
                            let mutable label = "BLOCK"
                            let mutable completions = 0
                            let frameCompleted = fun _ -> completions <- completions + 1

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text label |> Ui.key "label")) ())),
                                    frameCompleted = frameCompleted
                                )

                            let running = app.RunAsync CancellationToken.None

                            let! awaited102 =
                                Galatea.TestSupport.TestWait.ForSignal(writing.WaitHandle, TimeSpan.FromSeconds 2.)

                            Expect.isTrue (awaited102) "frame blocks"
                            app.Stop()

                            let! awaited103 =
                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 2.)

                            Expect.isTrue (awaited103) "stop interrupts the actual write"
                            Expect.equal completions 0 "cancelled frame never completes"
                            Expect.isNone (app.Bounds "label") "cancelled frame has no presented layout"
                            Expect.isFalse device.StoppedDuringWrite "output ends before terminal shutdown"
                            Expect.isTrue device.Stopped "device is stopped"

                            Expect.isFalse
                                (inner.Read(fun screen -> screen.ModeEnabled 1049))
                                "alternate screen restored"

                            label <- "restarted"
                            let again = app.RunAsync CancellationToken.None

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () -> task { return! waitScreen inner "restarted" })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited105 =
                                                Galatea.TestSupport.TestWait.ForTask(again, TimeSpan.FromSeconds 2.)

                                            return Expect.isTrue (awaited105) "a second run stops cleanly"
                                        }))
                        }

                    testCaseTask "a partial output failure preserves the committed layout and restores modes"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(24, 4)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release, failFrame = true)
                            let mutable label = "ready"
                            let mutable completions = 0
                            let frameCompleted = fun _ -> completions <- completions + 1

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(((fun () -> Ui.text label |> Ui.key label)) ())),
                                    frameCompleted = frameCompleted
                                )

                            let running = app.RunAsync CancellationToken.None
                            do! waitUntil "first committed frame" (fun () -> Volatile.Read(&completions) = 1)
                            app.Post(fun () -> label <- "BLOCK")

                            let! awaited107 =
                                Galatea.TestSupport.TestWait.ForSignal(writing.WaitHandle, TimeSpan.FromSeconds 2.)

                            Expect.isTrue (awaited107) "failing frame begins"
                            release.Set()

                            let! error =
                                task {
                                    try
                                        do! running.WaitAsync(TimeSpan.FromSeconds 2.)
                                        return None
                                    with :? IO.IOException as error ->
                                        return Some error
                                }

                            Expect.isSome error "write failure propagates"
                            Expect.equal completions 1 "partial output does not complete a frame"
                            Expect.isSome (app.Bounds "ready") "previous layout remains committed"
                            Expect.isNone (app.Bounds "BLOCK") "failed layout is not published"

                            Expect.isFalse
                                (inner.Read(fun screen -> screen.ModeEnabled 2026))
                                "partial synchronized update is closed"

                            Expect.isFalse
                                (inner.Read(fun screen -> screen.ModeEnabled 1049))
                                "alternate screen is restored"

                            Expect.isTrue device.Stopped "failed output still stops the device"
                            Expect.isFalse device.StoppedDuringWrite "cleanup follows the failed operation"
                        }

                    testCaseTask "an assertion failure stops the UI loop and restores the terminal"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let app, running, cancellation, _ = start device (Sample())

                            let! observed =
                                task {
                                    try
                                        do!
                                            withRunning app running cancellation (fun () ->
                                                task {
                                                    do! waitScreen device "[OK]"
                                                    failtest "injected assertion failure"
                                                })

                                        return ""
                                    with :? AssertException as error ->
                                        return error.Message
                                }

                            Expect.stringContains observed "injected assertion failure" "original assertion propagated"

                            Expect.throwsT<ObjectDisposedException>
                                (fun () -> cancellation.Token |> ignore)
                                "cancellation source disposed"

                            Expect.isTrue running.IsCompleted "loop joined"
                            Expect.isFalse app.Running "loop released"
                            Expect.isFalse (device.Read _.AlternateScreen) "terminal restored"
                        }

                    testCaseTask "clicks focus and activate; the wheel never moves focus"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            let app, running, cancellation, waitForFrame = start device sample

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! rows = waitForFrame "[OK]"
                                        let okRow = rows |> Array.findIndex (fun row -> row.StartsWith "[OK]")

                                        device.Push(sprintf "\u001b[<0;2;%dM\u001b[<0;2;%dm" (okRow + 1) (okRow + 1))
                                        do! waitUntil "click activation" (fun () -> sample.Activated.Contains "ok")
                                        Expect.equal app.FocusedKey "ok" "click focus"
                                        device.Push(sprintf "\u001b[<65;2;%dM" (okRow + 2))

                                        do!
                                            waitUntil "wheel on list" (fun () ->
                                                sample.Selected = 3 || sample.Selected = 2)

                                        Expect.equal app.FocusedKey "ok" "wheel keeps focus"
                                    })
                        }

                    testCaseTask "wheel scrolls a focused panel and Tab restores focus visibility"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 6)

                            let content =
                                Ui.vertical
                                    [
                                        Ui.button "Back" ignore |> Ui.key "back"
                                        for row in 1..6 do
                                            Ui.text (sprintf "row %d" row)
                                        Ui.button "Bottom" ignore |> Ui.key "bottom"
                                    ]

                            let view () =
                                Ui.vertical
                                    [
                                        Ui.text "Header"
                                        Ui.scroll content |> Ui.key "panel" |> Ui.fixedHeight 4
                                        Ui.text "Footer"
                                    ]
                                |> Ui.fill
                                |> Ui.bind (fun bindings ->
                                    bindings.Bind("Tab", bindings.Focus.FocusNext)
                                    bindings.Bind("Shift+Tab", bindings.Focus.FocusPrevious))

                            let redrawn =
                                TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable waiting = false
                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view ())),
                                    frameCompleted =
                                        (fun _ ->
                                            if waiting then
                                                redrawn.TrySetResult() |> ignore),
                                    frameCommitted = commitFrame
                                )

                            app.Focus "back"
                            let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "[Back]"

                                            Expect.isFalse
                                                (device.Contains "[Bottom]")
                                                "bottom starts outside the viewport"

                                            device.Push "\u001b[<65;2;2M\u001b[<65;2;2M"
                                            let! _ = waitForFrame "[Bottom]"
                                            Expect.equal app.FocusedKey "back" "wheel does not change focus"

                                            Expect.isFalse
                                                (device.Contains "[Back]")
                                                "manual scroll can hide focused control"

                                            Expect.isTrue
                                                (device.Contains "Footer")
                                                "scrolling stays inside the viewport"

                                            app.Post(fun () -> waiting <- true)

                                            do! redrawn.Task.WaitAsync(cancellation.Token)

                                            Expect.isTrue
                                                (device.Contains "[Bottom]")
                                                "another frame retains the wheel offset"

                                            device.Push "\t"

                                            do! waitUntil "Tab focuses bottom" (fun () -> app.FocusedKey = "bottom")

                                            device.Push "\u001b[Z"
                                            let! _ = waitForFrame "[Back]"

                                            return
                                                Expect.equal
                                                    app.FocusedKey
                                                    "back"
                                                    "reverse Tab returns to the first control"
                                        })
                                    (fun () -> task { return! finish app running cancellation }))
                        }

                    testCaseTask "a modal layer takes keys and dismisses on an outside click"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            use checkpoint = new InputCheckpoint(device)
                            let sample = Sample()
                            sample.Dialog <- true
                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view sample () |> checkpoint.Bind)),
                                    frameCommitted = commitFrame
                                )

                            let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! _ = waitForFrame "[Close]"
                                        Expect.equal app.FocusedKey "close" "focus is inside the modal layer"

                                        Expect.equal
                                            (app.Targets |> List.map _.Key)
                                            [ "close" ]
                                            "only modal controls are reachable"

                                        do! checkpoint.Push "\t\t"
                                        Expect.equal app.FocusedKey "close" "Tab stays inside"
                                        device.Push "\u001b[<0;1;10M\u001b[<0;1;10m"
                                        do! waitUntil "dismissal" (fun () -> sample.Dismissed = 1)
                                        app.Invalidate()
                                        do! waitUntil "modal gone" (fun () -> not (device.Contains "[Close]"))
                                        Expect.isEmpty sample.Activated "the click did not reach the screen below"
                                    })
                        }

                    testCaseTask "masked editor discards undo history while blocking pointer copy and external edit"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 5)
                            use checkpoint = new InputCheckpoint(device)
                            let sample = Sample()
                            let copied = ResizeArray<string>()
                            let mutable externalEdits = 0

                            let view () =
                                Ui.vertical
                                    [
                                        Ui.maskedEditor
                                            {
                                                Editor = sample.Editor
                                                OnChange = fun editor -> sample.Editor <- editor
                                                Prompt = "> "
                                                PromptStyle = Style.Default
                                                ShowPlaceholderWhenFocused = false
                                                Placeholder = ""
                                                Wrap = false
                                                Multiline = false
                                                MinimumRows = 1
                                                MaximumRows = 1
                                            }
                                        |> Ui.key "secret"
                                        |> Ui.bind (fun bindings ->
                                            bindings.OnEditorPointerSelection <- Some copied.Add)
                                    ]
                                |> Ui.bind (fun bindings ->
                                    bindings.Bind("Ctrl+G", fun () -> externalEdits <- externalEdits + 1))
                                |> checkpoint.Bind

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view ())),
                                    onCopyFrameText = copied.Add,
                                    frameCommitted = commitFrame
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "> "
                                            do! checkpoint.Push "ab\u001b[200~中é word\u001b[201~"
                                            Expect.equal sample.Editor.Text "ab中é word" "typed and pasted input"
                                            let! masked = waitForFrame "> •••••••••"

                                            Expect.isFalse
                                                (masked |> Array.exists (fun line -> line.Contains "word"))
                                                "screen stays masked"

                                            do! checkpoint.Push "\u0007"
                                            Expect.equal externalEdits 0 "Ctrl+G stays inside the masked editor"

                                            do! checkpoint.Push "\u0017"
                                            Expect.equal sample.Editor.Text "ab中é " "Ctrl+W removes the last word"
                                            do! checkpoint.Push "\u001f"

                                            Expect.equal
                                                sample.Editor.Text
                                                "ab中é "
                                                "Ctrl+_ cannot restore the deleted word"

                                            Expect.equal
                                                (sample.Editor.Undo().Text)
                                                sample.Editor.Text
                                                "history is empty"

                                            let replaced = sample.Editor.SelectAll().Insert "replacement"

                                            Expect.equal
                                                (replaced.Undo().Text)
                                                "replacement"
                                                "replacement has no undo history"

                                            do! checkpoint.Push "word"

                                            do! checkpoint.Push "\u001b[H\u001b[3~"

                                            Expect.equal
                                                sample.Editor.Text
                                                "b中é word"
                                                "Home and Delete remove the first grapheme"

                                            do! checkpoint.Push "a\u001b[F\u001b[D\u007f"

                                            Expect.equal
                                                sample.Editor.Text
                                                "ab中é wod"
                                                "End, Left and Backspace edit at the cursor"

                                            do! checkpoint.Push "\u0015"
                                            Expect.equal sample.Editor.Text "d" "Ctrl+U removes text before the cursor"

                                            let! _ = waitForFrame "> • "

                                            do! checkpoint.Push "\u001f"
                                            Expect.equal sample.Editor.Text "d" "line deletion cannot be undone"
                                            do! checkpoint.Push "\u001b[Hab中é wo"
                                            let! rows = waitForFrame "> ••••••••"
                                            let row = rows |> Array.findIndex (fun line -> line.Contains "> ••••••••")
                                            let firstGlyph = rows[row].IndexOf('•') + 1

                                            let mouse code ending offset =
                                                sprintf
                                                    "\u001b[<%d;%d;%d%c"
                                                    code
                                                    (firstGlyph + offset)
                                                    (row + 1)
                                                    ending

                                            do! checkpoint.Push(mouse 0 'M' 2 + mouse 32 'M' 4 + mouse 0 'm' 4)

                                            Expect.equal
                                                sample.Editor.SelectedText
                                                "中é"
                                                "pointer uses grapheme-width-one offsets"

                                            Expect.isEmpty copied "drag did not copy underlying text"

                                            let click = mouse 0 'M' 6 + mouse 0 'm' 6
                                            do! checkpoint.Push(click + click)

                                            Expect.equal
                                                sample.Editor.SelectedText
                                                "wod"
                                                "double click still selects a word"

                                            Expect.isEmpty copied "double click did not copy underlying text"
                                        })
                                    (fun () -> task { return! finish app running cancellation })
                        }

                    testCaseTask "dragging selects editor text and the loop can run again with state kept"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            sample.Editor <- sample.Editor.Insert "hello world"
                            let app, running, cancellation, waitForFrame = start device sample

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        let! _ = waitForFrame "> hello world"
                                        device.Push "\u001b[<0;3;2M\u001b[<32;8;2M\u001b[<0;8;2m"
                                        do! waitUntil "selection" (fun () -> sample.Editor.SelectedText = "hello")
                                        device.Push "\t"
                                        do! waitUntil "focus moved" (fun () -> app.FocusedKey = "ok")
                                    })

                            let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                            let again = app.RunAsync cancellation.Token

                            do!
                                withRunning app again cancellation (fun () ->
                                    task {

                                        do!
                                            waitUntil "second run" (fun () ->
                                                device.Starts = 2 && device.Read _.AlternateScreen)

                                        do! waitScreen device "> hello world"
                                        Expect.equal app.FocusedKey "ok" "focus survives a handoff"
                                    })
                        }

                    testCaseTask "pointer selection reaches an editor inside a frosted scrim"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            sample.Editor <- sample.Editor.Insert "hello world"

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        UiFrame.Plain(
                                            (fun () -> view sample () |> Ui.frostedScrim (Rgb(10uy, 20uy, 30uy)) 0.5) ()
                                        )),
                                    frameCommitted = commitFrame
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "> hello world"
                                            device.Push "\u001b[<0;3;2M\u001b[<0;3;2m"
                                            do! waitUntil "editor click" (fun () -> sample.Editor.Cursor = 0)
                                            device.Push "\u001b[<0;3;2M\u001b[<0;3;2m"

                                            do!
                                                waitUntil "editor double click" (fun () ->
                                                    sample.Editor.SelectedText = "hello")

                                            device.Push "\u001b[<0;9;2M\u001b[<32;14;2M\u001b[<0;14;2m"

                                            do!
                                                waitUntil "editor drag" (fun () ->
                                                    sample.Editor.SelectedText = "world")
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            do! running
                                        })
                        }

                    testCaseTask "input EOF during terminal probing ends the run"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            device.Close()
                            let app = UiApp(device, (fun () -> UiFrame.Plain((view (Sample())) ())))
                            let running = app.RunAsync CancellationToken.None

                            let! awaited130 =
                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                            Expect.isTrue (awaited130) "EOF ends the run"
                            Expect.isFalse app.Running "run state is cleared"
                            Expect.isFalse (device.Read _.AlternateScreen) "terminal modes are restored"
                        }

                    testCaseTask "startup actions follow frame preparation while first output can remain pending"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(40, 10, modeReports = false)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)
                            let device = BlockingFrameDevice(inner, writing, release, frameMarker = "Title")
                            let sample = Sample()
                            let mutable prepared = false
                            let beforeFrame = fun () -> prepared <- true

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view sample ())),
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true)
                                )

                            let sawPrepared =
                                TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            app.Post(fun () -> sawPrepared.SetResult prepared)
                                            inner.Resize(30, 6)
                                            inner.Push "x"
                                            let! awaited16 = sawPrepared.Task.WaitAsync(TimeSpan.FromSeconds 2.)
                                            Expect.isTrue (awaited16) "first frame is prepared before actions"

                                            let! awaited131 =
                                                Galatea.TestSupport.TestWait.ForSignal(
                                                    writing.WaitHandle,
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited131) "first frame write is held"

                                            Expect.isFalse
                                                (inner.Contains "Title")
                                                "preparation is not output completion"

                                            do! waitUntil "startup input" (fun () -> sample.Editor.Text = "x")

                                            release.Set()
                                            do! waitScreen inner "> x"
                                            return Expect.equal (inner.Read _.Width) 30 "the queued resize is drawn"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            app.Stop()

                                            let! awaited134 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited134) "loop stops"
                                        }))
                        }

                    testCaseTask "device read failure ends the run and reports the error"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(40, 10)
                            let device = FaultingDevice(inner, failRead = true)
                            let app = UiApp(device, (fun () -> UiFrame.Plain((view (Sample())) ())))
                            let running = app.RunAsync CancellationToken.None

                            let! error =
                                task {
                                    try
                                        do! running
                                        return None
                                    with :? IO.IOException as error ->
                                        return Some error
                                }

                            Expect.isSome error "read failure is reported"
                            Expect.isTrue device.Stopped "terminal mode is restored"
                            Expect.isFalse app.Running "run state is cleared"
                        }

                    testCaseTask "a delayed UTF-8 continuation still completes one character"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let sample = Sample()
                            let app, running, cancellation, _ = start device sample

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "> "
                                        let bytes = Text.Encoding.UTF8.GetBytes "中"
                                        device.PushBytes bytes[..0]
                                        do! System.Threading.Tasks.Task.Delay(80)
                                        device.PushBytes bytes[1..]
                                        do! waitUntil "completed character" (fun () -> sample.Editor.Text = "中")
                                    })
                        }

                    testCaseTask "an unsupported terminal is probed without enabling color notifications"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10)
                            let app, running, cancellation, _ = start device (Sample())

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "> "

                                        Expect.equal
                                            app.Capabilities.ColorUpdateMode
                                            (Some ModeSetting.Unsupported)
                                            "unsupported mode report"

                                        Expect.contains (device.Read _.Queries) "DECRQM 2031" "mode was probed"

                                        Expect.isFalse
                                            (device.Read(fun screen -> screen.ModeEnabled 2031))
                                            "mode remains disabled"

                                        Expect.isFalse
                                            (device.Output.Contains "\u001b[?2031h")
                                            "no unsupported mode enable command"
                                    })
                        }

                    testCaseTask "an already enabled color update mode is left in its original state"
                    <| fun () ->
                        task {
                            let device =
                                TestTerminalDevice(40, 10, background = (10uy, 20uy, 30uy), colorUpdateSetting = 1)

                            let app, running, cancellation, _ = start device (Sample())

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "> "

                                        Expect.equal
                                            app.Capabilities.ColorUpdateMode
                                            (Some ModeSetting.Enabled)
                                            "preexisting enabled state"

                                        device.SetColors((240uy, 240uy, 240uy), (20uy, 20uy, 20uy))
                                        device.Push "\u001b[?997;2n"

                                        do!
                                            waitUntil "updated background" (fun () ->
                                                app.Capabilities.Background = Some(240uy, 240uy, 240uy))

                                    })

                            Expect.isFalse
                                (device.Output.Contains "\u001b[?2031h")
                                "already enabled mode is not enabled again"

                            Expect.isFalse (device.Output.Contains "\u001b[?2031l") "preexisting mode is not disabled"
                        }

                    testCaseTask "color notification requeries both colors, redraws, and leaves typed text intact"
                    <| fun () ->
                        task {
                            let device =
                                TestTerminalDevice(
                                    40,
                                    10,
                                    background = (10uy, 20uy, 30uy),
                                    foreground = (220uy, 220uy, 220uy),
                                    colorUpdates = true
                                )

                            let sample = Sample()

                            let themeFor (capabilities: TerminalCapabilities) =
                                let color =
                                    capabilities.Foreground
                                    |> Option.map (fun (r, g, b) -> Rgb(r, g, b))
                                    |> Option.defaultValue Default

                                { Theme.Plain with
                                    Text = Style.foreground color
                                }

                            let mutable theme = Theme.Plain

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        { UiFrame.Plain(view sample ()) with
                                            Theme = theme
                                        }),
                                    capabilitiesChanged = (fun caps -> theme <- themeFor caps)
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "> "

                                        Expect.isTrue
                                            (device.Read(fun screen -> screen.ModeEnabled 2031))
                                            "mode enabled after supported probe"

                                        let before = device.Output.Length
                                        device.SetColors((240uy, 240uy, 240uy), (20uy, 20uy, 20uy))
                                        device.Push "\u001b[?997;2nhi"

                                        do!
                                            waitUntil "updated colors and full frame" (fun () ->
                                                app.Capabilities.Background = Some(240uy, 240uy, 240uy)
                                                && app.Capabilities.Foreground = Some(20uy, 20uy, 20uy)
                                                && device.Cell(0, 0).Style.Foreground = Rgb(20uy, 20uy, 20uy)
                                                && sample.Editor.Text = "hi")

                                        let updateOutput = device.Output.Substring before
                                        Expect.stringContains updateOutput "\u001b]11;?" "background requeried"
                                        Expect.stringContains updateOutput "\u001b]10;?" "foreground requeried"

                                        Expect.stringContains
                                            updateOutput
                                            "\u001b[2J"
                                            "new theme forced a full repaint"

                                        Expect.equal sample.Editor.Text "hi" "protocol bytes never become editor text"
                                    })

                            Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 2031)) "owned mode restored"
                        }

                    testCaseTask "color reporting is restored and reprobed after a terminal handoff"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10, colorUpdates = true)
                            let app, running, cancellation, _ = start device (Sample())

                            do!
                                withRunning app running cancellation (fun () ->
                                    task {
                                        do! waitScreen device "> "

                                        Expect.isTrue
                                            (device.Read(fun screen -> screen.ModeEnabled 2031))
                                            "first run enables reporting"

                                    })

                            Expect.isFalse
                                (device.Read(fun screen -> screen.ModeEnabled 2031))
                                "handoff disables reporting"

                            use nextCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let again = app.RunAsync nextCancellation.Token

                            do!
                                waitUntil "second subscription" (fun () ->
                                    device.Starts = 2 && device.Read(fun screen -> screen.ModeEnabled 2031))

                            do! waitScreen device "> "

                            Expect.equal
                                app.Capabilities.ColorUpdateMode
                                (Some ModeSetting.Disabled)
                                "fresh capability report"

                            Expect.equal
                                (device.Read _.Queries |> List.filter ((=) "DECRQM 2031") |> List.length)
                                2
                                "each run probes the current terminal"

                            app.Stop()

                            let! awaited151 =
                                Galatea.TestSupport.TestWait.ForTask(again, TimeSpan.FromSeconds 5.)

                            Expect.isTrue (awaited151) "second run ends"

                            Expect.isFalse
                                (device.Read(fun screen -> screen.ModeEnabled 2031))
                                "second cleanup restores mode"
                        }

                    testCaseTask "terminal owner restores cursor color only after a managed frame"
                    <| fun () ->
                        task {
                            for managed in [ true; false ] do
                                let device = TestTerminalDevice(40, 10)

                                let theme =
                                    { Theme.Plain with
                                        CursorColor = if managed then Rgb(1uy, 2uy, 3uy) else Default
                                    }

                                let app =
                                    UiApp(
                                        device,
                                        (fun () ->
                                            { UiFrame.Plain(Ui.text "ready") with
                                                Theme = theme
                                            })
                                    )

                                use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                                let running = app.RunAsync cancellation.Token

                                do!
                                    withRunning app running cancellation (fun () ->
                                        task { do! waitScreen device "ready" })

                                Expect.equal (device.Output.Contains "\u001b]12;#010203") managed "frame submission"
                                Expect.equal (device.Output.Contains "\u001b]112\u001b\\") managed "conditional cleanup"
                        }

                    testCaseTask "switching a managed cursor to Plain resets it exactly once per occupancy"
                    <| fun () ->
                        task {
                            let setCursor, resetCursor = "\u001b]12;#010203\u001b\\", "\u001b]112\u001b\\"

                            for suspend in [ false; true ] do
                                let device = TestTerminalDevice(40, 10)

                                let count (sequence: string) =
                                    device.Output.Split(sequence, StringSplitOptions.None).Length - 1

                                let mutable theme =
                                    { Theme.Plain with
                                        CursorColor = Rgb(1uy, 2uy, 3uy)
                                    }

                                let app =
                                    UiApp(
                                        device,
                                        (fun () ->
                                            { UiFrame.Plain(Ui.text "ready") with
                                                Theme = theme
                                            })
                                    )

                                use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
                                let running = app.RunAsync cancellation.Token

                                let exercise () =
                                    task {
                                        do! waitUntil "custom cursor written" (fun () -> count setCursor = 1)

                                        if suspend then
                                            app.Post(fun () ->
                                                app.Suspend(fun _ ->
                                                    Expect.equal
                                                        (count resetCursor)
                                                        1
                                                        "cursor restored before handoff"

                                                    Task.FromResult ignore)
                                                |> ignore)

                                            do!
                                                waitUntil "custom cursor reapplied on resume" (fun () ->
                                                    count setCursor = 2)

                                        app.Post(fun () -> theme <- Theme.Plain)
                                        let resets = if suspend then 2 else 1
                                        do! waitUntil "Plain restores the cursor" (fun () -> count resetCursor = resets)
                                    }

                                do!
                                    Galatea.TestSupport.withAsyncCleanup exercise (fun () ->
                                        finish app running cancellation)

                                Expect.equal (count resetCursor) (if suspend then 2 else 1) "no extra reset on stop"
                        }

                    testCaseTask
                        "cleanup restores reported preexisting modes including hidden cursor and alternate screen"
                    <| fun () ->
                        task {
                            for enabled in [ false; true ] do
                                let device = TestTerminalDevice(40, 10)
                                let modes = [ 1049; 1000; 1002; 1003; 1006; 2004; 1004; 2026 ]

                                let initial =
                                    "\u001b[?25l"
                                    + (modes
                                       |> List.map (fun mode ->
                                           sprintf "\u001b[?%d%c" mode (if enabled then 'h' else 'l'))
                                       |> String.concat "")

                                (device :> ITerminalDevice).Write(initial, CancellationToken.None)
                                let app, running, cancellation, _ = start device (Sample())

                                do!
                                    withRunning app running cancellation (fun () ->
                                        task { do! waitScreen device "Title" })

                                for mode in modes do
                                    Expect.equal
                                        (device.Read(fun screen -> screen.ModeEnabled mode))
                                        enabled
                                        (sprintf "mode %d restored" mode)

                                Expect.isFalse (device.Read _.CursorVisible) "initially hidden cursor stays hidden"
                        }

                    testCaseTask "unreported modes use terminal private mode save and restore"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(40, 10, modeReports = false)

                            (device :> ITerminalDevice)
                                .Write("\u001b[?25l\u001b[?1003h\u001b[?2004h", CancellationToken.None)

                            let app, running, cancellation, _ = start device (Sample())
                            do! withRunning app running cancellation (fun () -> task { do! waitScreen device "Title" })

                            Expect.isFalse
                                (device.Read _.CursorVisible)
                                "saved cursor mode restored without a query reply"

                            Expect.isTrue
                                (device.Read(fun screen -> screen.ModeEnabled 1003))
                                "saved mouse tracking restored"

                            Expect.isTrue
                                (device.Read(fun screen -> screen.ModeEnabled 2004))
                                "saved paste mode restored"

                            Expect.isFalse (device.Read _.AlternateScreen) "original main screen restored"
                        }

                    testCaseTask "offscreen editor dragging extends selection into the newly scrolled row"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(10, 2)
                            let mutable editor = (TextEditor(String.replicate 4 "0123456789")).SetCursor 0

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange = fun next -> editor <- next
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = true
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 2
                                    }
                                |> Ui.key "editor"
                                |> Ui.fixedHeight 2

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "0123456789"
                                            device.Push "\u001b[<0;1;1M\u001b[<32;1;4M"
                                            do! waitUntil "drag selection" (fun () -> editor.HasSelection)

                                            Expect.equal
                                                editor.Cursor
                                                20
                                                "selection uses the scroll transition made by the drag"

                                            return
                                                Expect.equal editor.Anchor (Some 0) "drag retains its original anchor"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited158 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited158) "loop stops"
                                        }))
                        }

                    testCaseTask "clicking at the editor cursor does not publish it twice"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let mutable editor = TextEditor "hello"
                            let mutable changes = 0

                            let released =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange =
                                            fun next ->
                                                editor <- next
                                                changes <- changes + 1
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = false
                                        Multiline = false
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key "editor"
                                |> Ui.bind (fun bindings ->
                                    let click = bindings.Click

                                    bindings.Click <-
                                        Some(fun args ->
                                            click |> Option.iter (fun handler -> handler args)
                                            released.TrySetResult(()) |> ignore))

                            let app = UiApp(device, (fun () -> UiFrame.Plain(view ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                waitUntil "committed editor bounds" (fun () ->
                                                    app.Bounds("editor").IsSome)

                                            device.Push "\u001b[<0;6;1M\u001b[<0;6;1m"
                                            do! released.Task.WaitAsync(cancellation.Token)
                                        })
                                    (fun () -> finish app running cancellation)

                            Expect.equal editor.Cursor 5 "the cursor stays on the same cell"
                            Expect.equal changes 1 "the press publishes the cursor once"
                        }

                    testCaseTask "typing after editor press survives the pending click and drag"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            use checkpoint = new InputCheckpoint(device)
                            let mutable editor = TextEditor("hello")

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange = fun next -> editor <- next
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = false
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key "editor"
                                |> Ui.fixedHeight 1

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view () |> checkpoint.Bind)),
                                    frameCommitted = commitFrame
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "hello"
                                            device.Push "\u001b[<0;1;1M"
                                            do! waitUntil "editor pressed" (fun () -> editor.Cursor = 0)
                                            device.Push "X"
                                            do! waitUntil "typed text" (fun () -> editor.Text = "Xhello")
                                            do! checkpoint.Push "\u001b[<0;1;1m"

                                            Expect.equal
                                                editor.Text
                                                "Xhello"
                                                "a release must not restore the editor from press"

                                            device.Push "\u001b[<0;2;1M"
                                            do! waitUntil "second editor press" (fun () -> editor.Cursor = 1)
                                            device.Push "Y"

                                            do! waitUntil "second typed text" (fun () -> editor.Text = "XYhello")

                                            do! checkpoint.Push "\u001b[<32;4;1M"

                                            return
                                                Expect.equal
                                                    editor.Text
                                                    "XYhello"
                                                    "drag movement must preserve intervening typing"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited166 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited166) "loop stops"
                                        }))
                        }

                    testCaseTask "pointer presses and double clicks cannot replace text typed before its frame"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let mutable editor = TextEditor("hello")
                            let changes = ResizeArray<string>()

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange =
                                            fun next ->
                                                editor <- next
                                                changes.Add next.Text
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = false
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key "editor"
                                |> Ui.fixedHeight 1

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "hello"
                                            device.Push "X\u001b[<0;1;1M\u001b[<0;1;1m\u001b[<0;1;1M\u001b[<0;1;1m"
                                            let! _ = waitForFrame "helloX"

                                            Expect.equal
                                                editor.Text
                                                "helloX"
                                                "neither press nor double click restores an unpainted old draft"

                                            Expect.all
                                                changes
                                                (fun text -> text = "helloX")
                                                "pointer actions never publish stale text"

                                            device.Push "\u001b[<0;1;1M\u001b[<0;1;1m\u001b[<0;1;1M\u001b[<0;1;1m"

                                            do!
                                                waitUntil "current text selected" (fun () ->
                                                    editor.SelectedText = "helloX")


                                            return
                                                Expect.equal
                                                    (editor.Undo()).Text
                                                    "hello"
                                                    "selection retains the current undo history"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited170 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited170) "loop stops"
                                        }))
                        }

                    testCaseTask "a modal opened during pointer capture cancels the covered action"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            use checkpoint = new InputCheckpoint(device)
                            let mutable modal = false
                            let mutable starts = 0
                            let mutable moves = 0
                            let mutable finishes = 0
                            let mutable clicks = 0

                            let view () =
                                let target =
                                    Ui.canvas
                                        {
                                            Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                            Measure = fun _ -> 1
                                            Focusable = true
                                        }
                                    |> Ui.key "target"
                                    |> Ui.fixedHeight 1
                                    |> Ui.bind (fun bindings ->
                                        bindings.Click <- Some(fun _ -> clicks <- clicks + 1)

                                        bindings.Drag <-
                                            Some(fun _ ->
                                                starts <- starts + 1

                                                Some
                                                    {
                                                        Move = fun _ -> moves <- moves + 1
                                                        Wheel = None
                                                        Finish = fun _ -> finishes <- finishes + 1
                                                    }))

                                Ui.layers
                                    [
                                        Ui.layer target
                                        if modal then
                                            Ui.scrimModal None (Ui.placed 10 0 (Ui.text "Modal" |> Ui.fixedWidth 8))
                                    ]

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view () |> checkpoint.Bind)),
                                    frameCommitted = commitFrame
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "target"
                                            device.Push "\u001b[<0;1;1M"
                                            do! waitUntil "captured press" (fun () -> starts = 1)
                                            app.Post(fun () -> modal <- true)
                                            let! _ = waitForFrame "Modal"
                                            do! checkpoint.Push "\u001b[<32;2;1M\u001b[<0;2;1m"
                                            Expect.equal moves 0 "drag cannot reach a control covered by a modal"
                                            Expect.equal finishes 0 "covered drag does not finish"
                                            return Expect.equal clicks 0 "covered click is cancelled"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited175 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited175) "loop stops"
                                        }))
                        }

                    testCaseTask "drag capture follows the same control through redraw and resize"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let mutable starts = 0
                            let mutable movedWidth = 0
                            let mutable finishedWidth = 0

                            let view () =
                                Ui.canvas
                                    {
                                        Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                        Measure = fun _ -> 1
                                        Focusable = true
                                    }
                                |> Ui.key "target"
                                |> Ui.bind (fun bindings ->
                                    bindings.Drag <-
                                        Some(fun _ ->
                                            starts <- starts + 1

                                            Some
                                                {
                                                    Move = fun args -> movedWidth <- args.Bounds.Width
                                                    Wheel = None
                                                    Finish = fun args -> finishedWidth <- args.Bounds.Width
                                                }))

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "target"
                                            device.Push "\u001b[<0;1;1M"
                                            do! waitUntil "captured press" (fun () -> starts = 1)
                                            app.Invalidate()
                                            device.Resize(12, 3)

                                            do!
                                                waitUntil "resized frame" (fun () ->
                                                    app.Bounds("target")
                                                    |> Option.exists (fun bounds -> bounds.Width = 12))

                                            device.Push "\u001b[<32;2;1M\u001b[<0;2;1m"
                                            do! waitUntil "drag finish" (fun () -> finishedWidth = 12)
                                            return Expect.equal movedWidth 12 "movement uses the current bounds"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited180 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited180) "loop stops"
                                        }))
                        }

                    testCaseTask "right drag captures only its button and preserves right click fallback"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let mutable starts, moves, finishes, clicks, leftStarts = 0, 0, 0, 0, 0
                            let mutable enabled = true
                            let mutable movedWidth = 0

                            let view () =
                                Ui.canvas
                                    {
                                        Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                        Measure = fun _ -> 1
                                        Focusable = true
                                    }
                                |> Ui.key "target"
                                |> Ui.bind (fun bindings ->
                                    bindings.RightClick <- Some(fun _ -> clicks <- clicks + 1)

                                    bindings.Drag <-
                                        Some(fun _ ->
                                            leftStarts <- leftStarts + 1
                                            None)

                                    bindings.RightDrag <-
                                        Some(fun args ->
                                            Expect.equal args.Button Right "right start receives its button"

                                            if not enabled then
                                                None
                                            else
                                                starts <- starts + 1

                                                Some
                                                    {
                                                        Move =
                                                            fun args ->
                                                                moves <- moves + 1
                                                                movedWidth <- args.Bounds.Width
                                                        Wheel = None
                                                        Finish = fun _ -> finishes <- finishes + 1
                                                    }))

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "target"
                                            device.Push "\u001b[<2;1;1M"
                                            do! waitUntil "right capture" (fun () -> starts = 1)
                                            app.Invalidate()
                                            device.Resize(12, 3)

                                            do!
                                                waitUntil "right capture resize" (fun () ->
                                                    app.Bounds("target") |> Option.exists (fun b -> b.Width = 12))

                                            device.Push "\u001b[<32;2;1M\u001b[<0;2;1m\u001b[<34;18;3M\u001b[<2;18;3m"

                                            do! waitUntil "right drag finish outside control" (fun () -> finishes = 1)

                                            Expect.equal moves 1 "other button movement is ignored"
                                            Expect.equal movedWidth 12 "captured right drag uses resized bounds"
                                            Expect.equal clicks 0 "drag suppresses right click"
                                            device.Push "\u001b[<2;1;1M\u001b[<2;1;1m"
                                            do! waitUntil "stationary right click" (fun () -> clicks = 1)
                                            Expect.equal finishes 2 "stationary capture finishes once"
                                            enabled <- false
                                            device.Push "\u001b[<2;1;1M"

                                            do! waitUntil "declined right drag clicks on press" (fun () -> clicks = 2)

                                            device.Push "\u001b[<2;1;1m\u001b[<0;1;1M"

                                            do! waitUntil "left drag remains independent" (fun () -> leftStarts = 1)

                                            return Expect.equal starts 2 "left press does not start right capture"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited188 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited188) "loop stops"
                                        }))
                        }

                    testCaseTask "a captured click survives redraw and resize without a drag"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let mutable starts = 0
                            let mutable finishes = 0
                            let mutable clicks = 0
                            let mutable pressWidth = 0

                            let view () =
                                Ui.canvas
                                    {
                                        Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                        Measure = fun _ -> 1
                                        Focusable = true
                                    }
                                |> Ui.key "target"
                                |> Ui.bind (fun bindings ->
                                    bindings.Click <-
                                        Some(fun args ->
                                            clicks <- clicks + 1
                                            pressWidth <- args.Bounds.Width)

                                    bindings.Drag <-
                                        Some(fun _ ->
                                            starts <- starts + 1

                                            Some
                                                {
                                                    Move = ignore
                                                    Wheel = None
                                                    Finish = fun args -> finishes <- args.Bounds.Width
                                                }))

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "target"
                                            device.Push "\u001b[<0;1;1M"
                                            do! waitUntil "captured press" (fun () -> starts = 1)
                                            app.Invalidate()
                                            device.Resize(12, 3)

                                            do!
                                                waitUntil "resized frame" (fun () ->
                                                    app.Bounds("target")
                                                    |> Option.exists (fun bounds -> bounds.Width = 12))

                                            device.Push "\u001b[<0;1;1m"
                                            do! waitUntil "captured click" (fun () -> clicks = 1)
                                            Expect.equal finishes 12 "drag finish uses the current owner bounds"

                                            return
                                                Expect.equal
                                                    pressWidth
                                                    20
                                                    "click keeps its press coordinates and bounds"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited193 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited193) "loop stops"
                                        }))
                        }

                    testCaseTask "removed anonymous control cannot finish an earlier pointer capture"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            use checkpoint = new InputCheckpoint(device)
                            let mutable shown = true
                            let mutable starts = 0
                            let mutable finishes = 0
                            let mutable clicks = 0

                            let view () =
                                if shown then
                                    Ui.canvas
                                        {
                                            Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                            Measure = fun _ -> 1
                                            Focusable = false
                                        }
                                    |> Ui.bind (fun bindings ->
                                        bindings.Click <- Some(fun _ -> clicks <- clicks + 1)

                                        bindings.Drag <-
                                            Some(fun _ ->
                                                starts <- starts + 1

                                                Some
                                                    {
                                                        Move = ignore
                                                        Wheel = None
                                                        Finish = fun _ -> finishes <- finishes + 1
                                                    }))
                                else
                                    Ui.text "gone"

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view () |> checkpoint.Bind)),
                                    frameCommitted = commitFrame
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "target"
                                            device.Push "\u001b[<0;1;1M"
                                            do! waitUntil "anonymous capture" (fun () -> starts = 1)
                                            app.Post(fun () -> shown <- false)
                                            let! _ = waitForFrame "gone"
                                            do! checkpoint.Push "\u001b[<0;1;1m"
                                            Expect.equal finishes 0 "removed anonymous drag does not finish"
                                            return Expect.equal clicks 0 "removed anonymous click does not fire"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited198 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited198) "loop stops"
                                        }))
                        }

                    testCaseTask "a second press replaces the earlier pending click and drag"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(20, 3)
                            let mutable starts = 0
                            let mutable finishes = 0
                            let mutable firstClicks = 0
                            let mutable secondClicks = 0

                            let view () =
                                Ui.vertical
                                    [
                                        Ui.canvas
                                            {
                                                Draw =
                                                    fun painter -> painter.Write(0, 0, "first", Style.Default) |> ignore
                                                Measure = fun _ -> 1
                                                Focusable = true
                                            }
                                        |> Ui.key "first"
                                        |> Ui.fixedHeight 1
                                        |> Ui.bind (fun bindings ->
                                            bindings.Click <- Some(fun _ -> firstClicks <- firstClicks + 1)

                                            bindings.Drag <-
                                                Some(fun _ ->
                                                    starts <- starts + 1

                                                    Some
                                                        {
                                                            Move = ignore
                                                            Wheel = None
                                                            Finish = fun _ -> finishes <- finishes + 1
                                                        }))
                                        Ui.button "second" (fun () -> secondClicks <- secondClicks + 1)
                                        |> Ui.key "second"
                                    ]

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "[second]"
                                            device.Push "\u001b[<0;1;1M"
                                            do! waitUntil "first captured press" (fun () -> starts = 1)
                                            device.Push "\u001b[<0;1;2M\u001b[<0;1;2m"
                                            do! waitUntil "second activation" (fun () -> secondClicks = 1)
                                            Expect.equal finishes 0 "first drag was replaced"
                                            return Expect.equal firstClicks 0 "first click was replaced"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited202 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited202) "loop stops"
                                        }))
                        }

                    testCaseTask "queued pointer input targets the displayed layout until the next frame"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(30, 8)
                            let mutable expanded = false
                            let selected = Collections.Concurrent.ConcurrentQueue<string>()

                            let view () =
                                Ui.vertical
                                    [
                                        Ui.button "Expand" (fun () -> expanded <- true) |> Ui.key "expand"
                                        if expanded then
                                            Ui.text "New row"
                                        Ui.listBox
                                            {
                                                Items = [ "kind"; "model" ] |> ImmutableArray.CreateRange
                                                StyledRanges = Map.empty
                                                ValueColumns = ImmutableArray.Empty
                                                SectionHeaders = Set.empty
                                                Dividers = Set.empty
                                                ActivateOnClick = true
                                                ActiveWhenUnfocused = false
                                                ViewKey = None
                                                Selected = 0
                                                OnFocus = ignore
                                                OnActivate = fun index -> selected.Enqueue([ "kind"; "model" ][index])
                                            }
                                        |> Ui.key "fields"
                                        |> Ui.fixedHeight 2
                                    ]

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "model"

                                            device.Push
                                                "\u001b[<0;1;1M\u001b[<0;1;1m\u001b[B\u001b[<0;3;3M\u001b[<0;3;3m"

                                            do! waitUntil "clicked field" (fun () -> not selected.IsEmpty)

                                            return
                                                Expect.equal
                                                    (selected.ToArray())
                                                    [| "model" |]
                                                    "unpainted inserted row cannot retarget the click"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited205 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited205) "loop stops"
                                        }))
                        }

                    testCaseTask "a posted row removal resets list focus before another frame can draw"
                    <| fun () ->
                        task {
                            let terminal = TestTerminalDevice(24, 3)
                            use writing = new ManualResetEventSlim(false)
                            use release = new ManualResetEventSlim(false)

                            let device =
                                BlockingFrameDevice(terminal, writing, release, frameMarker = "Project A")

                            let focused =
                                TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let activated =
                                TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable items = [ "Project A"; "Project B" ]
                            let mutable selected = 0

                            let view () =
                                Ui.listBox
                                    {
                                        Items = items |> ImmutableArray.CreateRange
                                        StyledRanges = Map.empty
                                        ValueColumns = ImmutableArray.Empty
                                        SectionHeaders = Set.empty
                                        Dividers = Set.empty
                                        ActivateOnClick = false
                                        ActiveWhenUnfocused = false
                                        ViewKey = None
                                        Selected = selected
                                        OnFocus =
                                            fun index ->
                                                selected <- index
                                                focused.SetResult index
                                        OnActivate = fun index -> activated.SetResult items[index]
                                    }
                                |> Ui.key "list"

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view ())),
                                    frameInterval = TimeSpan.FromSeconds 1.
                                )

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! blocked =
                                                TestWait.ForSignal(writing.WaitHandle, TimeSpan.FromSeconds 3.)

                                            Expect.isTrue blocked "the initial frame holds the output writer"
                                            terminal.Push "\u001b[B"
                                            let! index = focused.Task.WaitAsync cancellation.Token
                                            Expect.equal index 1 "Down selects Project B"

                                            app.Post(fun () ->
                                                items <- [ "Unavailable"; "Project A" ]
                                                selected <- 0
                                                terminal.Push "\r")

                                            let! item = activated.Task.WaitAsync cancellation.Token

                                            Expect.equal
                                                item
                                                "Unavailable"
                                                "Enter targets the placeholder at index zero"
                                        })
                                    (fun () ->
                                        task {
                                            release.Set()
                                            app.Stop()
                                            do! awaitRun running
                                        })
                        }

                    testCase "list preparation reconciles owner selection before later reordering"
                    <| fun () ->
                        let spec =
                            {
                                Items = [ "A"; "B" ] |> ImmutableArray.CreateRange
                                StyledRanges = Map.empty
                                ValueColumns = ImmutableArray.Empty
                                SectionHeaders = Set.empty
                                Dividers = Set.empty
                                ActivateOnClick = true
                                ActiveWhenUnfocused = false
                                ViewKey = None
                                Selected = 0
                                OnFocus = ignore
                                OnActivate = ignore
                            }

                        let moved, _ = UiViewState.Empty.MoveList("list", spec, 1)
                        let bounds = { X = 0; Y = 0; Width = 20; Height = 3 }
                        let owner = { spec with Selected = 1 }

                        let tree =
                            UiLayout.arrange moved "list" (Ui.listBox owner |> Ui.key "list") bounds bounds

                        let prepared = UiPrepare.update moved tree

                        let reordered =
                            { spec with
                                Items = [ "B"; "A" ] |> ImmutableArray.CreateRange
                                Selected = 0
                            }

                        Expect.equal
                            (prepared.ListIndex("list", reordered))
                            0
                            "owner moves selection with the same item"

                        Expect.equal (moved.ListIndex("list", spec)) 1 "the prior interaction snapshot is unchanged"

                    testCase "layout preparation and repeated drawing leave input snapshots unchanged"
                    <| fun () ->
                        let sample = Sample()
                        sample.Editor <- TextEditor "one\ntwo\nthree\nfour\nfive"
                        let initial = UiViewState.Empty

                        let bounds =
                            {
                                X = 0
                                Y = 0
                                Width = 24
                                Height = 10
                            }

                        let arranged = UiLayout.arrange initial "editor" (view sample ()) bounds bounds
                        Expect.equal initial UiViewState.Empty "arrangement does not write scroll state"
                        let prepared = UiPrepare.update initial arranged

                        let draw () =
                            let buffer = CellBuffer(bounds.Width, bounds.Height)
                            let focus = Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

                            let cursor =
                                UiDraw.draw Theme.Plain prepared "editor" focus ValueNone Style.Default buffer arranged

                            FrameOutput.render
                                OutputOptions.Conservative
                                ValueNone
                                {
                                    Cells = buffer
                                    Cursor = cursor
                                    CursorColor = Default
                                }

                        let first = draw ()
                        let second = draw ()
                        Expect.equal second first "drawing the same values is deterministic"
                        Expect.equal initial UiViewState.Empty "preparation produces a replacement snapshot"
                        Expect.equal (UiPrepare.update initial arranged) prepared "preparation is deterministic"

                    testCase "editor row cache keeps only the latest width and returns caller-owned arrays"
                    <| fun () ->
                        let text = "a中e\u0301🙂z"
                        let narrow = EditorLayout.geometry text 3 true
                        let again = EditorLayout.geometry text 3 true
                        Expect.isTrue (obj.ReferenceEquals(narrow, again)) "same text and width reuse geometry"

                        let publicRows = EditorLayout.rows text 3 true
                        let expected = publicRows |> Array.copy
                        publicRows[0] <- { Start = 999; Finish = 999 }
                        Expect.equal (EditorLayout.rows text 3 true) expected "a caller cannot change cached rows"

                        let wide = EditorLayout.geometry text 6 true
                        Expect.isFalse (obj.ReferenceEquals(narrow, wide)) "another width replaces the cached geometry"
                        let rebuilt = EditorLayout.geometry text 3 true
                        Expect.isFalse (obj.ReferenceEquals(narrow, rebuilt)) "the prior width is not retained"
                        Expect.equal rebuilt.Rows narrow.Rows "eviction does not change Unicode wrapping"

                    testCase "cached editor columns retain prefix semantics inside a newly joined grapheme"
                    <| fun () ->
                        let text = "e\u0301👩‍💻🇺🇸"
                        let geometry = EditorLayout.geometry text 80 false

                        for offset in 0 .. text.Length do
                            if offset = text.Length || not (Char.IsLowSurrogate text[offset]) then
                                Expect.equal
                                    (EditorLayout.columnAt geometry 0 offset text)
                                    (EditorLayout.columnOf text geometry.Rows[0] offset)
                                    "cached columns agree with direct prefix measurement at every scalar boundary"

                    testCaseTask "an unwrapped long line clips before a partial wide grapheme and keeps hit testing"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(6, 2)
                            let prefix = String('a', 4096)
                            let mutable editor = TextEditor(prefix + "中e\u0301🙂z")

                            let view () =
                                Ui.editor
                                    {
                                        Editor = editor
                                        OnChange = fun next -> editor <- next
                                        Prompt = ""
                                        PromptStyle = Style.Default
                                        ShowPlaceholderWhenFocused = false
                                        Placeholder = ""
                                        Wrap = false
                                        Multiline = true
                                        MinimumRows = 1
                                        MaximumRows = 1
                                    }
                                |> Ui.key "editor"
                                |> Ui.fixedHeight 1

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "e\u0301🙂z"
                                            let row = device.Read(fun screen -> screen.RowText 0)

                                            Expect.isTrue
                                                (row.StartsWith(" e\u0301🙂z", StringComparison.Ordinal))
                                                "partial 中 is clipped"

                                            device.Push "\u001b[<0;1;1M"

                                            return!
                                                waitUntil "hit after clipped wide grapheme" (fun () ->
                                                    editor.Cursor = prefix.Length + 1)

                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()

                                            let! awaited208 =
                                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                                            return Expect.isTrue (awaited208) "loop stops"
                                        }))
                        }

                    testCaseTask "failed restore output still stops the terminal device"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(40, 10)
                            let device = FaultingDevice(inner, failRestoreWrite = true)
                            let app = UiApp(device, (fun () -> UiFrame.Plain((view (Sample())) ())))
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync cancellation.Token
                            do! waitUntil "started" (fun () -> app.Running)
                            app.Stop()

                            let! awaited210 =
                                Galatea.TestSupport.TestWait.ForTask(running, TimeSpan.FromSeconds 5.)

                            Expect.isTrue (awaited210) "run ends"
                            Expect.isTrue device.Stopped "device is stopped even if output fails"
                            Expect.isFalse app.Running "run state is cleared"
                        }

                    testCaseTask "failed startup stops the device without entering terminal modes"
                    <| fun () ->
                        task {
                            let inner = TestTerminalDevice(40, 10)
                            let device = FaultingDevice(inner, failStart = true)
                            let app = UiApp(device, (fun () -> UiFrame.Plain((view (Sample())) ())))
                            let running = app.RunAsync CancellationToken.None

                            let! error =
                                task {
                                    try
                                        do! running
                                        return None
                                    with :? IO.IOException as error ->
                                        return Some error
                                }

                            Expect.isSome error "startup failure is reported"
                            Expect.isTrue device.Stopped "partial startup is cleaned up"
                            Expect.equal inner.Output "" "no terminal escapes are written after startup fails"
                            Expect.isFalse app.Running "run state is cleared"
                        }
                ]
            testList
                "unit"
                [
                    testCaseTask "canvas motion and empty frames leave the next visible frame due"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 3)
                            let mutable label = "idle"
                            let mutable draws = 0

                            let first =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let moved =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let updated =
                                TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let mutable outputAtEmptyFrame = ""
                            let mutable emptyAt = 0L

                            let view () =
                                Ui.canvas
                                    {
                                        Draw = fun painter -> painter.Write(0, 0, label, Style.Default) |> ignore
                                        Measure = fun _ -> 3
                                        Focusable = false
                                    }
                                |> Ui.fillWidth

                            let interval = TimeSpan.FromSeconds 1.
                            let mutable invalidate = ignore
                            let beforeFrame = fun () -> Interlocked.Increment(&draws) |> ignore

                            let frameCompleted =
                                fun timing ->
                                    if timing.OutputCharacters = 0 && emptyAt = 0L then
                                        outputAtEmptyFrame <- device.Output
                                        emptyAt <- Diagnostics.Stopwatch.GetTimestamp()
                                        label <- "new frame"
                                        invalidate ()
                                    elif device.Contains "new frame" then
                                        updated.TrySetResult(Diagnostics.Stopwatch.GetElapsedTime emptyAt) |> ignore
                                    else
                                        first.TrySetResult() |> ignore

                            let afterUpdate = fun () -> moved.TrySetResult() |> ignore

                            let app =
                                UiApp(
                                    device,
                                    (fun () -> UiFrame.Plain(view ())),
                                    frameInterval = interval,
                                    beforeFrame =
                                        (fun () ->
                                            beforeFrame ()
                                            true),
                                    frameCompleted = frameCompleted,
                                    afterUpdate = afterUpdate
                                )

                            invalidate <- app.Invalidate

                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! first.Task.WaitAsync(cancellation.Token)
                                            do! Task.Delay(interval, cancellation.Token)
                                            let before = device.Output
                                            device.Push "\u001b[<35;2;2M\u001b[<35;10;2M"
                                            do! moved.Task.WaitAsync(cancellation.Token)
                                            do! Task.Delay(50, cancellation.Token)

                                            Expect.equal
                                                (Volatile.Read(&draws))
                                                1
                                                "motion in the canvas schedules no draw"

                                            Expect.equal device.Output before "motion writes no bytes"

                                            app.Invalidate()
                                            let! elapsed = updated.Task.WaitAsync(cancellation.Token)
                                            Expect.equal outputAtEmptyFrame before "an empty draw writes no bytes"

                                            Expect.isLessThan
                                                elapsed
                                                (TimeSpan.FromMilliseconds 800.)
                                                "the next invalidation draws within the old interval"
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        })
                        }

                    testCaseTask "hover enter fires once per keyed target and rearms after leaving"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(30, 8)
                            let entered = System.Collections.Concurrent.ConcurrentQueue<string>()

                            let control key =
                                Ui.button key ignore
                                |> Ui.key key
                                |> Ui.bind (fun b -> b.HoverEnter <- Some(fun () -> entered.Enqueue key))

                            let view () =
                                Ui.vertical [ control "first"; control "second"; Ui.text "outside" ]

                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(device, (fun () -> UiFrame.Plain(view ())), frameCommitted = commitFrame)

                            use stop = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                            let running = app.RunAsync stop.Token

                            let exercise () =
                                task {
                                    let! _ = waitForFrame "outside"
                                    device.Push "\u001b[<35;1;1M"
                                    do! waitUntil "first entry" (fun () -> entered.Count = 1)
                                    app.Invalidate()
                                    device.Push "\u001b[<35;2;1M\u001b[<35;1;2M"
                                    do! waitUntil "crossing" (fun () -> entered.Count >= 2)
                                    device.Push "\u001b[<35;1;3M\u001b[<35;2;2M"
                                    do! waitUntil "reentry" (fun () -> entered.Count >= 3)

                                    Expect.sequenceEqual
                                        (entered.ToArray())
                                        [ "first"; "second"; "second" ]
                                        "callback identity survives redraws"
                                }

                            do!
                                withAsyncCleanup exercise (fun () ->
                                    task {
                                        app.Stop()
                                        do! running
                                    })
                        }

                    testCaseTask "mouse motion enters, crosses, and leaves button and list hover styling"
                    <| fun () ->
                        task {
                            let device = TestTerminalDevice(24, 8)
                            let sample = Sample()
                            let hover = Indexed 2uy

                            let mutable activity = 0
                            let userActivity = fun () -> Interlocked.Increment(&activity) |> ignore
                            let commitFrame, waitForFrame = observeScreen device

                            let app =
                                UiApp(
                                    device,
                                    (fun () ->
                                        { UiFrame.Plain(view sample ()) with
                                            Theme =
                                                { Theme.Plain with
                                                    Hover =
                                                        { Style.Default with
                                                            Foreground = hover
                                                        }
                                                }
                                        }),
                                    userActivity = userActivity,
                                    frameCommitted = commitFrame
                                )

                            let move column row =
                                device.Push(sprintf "\u001b[<35;%d;%dM" (column + 1) (row + 1))

                            let hovered column row =
                                device.Cell(column, row).Style.Foreground = hover


                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let running = app.RunAsync cancellation.Token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! _ = waitForFrame "third"
                                            move 0 2
                                            do! waitUntil "button hover" (fun () -> hovered 0 2)
                                            move 1 2
                                            move 0 4

                                            do!
                                                waitUntil "hover leaves button and enters list" (fun () ->
                                                    not (hovered 0 2) && hovered 2 4)

                                            move 0 5

                                            do!
                                                waitUntil "hover moves within list" (fun () ->
                                                    not (hovered 2 4) && hovered 2 5)

                                            move 0 0
                                            do! waitUntil "hover leaves list" (fun () -> not (hovered 2 5))
                                            Expect.equal (Volatile.Read(&activity)) 0 "hover never reports activity"

                                            device.Push "\u001b[<3;1;3M\u001b[<31;1;3M\u001b[<35;1;3M"

                                            do!
                                                waitUntil "motion after both releases reaches button" (fun () ->
                                                    hovered 0 2)

                                            Expect.equal
                                                (Volatile.Read(&activity))
                                                0
                                                "neither release reports activity"

                                            let inputs =
                                                [
                                                    "\u001b[A"
                                                    "x"
                                                    "\u001b[200~paste\u001b[201~"
                                                    "\u001b[<0;1;3M"
                                                    "\u001b[<32;2;3M"
                                                    "\u001b[<67;2;3M"
                                                ]

                                            for index, input in List.indexed inputs do
                                                device.Push input

                                                do!
                                                    waitUntil "active input notification" (fun () ->
                                                        Volatile.Read(&activity) = index + 1)
                                        })
                                    (fun () ->
                                        task {
                                            app.Stop()
                                            do! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        })
                        }
                ]
        ]
