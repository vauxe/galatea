module Galatea.Terminal.UiAppTests

open System
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Terminal

let private waitUntil (description: string) (condition: unit -> bool) =
    let deadline = DateTime.UtcNow.AddSeconds 5.

    while not (condition ()) do
        if DateTime.UtcNow > deadline then
            failtestf "Timed out waiting for %s" description

        Thread.Sleep 10

let private waitScreen (device: TestTerminalDevice) (text: string) =
    let deadline = DateTime.UtcNow.AddSeconds 5.

    while not (device.Contains text) do
        if DateTime.UtcNow > deadline then
            failtestf "Timed out waiting for %A. Screen:\n%s" text device.Text

        Thread.Sleep 10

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
            [ Ui.text "Title"
              Ui.editor
                  { Editor = sample.Editor
                    OnChange = fun editor -> sample.Editor <- editor
                    Prompt = "> "
                    PromptStyle = Style.Default
                    Placeholder = "Type here"
                    Wrap = true
                    Multiline = true
                    MaximumRows = 3 }
              |> Ui.key "editor"
              |> Ui.region "composer"
              Ui.button "OK" (fun () -> sample.Activated.Add "ok") |> Ui.key "ok"
              Ui.listBox
                  { Items = [ "first"; "second"; "third" ]
                    Selected = sample.Selected
                    OnFocus = fun index -> sample.Selected <- index
                    OnActivate = fun index -> sample.Activated.Add(sprintf "item %d" index) }
              |> Ui.key "list"
              |> Ui.fixedHeight 3 ]
        |> Ui.fill

    let layers =
        [ Ui.layer screen
          if sample.Dialog then
              Ui.modal
                  (Some(fun () ->
                      sample.Dismissed <- sample.Dismissed + 1
                      sample.Dialog <- false))
                  (Ui.placed
                      10
                      2
                      (Ui.border
                          { Style = Style.Default
                            FocusedStyle = None
                            Title = "" }
                          (Ui.button "Close" (fun () -> sample.Dialog <- false) |> Ui.key "close")
                       |> Ui.fixedWidth 12
                       |> Ui.fixedHeight 3)) ]

    Ui.layers layers |> Ui.bind navigation

let private start (device: TestTerminalDevice) (sample: Sample) =
    let app = UiApp(device, view sample)
    let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
    let running = app.RunAsync cancellation.Token
    app, running, cancellation

let private finish (app: UiApp) (running: Task) (cancellation: CancellationTokenSource) =
    app.Stop()

    if not (running.Wait(TimeSpan.FromSeconds 5.)) then
        failtest "The loop did not stop."

    cancellation.Dispose()

type private FaultingDevice(inner: TestTerminalDevice, ?failStart: bool, ?failRead: bool, ?failRestoreWrite: bool) =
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
            if defaultArg failRead false then
                Task.FromException<byte array>(IO.IOException "input failed")
            else
                (inner :> ITerminalDevice).Read token

        member _.Write(text) =
            if defaultArg failRestoreWrite false && text.Contains "\u001b[?1049l" then
                raise (IO.IOException "output failed during restore")

            (inner :> ITerminalDevice).Write text

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

type private BlockingFrameDevice
    (inner: TestTerminalDevice, writing: ManualResetEventSlim, release: ManualResetEventSlim) =
    interface ITerminalDevice with
        member _.Size = (inner :> ITerminalDevice).Size
        member _.Start() = (inner :> ITerminalDevice).Start()
        member _.Stop() = (inner :> ITerminalDevice).Stop()
        member _.Read(token) = (inner :> ITerminalDevice).Read token

        member _.Write(text) =
            if text.Contains("BLOCK", StringComparison.Ordinal) then
                writing.Set()
                release.Wait(TimeSpan.FromSeconds 5.) |> ignore

            (inner :> ITerminalDevice).Write text

        [<CLIEvent>]
        member _.Resized = (inner :> ITerminalDevice).Resized

let tests =
    testList
        "ui app"
        [ testList
              "integration"
              [ testCase "pre-run invalidation cannot suppress an update after startup"
                <| fun () ->
                    let device = TestTerminalDevice(24, 3)
                    let mutable label = "before"
                    let app = UiApp(device, fun () -> Ui.text label)
                    app.Invalidate()
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "before"
                        label <- "after"
                        app.Invalidate()
                        waitScreen device "after"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "vertical editor movement keeps a cell column across short rows and reaches draft ends"
                <| fun () ->
                    let device = TestTerminalDevice(20, 5)
                    let mutable editor = (TextEditor "abcdef\nx\nabcdef").SetCursor 5

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange = fun next -> editor <- next
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = true
                              Multiline = true
                              MaximumRows = 3 }
                        |> Ui.key "editor"
                        |> Ui.fixedHeight 3

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    let press sequence position description =
                        device.Push sequence
                        waitUntil description (fun () -> editor.Cursor = position)

                    try
                        waitScreen device "abcdef"
                        press "\u001b[B" 8 "down clamps to the short row"
                        press "\u001b[B" 14 "down restores the preferred column"
                        press "\u001b[A" 8 "up clamps to the short row"
                        press "\u001b[A" 5 "up restores the preferred column"
                        press "\u001b[D" 4 "left resets the preferred column"
                        press "\u001b[B" 8 "down clamps after horizontal movement"
                        press "\u001b[B" 13 "down uses the new preferred column"
                        press "\u001b[B" 15 "down from the last row reaches the draft end"
                        press "\u001b[A" 8 "up still traverses the short row"
                        press "\u001b[A" 4 "up returns to the new preferred column"
                        press "\u001b[A" 0 "up from the first row reaches the draft start"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "vertical movement crosses soft wraps at grapheme cell boundaries"
                <| fun () ->
                    let device = TestTerminalDevice(4, 4)
                    let mutable editor = (TextEditor "a中e\u0301z123").SetCursor 2

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange = fun next -> editor <- next
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = true
                              Multiline = true
                              MaximumRows = 4 }
                        |> Ui.key "editor"
                        |> Ui.fixedHeight 4

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "a中"
                        device.Push "\u001b[B"
                        waitUntil "down to the same cell column after soft wrap" (fun () -> editor.Cursor = 7)
                        device.Push "\u001b[A"
                        waitUntil "up to the boundary after the wide grapheme" (fun () -> editor.Cursor = 2)
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "the runtime probes, draws, edits, and places the terminal cursor for input methods"
                <| fun () ->
                    let device =
                        TestTerminalDevice(40, 10, background = (30uy, 37uy, 46uy), keyboard = true)

                    let sample = Sample()
                    let app, running, cancellation = start device sample
                    waitScreen device "Type here"
                    Expect.equal app.Capabilities.Background (Some(30uy, 37uy, 46uy)) "OSC 11 background"
                    Expect.equal app.Capabilities.KeyboardFlags (Some 0) "keyboard flags answered"
                    Expect.isTrue app.Capabilities.SynchronizedOutput "DECRPM answered"
                    Expect.isTrue (device.Read _.AlternateScreen) "alternate screen"
                    Expect.equal (device.Read _.KeyboardFlags) 1 "disambiguation pushed"
                    Expect.equal app.FocusedKey "editor" "first focusable element"
                    Expect.equal app.FocusedRegion (Some "composer") "region of focus"

                    device.Push "中文 ok"
                    waitScreen device "> 中文 ok"
                    Expect.equal sample.Editor.Text "中文 ok" "typed text"

                    waitUntil "cursor" (fun () ->
                        device.Read(fun screen -> screen.Cursor = struct (9, 1) && screen.CursorVisible))

                    Expect.isFalse (device.Contains "Type here") "the placeholder hides while typing"

                    device.Push "\u001b[D\u001b[D\u007f"
                    waitUntil "deletion" (fun () -> sample.Editor.Text = "中文ok")

                    finish app running cancellation
                    Expect.isFalse (device.Read _.AlternateScreen) "main screen restored"
                    Expect.isTrue (device.Read _.CursorVisible) "cursor restored"
                    Expect.equal (device.Read _.KeyboardFlags) 0 "keyboard flags popped"
                    Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 1006)) "mouse reporting off"

                testCase "keys reach the focused control first and bubble to ancestors"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    let sample = Sample()
                    let app, running, cancellation = start device sample
                    waitScreen device "[OK]"
                    device.Push "\t"
                    waitUntil "button focus" (fun () -> app.FocusedKey = "ok")
                    device.Push "\r"
                    waitUntil "activation" (fun () -> sample.Activated.Contains "ok")
                    device.Push "\t\u001b[B\u001b[B"
                    waitUntil "list movement" (fun () -> sample.Selected = 2)
                    waitScreen device "› third"
                    device.Push "\r"
                    waitUntil "list activation" (fun () -> sample.Activated.Contains "item 2")
                    device.Push "\u001b[Z\u001b[Z"
                    waitUntil "reverse traversal" (fun () -> app.FocusedKey = "editor")
                    finish app running cancellation

                testCase "typed runs commit together and a bound character redirects the remaining batch"
                <| fun () ->
                    let device = TestTerminalDevice(40, 5)
                    let mutable first = TextEditor()
                    let mutable second = TextEditor()
                    let mutable firstChanges = 0
                    let mutable secondChanges = 0

                    let editor key value change =
                        Ui.editor
                            { Editor = value
                              OnChange = change
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = true
                              Multiline = true
                              MaximumRows = 1 }
                        |> Ui.key key
                        |> Ui.fixedHeight 1

                    let view () =
                        Ui.vertical
                            [ editor "first" first (fun next ->
                                  first <- next
                                  firstChanges <- firstChanges + 1)
                              |> Ui.bind (fun bindings -> bindings.Bind("x", fun () -> bindings.Focus.Focus "second"))
                              editor "second" second (fun next ->
                                  second <- next
                                  secondChanges <- secondChanges + 1) ]

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitUntil "first editor focus" (fun () -> app.FocusedKey = "first")
                        device.Push "abxCD"
                        waitUntil "batch routed across focus" (fun () -> second.Text = "CD")
                        Expect.equal first.Text "ab" "bound x does not enter the first editor"
                        Expect.equal firstChanges 1 "adjacent text uses one editor commit"
                        Expect.equal secondChanges 1 "remaining adjacent text uses one editor commit"
                        Expect.equal (first.Undo().Text) "" "bulk typing stays one undo step"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "custom text handlers still receive individual graphemes"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let received = Collections.Concurrent.ConcurrentQueue<string>()

                    let view () =
                        Ui.editor
                            { Editor = TextEditor()
                              OnChange = ignore
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = true
                              Multiline = true
                              MaximumRows = 1 }
                        |> Ui.key "editor"
                        |> Ui.bind (fun bindings ->
                            bindings.Text <-
                                Some(fun part ->
                                    received.Enqueue part
                                    true))

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitUntil "editor focus" (fun () -> app.FocusedKey = "editor")
                        device.Push "a中b"
                        waitUntil "individual text callbacks" (fun () -> received.Count = 3)
                        Expect.equal (received.ToArray()) [| "a"; "中"; "b" |] "overriding Text disables bulk insertion"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "large raw text uses bounded commits and one undo step"
                <| fun () ->
                    let device = TestTerminalDevice(40, 4)
                    let input = String('q', 4096)
                    let mutable editor = TextEditor()
                    let mutable changes = 0

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange =
                                fun next ->
                                    editor <- next
                                    changes <- changes + 1
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = true
                              Multiline = true
                              MaximumRows = 2 }
                        |> Ui.key "editor"

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitUntil "editor focus" (fun () -> app.FocusedKey = "editor")
                        device.Push input
                        waitUntil "large raw input committed" (fun () -> editor.Length = input.Length)
                        Expect.equal editor.Text input "all input is retained in order"
                        Expect.equal changes 4 "four bounded text commits replace grapheme-by-grapheme commits"
                        Expect.equal (editor.Undo().Text) "" "chunk boundaries retain typing undo coalescing"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "self-posting work presents intermediate frames"
                <| fun () ->
                    let device = TestTerminalDevice(30, 3)
                    let mutable count = 0
                    let mutable sawIntermediate = false

                    let completed =
                        TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                    let app = UiApp(device, fun () -> Ui.text (sprintf "count=%06d" count))
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "count=000000"

                        let rec work () =
                            count <- count + 1
                            Thread.Sleep 1

                            if count = 64 then
                                sawIntermediate <- not (device.Contains "count=000000")

                            if count < 256 then
                                app.Post work
                            else
                                completed.TrySetResult() |> ignore

                        app.Post work
                        Expect.isTrue (completed.Task.Wait(TimeSpan.FromSeconds 5.)) "queued work completes"
                        waitScreen device "count=000256"
                        Expect.isTrue sawIntermediate "rendering proceeds while later work is queued"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "terminal frame output does not hold the shared state gate"
                <| fun () ->
                    let inner = TestTerminalDevice(20, 3)
                    use writing = new ManualResetEventSlim(false)
                    use release = new ManualResetEventSlim(false)
                    let gate = obj ()
                    let device = BlockingFrameDevice(inner, writing, release)
                    let app = UiApp(device, (fun () -> Ui.text "BLOCK"), gate = gate)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        Expect.isTrue (writing.Wait(TimeSpan.FromSeconds 5.)) "frame write begins"
                        let acquired = Task.Run(fun () -> lock gate (fun () -> true))

                        Expect.isTrue
                            (acquired.Wait(TimeSpan.FromSeconds 1.))
                            "state gate remains available during Write"

                        Expect.isTrue acquired.Result "state gate was acquired"
                    finally
                        release.Set()
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "clicks focus and activate; the wheel never moves focus"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    let sample = Sample()
                    let app, running, cancellation = start device sample
                    waitScreen device "[OK]"

                    let okRow =
                        device.Read(fun screen ->
                            [ 0 .. screen.Height - 1 ]
                            |> List.find (fun row -> (screen.RowText row).StartsWith "[OK]"))

                    device.Push(sprintf "\u001b[<0;2;%dM\u001b[<0;2;%dm" (okRow + 1) (okRow + 1))
                    waitUntil "click activation" (fun () -> sample.Activated.Contains "ok")
                    Expect.equal app.FocusedKey "ok" "click focus"
                    device.Push(sprintf "\u001b[<65;2;%dM" (okRow + 2))
                    waitUntil "wheel on list" (fun () -> sample.Selected = 3 || sample.Selected = 2)
                    Expect.equal app.FocusedKey "ok" "wheel keeps focus"
                    finish app running cancellation

                testCase "wheel scrolls a focused panel and Tab restores focus visibility"
                <| fun () ->
                    let device = TestTerminalDevice(20, 6)

                    let content =
                        Ui.vertical
                            [ Ui.button "Back" ignore |> Ui.key "back"
                              for row in 1..6 do
                                  Ui.text (sprintf "row %d" row)
                              Ui.button "Bottom" ignore |> Ui.key "bottom" ]

                    let view () =
                        Ui.vertical
                            [ Ui.text "Header"
                              Ui.scroll content |> Ui.key "panel" |> Ui.fixedHeight 4
                              Ui.text "Footer" ]
                        |> Ui.fill
                        |> Ui.bind (fun bindings ->
                            bindings.Bind("Tab", bindings.Focus.FocusNext)
                            bindings.Bind("Shift+Tab", bindings.Focus.FocusPrevious))

                    let app = UiApp(device, view)
                    app.Focus "back"
                    let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "[Back]"
                        Expect.isFalse (device.Contains "[Bottom]") "bottom starts outside the viewport"
                        device.Push "\u001b[<65;2;2M\u001b[<65;2;2M"
                        waitScreen device "[Bottom]"
                        Expect.equal app.FocusedKey "back" "wheel does not change focus"
                        Expect.isFalse (device.Contains "[Back]") "manual scroll can hide focused control"
                        Expect.isTrue (device.Contains "Footer") "scrolling stays inside the viewport"
                        app.Invalidate()
                        Thread.Sleep 60
                        Expect.isTrue (device.Contains "[Bottom]") "another frame retains the wheel offset"
                        device.Push "\t"
                        waitUntil "Tab focuses bottom" (fun () -> app.FocusedKey = "bottom")
                        device.Push "\u001b[Z"
                        waitScreen device "[Back]"
                        Expect.equal app.FocusedKey "back" "reverse Tab returns to the first control"
                    finally
                        finish app running cancellation

                testCase "a modal layer takes keys and dismisses on an outside click"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    let sample = Sample()
                    sample.Dialog <- true
                    let app, running, cancellation = start device sample
                    waitScreen device "[Close]"
                    Expect.equal app.FocusedKey "close" "focus is inside the modal layer"
                    Expect.equal (app.Targets |> List.map _.Key) [ "close" ] "only modal controls are reachable"
                    device.Push "\t\t"
                    Thread.Sleep 60
                    Expect.equal app.FocusedKey "close" "Tab stays inside"
                    device.Push "\u001b[<0;1;10M\u001b[<0;1;10m"
                    waitUntil "dismissal" (fun () -> sample.Dismissed = 1)
                    app.Invalidate()
                    waitUntil "modal gone" (fun () -> not (device.Contains "[Close]"))
                    Expect.isEmpty sample.Activated "the click did not reach the screen below"
                    finish app running cancellation

                testCase "dragging selects editor text and the loop can run again with state kept"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    let sample = Sample()
                    sample.Editor <- sample.Editor.Insert "hello world"
                    let app, running, cancellation = start device sample
                    waitScreen device "> hello world"
                    device.Push "\u001b[<0;3;2M\u001b[<32;8;2M\u001b[<0;8;2m"
                    waitUntil "selection" (fun () -> sample.Editor.SelectedText = "hello")
                    device.Push "\t"
                    waitUntil "focus moved" (fun () -> app.FocusedKey = "ok")
                    finish app running cancellation

                    let cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)
                    let again = app.RunAsync cancellation.Token
                    waitUntil "second run" (fun () -> device.Starts = 2 && device.Read _.AlternateScreen)
                    waitScreen device "> hello world"
                    Expect.equal app.FocusedKey "ok" "focus survives a handoff"
                    finish app again cancellation

                testCase "input EOF during terminal probing ends the run"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    device.Close()
                    let app = UiApp(device, view (Sample()))
                    let running = app.RunAsync CancellationToken.None
                    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "EOF ends the run"
                    Expect.isFalse app.Running "run state is cleared"
                    Expect.isFalse (device.Read _.AlternateScreen) "terminal modes are restored"

                testCase "startup input, resize, and actions use the first frame before updating it"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10, modeReports = false)
                    let sample = Sample()
                    let app = UiApp(device, view sample)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token
                    let mutable sawFirstFrame = false

                    try
                        app.Post(fun () -> sawFirstFrame <- device.Contains "Type here")
                        device.Resize(30, 6)
                        device.Push "x"
                        waitUntil "startup action" (fun () -> sawFirstFrame)
                        waitUntil "startup input" (fun () -> sample.Editor.Text = "x")
                        waitScreen device "> x"
                        Expect.equal (device.Read _.Width) 30 "the queued resize is drawn"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "device read failure ends the run and reports the error"
                <| fun () ->
                    let inner = TestTerminalDevice(40, 10)
                    let device = FaultingDevice(inner, failRead = true)
                    let app = UiApp(device, view (Sample()))
                    let running = app.RunAsync CancellationToken.None

                    let error =
                        try
                            running.GetAwaiter().GetResult()
                            None
                        with :? IO.IOException as error ->
                            Some error

                    Expect.isSome error "read failure is reported"
                    Expect.isTrue device.Stopped "terminal mode is restored"
                    Expect.isFalse app.Running "run state is cleared"

                testCase "a delayed UTF-8 continuation still completes one character"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    let sample = Sample()
                    let app, running, cancellation = start device sample
                    waitScreen device "Type here"
                    let bytes = Text.Encoding.UTF8.GetBytes "中"
                    device.PushBytes bytes[..0]
                    Thread.Sleep 80
                    device.PushBytes bytes[1..]
                    waitUntil "completed character" (fun () -> sample.Editor.Text = "中")
                    finish app running cancellation

                testCase "an unsupported terminal is probed without enabling color notifications"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10)
                    let app, running, cancellation = start device (Sample())
                    waitScreen device "Type here"
                    Expect.equal app.Capabilities.ColorUpdateMode (Some 0) "unsupported mode report"
                    Expect.contains (device.Read _.Queries) "DECRQM 2031" "mode was probed"
                    Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 2031)) "mode remains disabled"
                    Expect.isFalse (device.Output.Contains "\u001b[?2031h") "no unsupported mode enable command"
                    finish app running cancellation

                testCase "an already enabled color update mode is left in its original state"
                <| fun () ->
                    let device =
                        TestTerminalDevice(40, 10, background = (10uy, 20uy, 30uy), colorUpdateSetting = 1)

                    let app, running, cancellation = start device (Sample())
                    waitScreen device "Type here"
                    Expect.equal app.Capabilities.ColorUpdateMode (Some 1) "preexisting enabled state"
                    device.SetColors((240uy, 240uy, 240uy), (20uy, 20uy, 20uy))
                    device.Push "\u001b[?997;2n"
                    waitUntil "updated background" (fun () -> app.Capabilities.Background = Some(240uy, 240uy, 240uy))
                    finish app running cancellation
                    Expect.isFalse (device.Output.Contains "\u001b[?2031h") "already enabled mode is not enabled again"
                    Expect.isFalse (device.Output.Contains "\u001b[?2031l") "preexisting mode is not disabled"

                testCase "color notification requeries both colors, redraws, and leaves typed text intact"
                <| fun () ->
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
                            Text = Style.foreground color }

                    let app = UiApp(device, view sample, themeFor = themeFor)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token
                    waitScreen device "Type here"

                    Expect.isTrue
                        (device.Read(fun screen -> screen.ModeEnabled 2031))
                        "mode enabled after supported probe"

                    let before = device.Output.Length
                    device.SetColors((240uy, 240uy, 240uy), (20uy, 20uy, 20uy))
                    device.Push "\u001b[?997;2nhi"

                    waitUntil "updated colors and full frame" (fun () ->
                        app.Capabilities.Background = Some(240uy, 240uy, 240uy)
                        && app.Capabilities.Foreground = Some(20uy, 20uy, 20uy)
                        && device.Cell(0, 0).Style.Foreground = Rgb(20uy, 20uy, 20uy)
                        && sample.Editor.Text = "hi")

                    let updateOutput = device.Output.Substring before
                    Expect.stringContains updateOutput "\u001b]11;?" "background requeried"
                    Expect.stringContains updateOutput "\u001b]10;?" "foreground requeried"
                    Expect.stringContains updateOutput "\u001b[2J" "new theme forced a full repaint"
                    Expect.equal sample.Editor.Text "hi" "protocol bytes never become editor text"
                    finish app running cancellation
                    Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 2031)) "owned mode restored"

                testCase "color reporting is restored and reprobed after a terminal handoff"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10, colorUpdates = true)
                    let app, running, cancellation = start device (Sample())
                    waitScreen device "Type here"
                    Expect.isTrue (device.Read(fun screen -> screen.ModeEnabled 2031)) "first run enables reporting"
                    finish app running cancellation
                    Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 2031)) "handoff disables reporting"

                    use nextCancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let again = app.RunAsync nextCancellation.Token

                    waitUntil "second subscription" (fun () ->
                        device.Starts = 2 && device.Read(fun screen -> screen.ModeEnabled 2031))

                    waitScreen device "Type here"
                    Expect.equal app.Capabilities.ColorUpdateMode (Some 2) "fresh capability report"

                    Expect.equal
                        (device.Read _.Queries |> List.filter ((=) "DECRQM 2031") |> List.length)
                        2
                        "each run probes the current terminal"

                    app.Stop()
                    Expect.isTrue (again.Wait(TimeSpan.FromSeconds 5.)) "second run ends"
                    Expect.isFalse (device.Read(fun screen -> screen.ModeEnabled 2031)) "second cleanup restores mode"

                testCase "cleanup restores reported preexisting modes including hidden cursor and alternate screen"
                <| fun () ->
                    for enabled in [ false; true ] do
                        let device = TestTerminalDevice(40, 10)
                        let modes = [ 1049; 1000; 1002; 1003; 1006; 2004; 1004; 2026 ]

                        let initial =
                            "\u001b[?25l"
                            + (modes
                               |> List.map (fun mode -> sprintf "\u001b[?%d%c" mode (if enabled then 'h' else 'l'))
                               |> String.concat "")

                        (device :> ITerminalDevice).Write initial
                        let app, running, cancellation = start device (Sample())
                        waitScreen device "Title"
                        finish app running cancellation

                        for mode in modes do
                            Expect.equal
                                (device.Read(fun screen -> screen.ModeEnabled mode))
                                enabled
                                (sprintf "mode %d restored" mode)

                        Expect.isFalse (device.Read _.CursorVisible) "initially hidden cursor stays hidden"

                testCase "unreported modes use terminal private mode save and restore"
                <| fun () ->
                    let device = TestTerminalDevice(40, 10, modeReports = false)
                    (device :> ITerminalDevice).Write "\u001b[?25l\u001b[?1003h\u001b[?2004h"
                    let app, running, cancellation = start device (Sample())
                    waitScreen device "Title"
                    finish app running cancellation
                    Expect.isFalse (device.Read _.CursorVisible) "saved cursor mode restored without a query reply"
                    Expect.isTrue (device.Read(fun screen -> screen.ModeEnabled 1003)) "saved mouse tracking restored"
                    Expect.isTrue (device.Read(fun screen -> screen.ModeEnabled 2004)) "saved paste mode restored"
                    Expect.isFalse (device.Read _.AlternateScreen) "original main screen restored"

                testCase "offscreen editor dragging extends selection into the newly scrolled row"
                <| fun () ->
                    let device = TestTerminalDevice(10, 2)
                    let mutable editor = (TextEditor(String.replicate 4 "0123456789")).SetCursor 0

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange = fun next -> editor <- next
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = true
                              Multiline = true
                              MaximumRows = 2 }
                        |> Ui.key "editor"
                        |> Ui.fixedHeight 2

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "0123456789"
                        device.Push "\u001b[<0;1;1M\u001b[<32;1;4M"
                        waitUntil "drag selection" (fun () -> editor.HasSelection)
                        Expect.equal editor.Cursor 20 "selection uses the scroll transition made by the drag"
                        Expect.equal editor.Anchor (Some 0) "drag retains its original anchor"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "typing after editor press survives the pending click and drag"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable editor = TextEditor("hello")

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange = fun next -> editor <- next
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = false
                              Multiline = true
                              MaximumRows = 1 }
                        |> Ui.key "editor"
                        |> Ui.fixedHeight 1

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "hello"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "editor pressed" (fun () -> editor.Cursor = 0)
                        device.Push "X"
                        waitUntil "typed text" (fun () -> editor.Text = "Xhello")
                        device.Push "\u001b[<0;1;1m"
                        Thread.Sleep 60
                        Expect.equal editor.Text "Xhello" "a release must not restore the editor from press"

                        device.Push "\u001b[<0;2;1M"
                        waitUntil "second editor press" (fun () -> editor.Cursor = 1)
                        device.Push "Y"
                        waitUntil "second typed text" (fun () -> editor.Text = "XYhello")
                        device.Push "\u001b[<32;4;1M"
                        Thread.Sleep 60
                        Expect.equal editor.Text "XYhello" "drag movement must preserve intervening typing"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "pointer presses and double clicks cannot replace text typed before its frame"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable editor = TextEditor("hello")
                    let changes = ResizeArray<string>()

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange =
                                fun next ->
                                    editor <- next
                                    changes.Add next.Text
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = false
                              Multiline = true
                              MaximumRows = 1 }
                        |> Ui.key "editor"
                        |> Ui.fixedHeight 1

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "hello"
                        device.Push "X\u001b[<0;1;1M\u001b[<0;1;1m\u001b[<0;1;1M\u001b[<0;1;1m"
                        waitScreen device "helloX"

                        Expect.equal
                            editor.Text
                            "helloX"
                            "neither press nor double click restores an unpainted old draft"

                        Expect.all changes (fun text -> text = "helloX") "pointer actions never publish stale text"
                        device.Push "\u001b[<0;1;1M\u001b[<0;1;1m\u001b[<0;1;1M\u001b[<0;1;1m"
                        waitUntil "current text selected" (fun () -> editor.SelectedText = "helloX")
                        Expect.equal (editor.Undo()).Text "hello" "selection retains the current undo history"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "a modal opened during pointer capture cancels the covered action"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable modal = false
                    let mutable starts = 0
                    let mutable moves = 0
                    let mutable finishes = 0
                    let mutable clicks = 0

                    let view () =
                        let target =
                            Ui.canvas
                                { Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                  Measure = fun _ -> 1
                                  Focusable = true }
                            |> Ui.key "target"
                            |> Ui.fixedHeight 1
                            |> Ui.bind (fun bindings ->
                                bindings.Click <- Some(fun _ -> clicks <- clicks + 1)

                                bindings.Drag <-
                                    Some(fun _ ->
                                        starts <- starts + 1

                                        Some
                                            { Move = fun _ -> moves <- moves + 1
                                              Finish = fun _ -> finishes <- finishes + 1 }))

                        Ui.layers
                            [ Ui.layer target
                              if modal then
                                  Ui.modal None (Ui.placed 10 0 (Ui.text "Modal" |> Ui.fixedWidth 8)) ]

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "target"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "captured press" (fun () -> starts = 1)
                        app.Post(fun () -> modal <- true)
                        waitScreen device "Modal"
                        device.Push "\u001b[<32;2;1M\u001b[<0;2;1m"
                        Thread.Sleep 60
                        Expect.equal moves 0 "drag cannot reach a control covered by a modal"
                        Expect.equal finishes 0 "covered drag does not finish"
                        Expect.equal clicks 0 "covered click is cancelled"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "drag capture follows the same control through redraw and resize"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable starts = 0
                    let mutable movedWidth = 0
                    let mutable finishedWidth = 0

                    let view () =
                        Ui.canvas
                            { Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                              Measure = fun _ -> 1
                              Focusable = true }
                        |> Ui.key "target"
                        |> Ui.bind (fun bindings ->
                            bindings.Drag <-
                                Some(fun _ ->
                                    starts <- starts + 1

                                    Some
                                        { Move = fun args -> movedWidth <- args.Bounds.Width
                                          Finish = fun args -> finishedWidth <- args.Bounds.Width }))

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "target"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "captured press" (fun () -> starts = 1)
                        app.Invalidate()
                        device.Resize(12, 3)

                        waitUntil "resized frame" (fun () ->
                            app.Bounds("target") |> Option.exists (fun bounds -> bounds.Width = 12))

                        device.Push "\u001b[<32;2;1M\u001b[<0;2;1m"
                        waitUntil "drag finish" (fun () -> finishedWidth = 12)
                        Expect.equal movedWidth 12 "movement uses the current bounds"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "a captured click survives redraw and resize without a drag"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable starts = 0
                    let mutable finishes = 0
                    let mutable clicks = 0
                    let mutable pressWidth = 0

                    let view () =
                        Ui.canvas
                            { Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                              Measure = fun _ -> 1
                              Focusable = true }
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
                                        { Move = ignore
                                          Finish = fun args -> finishes <- args.Bounds.Width }))

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "target"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "captured press" (fun () -> starts = 1)
                        app.Invalidate()
                        device.Resize(12, 3)

                        waitUntil "resized frame" (fun () ->
                            app.Bounds("target") |> Option.exists (fun bounds -> bounds.Width = 12))

                        device.Push "\u001b[<0;1;1m"
                        waitUntil "captured click" (fun () -> clicks = 1)
                        Expect.equal finishes 12 "drag finish uses the current owner bounds"
                        Expect.equal pressWidth 20 "click keeps its press coordinates and bounds"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "removed anonymous control cannot finish an earlier pointer capture"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable shown = true
                    let mutable starts = 0
                    let mutable finishes = 0
                    let mutable clicks = 0

                    let view () =
                        if shown then
                            Ui.canvas
                                { Draw = fun painter -> painter.Write(0, 0, "target", Style.Default) |> ignore
                                  Measure = fun _ -> 1
                                  Focusable = false }
                            |> Ui.bind (fun bindings ->
                                bindings.Click <- Some(fun _ -> clicks <- clicks + 1)

                                bindings.Drag <-
                                    Some(fun _ ->
                                        starts <- starts + 1

                                        Some
                                            { Move = ignore
                                              Finish = fun _ -> finishes <- finishes + 1 }))
                        else
                            Ui.text "gone"

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "target"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "anonymous capture" (fun () -> starts = 1)
                        app.Post(fun () -> shown <- false)
                        waitScreen device "gone"
                        device.Push "\u001b[<0;1;1m"
                        Thread.Sleep 60
                        Expect.equal finishes 0 "removed anonymous drag does not finish"
                        Expect.equal clicks 0 "removed anonymous click does not fire"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "a second press replaces the earlier pending click and drag"
                <| fun () ->
                    let device = TestTerminalDevice(20, 3)
                    let mutable starts = 0
                    let mutable finishes = 0
                    let mutable firstClicks = 0
                    let mutable secondClicks = 0

                    let view () =
                        Ui.vertical
                            [ Ui.canvas
                                  { Draw = fun painter -> painter.Write(0, 0, "first", Style.Default) |> ignore
                                    Measure = fun _ -> 1
                                    Focusable = true }
                              |> Ui.key "first"
                              |> Ui.fixedHeight 1
                              |> Ui.bind (fun bindings ->
                                  bindings.Click <- Some(fun _ -> firstClicks <- firstClicks + 1)

                                  bindings.Drag <-
                                      Some(fun _ ->
                                          starts <- starts + 1

                                          Some
                                              { Move = ignore
                                                Finish = fun _ -> finishes <- finishes + 1 }))
                              Ui.button "second" (fun () -> secondClicks <- secondClicks + 1)
                              |> Ui.key "second" ]

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "[second]"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "first captured press" (fun () -> starts = 1)
                        device.Push "\u001b[<0;1;2M\u001b[<0;1;2m"
                        waitUntil "second activation" (fun () -> secondClicks = 1)
                        Expect.equal finishes 0 "first drag was replaced"
                        Expect.equal firstClicks 0 "first click was replaced"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "queued pointer input targets the displayed layout until the next frame"
                <| fun () ->
                    let device = TestTerminalDevice(30, 8)
                    let mutable expanded = false
                    let selected = Collections.Concurrent.ConcurrentQueue<string>()

                    let view () =
                        Ui.vertical
                            [ Ui.button "Expand" (fun () -> expanded <- true) |> Ui.key "expand"
                              if expanded then
                                  Ui.text "New row"
                              Ui.listBox
                                  { Items = [ "kind"; "model" ]
                                    Selected = 0
                                    OnFocus = ignore
                                    OnActivate = fun index -> selected.Enqueue([ "kind"; "model" ][index]) }
                              |> Ui.key "fields"
                              |> Ui.fixedHeight 2 ]

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "model"
                        // Both clicks refer to the same displayed frame. The first
                        // changes the next layout before the second is dispatched.
                        device.Push "\u001b[<0;1;1M\u001b[<0;1;1m\u001b[B\u001b[<0;3;3M\u001b[<0;3;3m"
                        waitUntil "clicked field" (fun () -> not selected.IsEmpty)

                        Expect.equal
                            (selected.ToArray())
                            [| "model" |]
                            "unpainted inserted row cannot retarget the click"
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "list preparation reconciles owner selection before later reordering"
                <| fun () ->
                    let spec =
                        { Items = [ "A"; "B" ]
                          Selected = 0
                          OnFocus = ignore
                          OnActivate = ignore }

                    let moved, _ = UiViewState.Empty.MoveList("list", spec, 1)
                    let bounds = { X = 0; Y = 0; Width = 20; Height = 3 }
                    let owner = { spec with Selected = 1 }

                    let tree =
                        UiLayout.arrange moved "list" (Ui.listBox owner |> Ui.key "list") bounds bounds

                    let prepared = UiPrepare.update moved tree

                    let reordered =
                        { spec with
                            Items = [ "B"; "A" ]
                            Selected = 0 }

                    Expect.equal (prepared.ListIndex("list", reordered)) 0 "owner moves selection with the same item"
                    Expect.equal (moved.ListIndex("list", spec)) 1 "the prior interaction snapshot is unchanged"

                testCase "layout preparation and repeated drawing leave input snapshots unchanged"
                <| fun () ->
                    let sample = Sample()
                    sample.Editor <- TextEditor "one\ntwo\nthree\nfour\nfive"
                    let initial = UiViewState.Empty

                    let bounds =
                        { X = 0
                          Y = 0
                          Width = 24
                          Height = 10 }

                    let arranged = UiLayout.arrange initial "editor" (view sample ()) bounds bounds
                    Expect.equal initial UiViewState.Empty "arrangement does not write scroll state"
                    let prepared = UiPrepare.update initial arranged

                    let draw () =
                        let buffer = CellBuffer(bounds.Width, bounds.Height)
                        let focus = Collections.Generic.HashSet<Arranged>(HashIdentity.Reference)

                        let cursor =
                            UiDraw.draw Theme.Plain prepared "editor" focus ValueNone Style.Default buffer arranged

                        FrameOutput.render OutputOptions.Conservative ValueNone { Cells = buffer; Cursor = cursor }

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

                testCase "an unwrapped long line clips before a partial wide grapheme and keeps hit testing"
                <| fun () ->
                    let device = TestTerminalDevice(6, 2)
                    let prefix = String('a', 4096)
                    let mutable editor = TextEditor(prefix + "中e\u0301🙂z")

                    let view () =
                        Ui.editor
                            { Editor = editor
                              OnChange = fun next -> editor <- next
                              Prompt = ""
                              PromptStyle = Style.Default
                              Placeholder = ""
                              Wrap = false
                              Multiline = true
                              MaximumRows = 1 }
                        |> Ui.key "editor"
                        |> Ui.fixedHeight 1

                    let app = UiApp(device, view)
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token

                    try
                        waitScreen device "e\u0301🙂z"
                        let row = device.Read(fun screen -> screen.RowText 0)
                        Expect.isTrue (row.StartsWith(" e\u0301🙂z", StringComparison.Ordinal)) "partial 中 is clipped"
                        device.Push "\u001b[<0;1;1M"
                        waitUntil "hit after clipped wide grapheme" (fun () -> editor.Cursor = prefix.Length + 1)
                    finally
                        app.Stop()
                        Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "loop stops"

                testCase "failed restore output still stops the terminal device"
                <| fun () ->
                    let inner = TestTerminalDevice(40, 10)
                    let device = FaultingDevice(inner, failRestoreWrite = true)
                    let app = UiApp(device, view (Sample()))
                    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 5.)
                    let running = app.RunAsync cancellation.Token
                    waitUntil "started" (fun () -> app.Running)
                    app.Stop()
                    Expect.isTrue (running.Wait(TimeSpan.FromSeconds 5.)) "run ends"
                    Expect.isTrue device.Stopped "device is stopped even if output fails"
                    Expect.isFalse app.Running "run state is cleared"

                testCase "failed startup stops the device without entering terminal modes"
                <| fun () ->
                    let inner = TestTerminalDevice(40, 10)
                    let device = FaultingDevice(inner, failStart = true)
                    let app = UiApp(device, view (Sample()))
                    let running = app.RunAsync CancellationToken.None

                    let error =
                        try
                            running.GetAwaiter().GetResult()
                            None
                        with :? IO.IOException as error ->
                            Some error

                    Expect.isSome error "startup failure is reported"
                    Expect.isTrue device.Stopped "partial startup is cleaned up"
                    Expect.equal inner.Output "" "no terminal escapes are written after startup fails"
                    Expect.isFalse app.Running "run state is cleared" ] ]
