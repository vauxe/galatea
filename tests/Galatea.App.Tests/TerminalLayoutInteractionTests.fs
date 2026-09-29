module Galatea.App.TerminalLayoutInteractionTests

open System
open System.IO
open System.Net.Sockets
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private await (work: Task<'a>) = work.GetAwaiter().GetResult()
let private awaitUnit (work: Task) = work.GetAwaiter().GetResult()

let private read (reader: StreamReader) cancellation =
    let line =
        reader.ReadLineAsync(cancellation).GetAwaiter().GetResult()
        |> Option.ofObj
        |> Option.defaultWith (fun () -> failtest "Client connection closed before request.")

    match Protocol.decode 1_048_576 line with
    | Ok request -> request
    | Error problem -> failtestf "Invalid client request: %A" problem

let private send (writer: StreamWriter) notification cancellation =
    writer.WriteLineAsync((Protocol.encode notification).AsMemory(), cancellation).GetAwaiter().GetResult()
    awaitUnit (writer.FlushAsync cancellation)

let private respond (writer: StreamWriter) kind id (value: string) cancellation =
    use document = JsonDocument.Parse value
    send writer (Notification.Query(kind, id, document.RootElement)) cancellation

let private settings =
    """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo"],"reasoning_choices":[],"local":{"saved_enabled":true}}"""

let private next (reader: StreamReader) (writer: StreamWriter) (presentation: TestPresentation) cancellation expected =
    let rec loop () =
        let request = read reader cancellation

        match request with
        | Request.Settings(id, body) when ClientJson.text "operation" body = "get" ->
            respond writer "settings" id settings cancellation
            loop ()
        | Request.Recall(id, _) ->
            respond writer "recall" id """{"entries":[],"cursor":null}""" cancellation
            loop ()
        | Request.Workspace(_, body) when ClientJson.text "operation" body = expected -> request
        | other -> failtestf "Expected workspace %s, got %A. Screen:\n%s" expected other presentation.Screen

    loop ()

let private clickText (presentation: TestPresentation) (label: string) =
    let rows = presentation.Screen.Split('\n')

    match
        rows
        |> Array.tryFindIndex (fun row -> row.Contains(label, StringComparison.Ordinal))
    with
    | None -> failtestf "Cannot click %A. Screen:\n%s" label presentation.Screen
    | Some row ->
        let column = rows[row].IndexOf(label, StringComparison.Ordinal)
        let x = column + 2
        let y = row + 1
        presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

let private waitFor (presentation: TestPresentation) text cancellation =
    await (presentation.WaitFor(text, cancellation))

let private waitAbsent (presentation: TestPresentation) text cancellation =
    await (presentation.WaitForAbsent(text, cancellation))

let private waitSize (presentation: TestPresentation) columns rows (cancellation: CancellationToken) =
    let deadline = DateTime.UtcNow.AddSeconds 3.

    let settled () =
        let lines = presentation.Screen.TrimEnd('\n').Split('\n')

        lines.Length = rows
        && (lines |> Array.forall (fun line -> line.Length = columns))

    while not (settled ()) do
        if DateTime.UtcNow >= deadline then
            failtestf "Expected %dx%d screen. Current screen:\n%s" columns rows presentation.Screen

        cancellation.ThrowIfCancellationRequested()
        Task.Delay(20, cancellation).GetAwaiter().GetResult()

let private rowOf (presentation: TestPresentation) (marker: string) =
    presentation.Screen.Split('\n')
    |> Array.tryFindIndex (fun row -> row.Contains(marker, StringComparison.Ordinal))
    |> Option.defaultWith (fun () -> failtestf "Missing %A. Screen:\n%s" marker presentation.Screen)

let private waitUntil
    (presentation: TestPresentation)
    description
    (check: unit -> bool)
    (cancellation: CancellationToken)
    =
    let deadline = DateTime.UtcNow.AddSeconds 3.

    while not (check ()) do
        if DateTime.UtcNow >= deadline then
            failtestf
                "Expected %s. Focus=%A metric=%A editor=%A. Screen:\n%s"
                description
                presentation.FocusedRegion
                (presentation.FocusedNode |> Option.map _.MetricName)
                presentation.FocusedEditor
                presentation.Screen

        cancellation.ThrowIfCancellationRequested()
        Task.Delay(20, cancellation).GetAwaiter().GetResult()

let private clickControl (presentation: TestPresentation) key (cancellation: CancellationToken) =
    waitUntil presentation (sprintf "control %s" key) (fun () -> presentation.Bounds key |> Option.isSome) cancellation

    let bounds =
        presentation.Bounds key
        |> Option.defaultWith (fun () ->
            failtestf "Control %s disappeared before click. Screen:\n%s" key presentation.Screen)

    let x = bounds.X + 1
    let y = bounds.Y + 1
    presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

let tests =
    testList
        "terminal layout interaction"
        [ testList
              "unit"
              [ testCase "wide split caps the conversation at 84 columns"
                <| fun _ ->
                    let layout = TerminalLayout.calculate 300 40 1 false false false false

                    match layout.reader with
                    | ReaderLayout.Beside columns -> Expect.equal columns 84 "reader receives surplus width"
                    | other -> failtestf "Expected side-by-side reader, got %A" other ]
          testList
              "integration"
              [ testCase "Workspace reader, picker, and draft survive layout changes"
                <| fun _ ->
                    if not (OperatingSystem.IsWindows()) then
                        let socketPath =
                            Path.Combine(
                                Path.GetTempPath(),
                                "galatea-layout-" + Guid.NewGuid().ToString("N") + ".socket"
                            )

                        let workdir = Path.GetTempPath()
                        let file = Path.Combine(workdir, "layout-note.fs")

                        use listener =
                            new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                        listener.Bind(UnixDomainSocketEndPoint socketPath)
                        listener.Listen 1
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                        try
                            let connecting =
                                Connection.Connect(
                                    socketPath,
                                    workdir,
                                    (fun () -> failtest "Unexpected host launch."),
                                    cancellation.Token
                                )

                            use peer = listener.Accept()
                            use stream = new NetworkStream(peer, false)
                            use reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true)
                            use writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true)
                            writer.AutoFlush <- true

                            let initialize = read reader cancellation.Token
                            respond writer "ready" (Request.id initialize) "{}" cancellation.Token

                            let presentation = TestPresentation(width = 120, height = 40)


                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attach
                                    (fun _ -> Ok())
                                    workdir
                                    "main"
                                    (await connecting)
                                    cancellation.Token

                            let expectComposerAtBottom columns rows =
                                waitUntil
                                    presentation
                                    (sprintf "%d-column padded composer above status" columns)
                                    (fun () ->
                                        let lines = presentation.Screen.TrimEnd('\n').Split('\n')
                                        let statusY = presentation.Bounds "status" |> Option.map _.Y
                                        let composerY = lines |> Array.tryFindIndex (fun line -> line.StartsWith("> "))

                                        lines.Length = rows
                                        && (lines |> Array.forall (fun line -> line.Length = columns))
                                        && String.IsNullOrWhiteSpace lines[rows - 1]
                                        && (presentation.Bounds "footer.padding"
                                            |> Option.exists (fun bounds -> bounds.Y = rows - 1))
                                        && (composerY
                                            |> Option.exists (fun y ->
                                                y > 0
                                                && y + 1 < rows
                                                && (rows < 12 || lines[y - 1] = String.replicate columns "─")
                                                && (rows < 12 || lines[y + 1] = String.replicate columns "─")))
                                        && not (lines |> hasComposerBorder)
                                        && (statusY
                                            |> Option.exists (fun y ->
                                                lines[y].Contains(workdir) && not (lines[y].Contains("Idle")))))
                                    cancellation.Token

                            let clickStatus () =
                                let bounds = presentation.Bounds "status" |> Option.get
                                let x = bounds.X + 2
                                let y = bounds.Y + 1
                                presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

                            let openCompletion () =
                                presentation.TabToMetric("composer", cancellation.Token)
                                presentation.Push("\u001b[H")
                                presentation.WaitForEditorCursor(0, cancellation.Token)
                                presentation.Push("/")
                                waitFor presentation "Tab complete" cancellation.Token

                                Expect.equal
                                    presentation.FocusedRegion
                                    (Some "composer")
                                    "editor owns command completion"

                            let dismissCompletion () =
                                presentation.Push("\u001b")
                                waitAbsent presentation "Tab complete" cancellation.Token

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("/draft survives", 1))
                                    "Escape preserves the slash and draft"

                                presentation.Push("\u007f")

                                waitUntil
                                    presentation
                                    "test slash removed explicitly after dismissal"
                                    (fun () -> presentation.FocusedEditor = Some("draft survives", 0))
                                    cancellation.Token

                            let openWorkspace () =
                                openCompletion ()
                                presentation.Push("Workspace")
                                // The unfiltered list also contains Workspace; wait for the
                                // edited query to render before clicking its new row.
                                waitFor presentation "/Workspacedraft survives" cancellation.Token
                                waitFor presentation "/workspace —" cancellation.Token
                                clickText presentation "/workspace —"

                            waitFor presentation "Describe what you want to do." cancellation.Token
                            expectComposerAtBottom 120 40
                            presentation.Push("draft survives")
                            waitFor presentation "draft survives" cancellation.Token
                            openWorkspace ()

                            let listing = next reader writer presentation cancellation.Token "list"

                            let listedFiles =
                                [| for index in 1..15 do
                                       let name = sprintf "layout-item-%02d.fs" index

                                       yield
                                           {| path = Path.Combine(workdir, name)
                                              name = name
                                              directory = false |}

                                   yield
                                       {| path = file
                                          name = "layout-note.fs"
                                          directory = false |} |]

                            let listBody =
                                JsonSerializer.Serialize
                                    {| path = workdir
                                       items = listedFiles
                                       cursor = "" |}

                            respond writer "workspace" (Request.id listing) listBody cancellation.Token
                            waitFor presentation "layout-note.fs" cancellation.Token
                            waitFor presentation "Options" cancellation.Token

                            let expectFullBrowser columns rows =
                                waitSize presentation columns rows cancellation.Token

                                waitUntil
                                    presentation
                                    (sprintf "Files fills %dx%d terminal and hides the composer" columns rows)
                                    (fun () ->
                                        let lines = presentation.Screen.TrimEnd('\n').Split('\n')

                                        lines.Length = rows
                                        && lines[0].Length = columns
                                        && lines[0].StartsWith('╭')
                                        && lines[0].EndsWith('╮')
                                        && lines[rows - 1].StartsWith('╰')
                                        && lines[rows - 1].EndsWith('╯')
                                        && not (presentation.Screen.Split('\n') |> hasComposerBorder))
                                    cancellation.Token

                            expectFullBrowser 120 40
                            waitFor presentation "layout-item-15.fs" cancellation.Token
                            presentation.Resize(80, 24)
                            expectFullBrowser 80 24
                            presentation.Resize(40, 12)
                            expectFullBrowser 40 12
                            presentation.TabToMetric("files:list", cancellation.Token)

                            for _ in 1..15 do
                                presentation.Push("\u001b[B")
                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            waitFor presentation "layout-note.fs" cancellation.Token
                            presentation.Resize(120, 40)
                            expectFullBrowser 120 40

                            Expect.isFalse
                                (presentation.ScreenContains "Use directory")
                                "Files starts with a compact toolbar"

                            Expect.isFalse
                                (presentation.ScreenContains "Show ignored")
                                "ignored-file option starts hidden"

                            Expect.isFalse
                                (presentation.ScreenContains "Create directory")
                                "creation option starts hidden"

                            Expect.isFalse (presentation.ScreenContains "Diff:") "Files has no Git comparison control"

                            let waitForDraftAfterBrowser () =
                                waitUntil
                                    presentation
                                    "Ctrl+C closes Files and restores the exact draft"
                                    (fun () ->
                                        presentation.FocusedRegion = Some "composer"
                                        && presentation.FocusedEditor = Some("draft survives", 0)
                                        && (presentation.Screen.Split('\n')
                                            |> Array.exists (fun row -> row.StartsWith("> "))))
                                    cancellation.Token

                            let reopenFiles () =
                                openWorkspace ()
                                let request = next reader writer presentation cancellation.Token "list"
                                respond writer "workspace" (Request.id request) listBody cancellation.Token
                                waitFor presentation "Options" cancellation.Token
                                expectFullBrowser 120 40

                            // The scrolled list, toolbar button, and edited field all use
                            // Ctrl+C to dismiss without changing the message draft.
                            presentation.Push("\u0003")
                            waitForDraftAfterBrowser ()
                            reopenFiles ()
                            presentation.TabToMetric("files:button:Options", cancellation.Token)
                            presentation.Push("\u0003")
                            waitForDraftAfterBrowser ()
                            reopenFiles ()

                            presentation.TabToMetric("files:entry:Path or name", cancellation.Token)
                            presentation.Push("\u001b[F")
                            Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u007f")
                            Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("other")

                            waitUntil
                                presentation
                                "edited Path or name field"
                                (fun () -> presentation.FocusedEditor |> Option.map fst = Some "other")
                                cancellation.Token

                            presentation.Push("\u0003")
                            waitForDraftAfterBrowser ()
                            reopenFiles ()
                            presentation.TabToMetric("files:entry:Path or name", cancellation.Token)

                            waitUntil
                                presentation
                                "dismissing Files retains its edited path field"
                                (fun () -> presentation.FocusedEditor |> Option.map fst = Some "other")
                                cancellation.Token

                            presentation.Push("\r")

                            let searched = next reader writer presentation cancellation.Token "search"

                            match searched with
                            | Request.Workspace(_, body) ->
                                Expect.equal (ClientJson.text "query" body) "other" "Enter searches Path or name"
                            | _ -> failtest "Expected a workspace search."

                            let searchBody =
                                JsonSerializer.Serialize
                                    {| hits =
                                        [| {| path = Path.Combine(workdir, "search-hit.fs")
                                              preview = "search-only-marker" |} |]
                                       continuation = "" |}

                            respond writer "workspace" (Request.id searched) searchBody cancellation.Token
                            waitFor presentation "search-only-marker" cancellation.Token

                            Expect.isFalse
                                (presentation.ScreenContains "layout-note.fs")
                                "search results replace the cached file tree"

                            presentation.TabToMetric("files:button:Files", cancellation.Token)
                            presentation.Push("\r")
                            let restoredTree = next reader writer presentation cancellation.Token "list"
                            respond writer "workspace" (Request.id restoredTree) listBody cancellation.Token
                            waitFor presentation "layout-note.fs" cancellation.Token

                            Expect.isFalse
                                (presentation.ScreenContains "search-only-marker")
                                "returning to Files replaces search results"

                            clickText presentation "layout-note.fs"

                            let preview = next reader writer presentation cancellation.Token "preview"

                            let previewBody =
                                JsonSerializer.Serialize
                                    {| path = file
                                       text = "module LayoutMarker"
                                       media_type = "text/plain"
                                       source_version = "version-1"
                                       range_start = 0
                                       range_end = 19
                                       file_byte_length = 19
                                       line_start = 1 |}

                            respond writer "workspace" (Request.id preview) previewBody cancellation.Token
                            waitFor presentation "LayoutMarker" cancellation.Token

                            Expect.isTrue
                                (presentation.ScreenContains "draft survives")
                                "composer draft remains on the wide reader view"

                            let wideMarkerRow = rowOf presentation "LayoutMarker"

                            openCompletion ()
                            dismissCompletion ()

                            Expect.isTrue
                                (presentation.ScreenContains "LayoutMarker")
                                "dismissing the action picker keeps the reader"

                            openCompletion ()
                            // The status row is read-only even while suggestions are open.
                            clickStatus ()

                            Expect.isTrue
                                (presentation.ScreenContains "LayoutMarker")
                                "status click leaves the reader visible"

                            if presentation.ScreenContains "Tab complete" then
                                presentation.Push("\u001b")

                            waitAbsent presentation "Tab complete" cancellation.Token
                            presentation.TabToMetric("composer", cancellation.Token)

                            waitUntil
                                presentation
                                "outside click keeps the typed slash and draft"
                                (fun () -> presentation.FocusedEditor = Some("/draft survives", 1))
                                cancellation.Token

                            presentation.Push("\u007f")

                            waitUntil
                                presentation
                                "test slash removed after outside click"
                                (fun () -> presentation.FocusedEditor = Some("draft survives", 0))
                                cancellation.Token

                            clickStatus ()

                            Expect.isTrue
                                (presentation.ScreenContains "LayoutMarker")
                                "status clicks neither run commands nor reopen completion"

                            for columns, rows in [ 60, 40; 80, 24; 160, 16; 40, 12; 120, 40 ] do
                                presentation.Resize(columns, rows)
                                waitSize presentation columns rows cancellation.Token
                                waitFor presentation "draft survives" cancellation.Token

                                if columns = 60 then
                                    waitUntil
                                        presentation
                                        "stacked reader below the conversation"
                                        (fun () ->
                                            presentation.ScreenContains "LayoutMarker"
                                            && rowOf presentation "LayoutMarker" > wideMarkerRow + 4)
                                        cancellation.Token

                                if columns = 80 || columns = 160 || columns = 40 then
                                    waitFor presentation "LayoutMarker" cancellation.Token

                                if columns = 160 then
                                    expectComposerAtBottom columns rows

                            presentation.Resize(18, 4)
                            waitSize presentation 18 4 cancellation.Token
                            waitFor presentation "Resize terminal" cancellation.Token
                            presentation.Resize(120, 40)
                            waitSize presentation 120 40 cancellation.Token
                            waitFor presentation "draft survives" cancellation.Token
                            waitFor presentation "LayoutMarker" cancellation.Token
                            presentation.Push("\u001b")

                            waitUntil
                                presentation
                                "reader to close on Escape"
                                (fun () -> not (presentation.ScreenContains "LayoutMarker"))
                                cancellation.Token

                            openWorkspace ()
                            waitFor presentation "LayoutMarker" cancellation.Token

                            use idle = new CancellationTokenSource(TimeSpan.FromMilliseconds 200.)

                            try
                                let unexpected = read reader idle.Token
                                failtestf "Reading a file unexpectedly sent %A" unexpected
                            with :? OperationCanceledException ->
                                ()

                            clickText presentation "Actions"
                            waitFor presentation "Add to message" cancellation.Token
                            clickText presentation "Add to message"
                            let capture = next reader writer presentation cancellation.Token "capture"

                            let captureBody =
                                JsonSerializer.Serialize
                                    {| token = "layout-ref"
                                       path = file
                                       preview = "CapturedMarker"
                                       media_type = "text/plain"
                                       byte_length = 14 |}

                            respond writer "workspace" (Request.id capture) captureBody cancellation.Token
                            waitFor presentation "References (1)" cancellation.Token
                            presentation.Push("\u001b")
                            waitAbsent presentation "Add to message" cancellation.Token

                            Expect.isTrue
                                (presentation.ScreenContains "draft survives")
                                "explicit capture keeps draft text"

                            clickText presentation "References (1)"
                            waitFor presentation "retained reference(s)" cancellation.Token
                            clickText presentation "14 bytes"
                            waitFor presentation "CapturedMarker" cancellation.Token
                            await (presentation.WaitForFocusedRegion("reader", cancellation.Token))

                            Expect.isTrue
                                (presentation.ScreenContains "captured snapshot")
                                "retained content is distinguished from a current file"

                            presentation.Push("\u001b")
                            waitAbsent presentation "CapturedMarker" cancellation.Token

                            openCompletion ()
                            presentation.Push("Settings")
                            waitFor presentation "/settings —" cancellation.Token
                            clickText presentation "/settings —"

                            match read reader cancellation.Token with
                            | Request.Settings(id, body) when ClientJson.text "operation" body = "get" ->
                                respond writer "settings" id settings cancellation.Token
                            | request -> failtestf "Expected Settings get, got %A" request

                            waitFor presentation "Interface" cancellation.Token
                            clickControl presentation "settings:button:Interface" cancellation.Token
                            waitFor presentation "Preview — unapplied preferences" cancellation.Token
                            waitFor presentation "Symbols: Unicode" cancellation.Token
                            clickControl presentation "preferences:button:Symbols: Unicode" cancellation.Token
                            waitFor presentation "Symbols: Simple" cancellation.Token
                            waitFor presentation "> Running" cancellation.Token

                            clickControl presentation "preferences:button:Discard changes" cancellation.Token
                            waitFor presentation "Symbols: Unicode" cancellation.Token
                            waitFor presentation "› Running" cancellation.Token
                            clickControl presentation "preferences:button:Symbols: Unicode" cancellation.Token
                            waitFor presentation "Symbols: Simple" cancellation.Token
                            clickControl presentation "preferences:button:Apply preferences" cancellation.Token
                            waitFor presentation "Symbols: Simple" cancellation.Token

                            presentation.Push("\u0003")

                            waitUntil
                                presentation
                                "Ctrl+C returns from Interface to Settings"
                                (fun () ->
                                    presentation.Bounds "preferences:button:Back" |> Option.isNone
                                    && (presentation.Bounds "settings:button:Interface" |> Option.isSome))
                                cancellation.Token

                            presentation.Push("\u0003")

                            waitUntil
                                presentation
                                "Ctrl+C returns from Settings to conversation"
                                (fun () ->
                                    presentation.Bounds "settings:button:Back" |> Option.isNone
                                    && presentation.FocusedRegion = Some "composer")
                                cancellation.Token

                            waitFor presentation "draft survives" cancellation.Token
                            openCompletion ()
                            presentation.Push("Settings")
                            waitFor presentation "/settings —" cancellation.Token
                            clickText presentation "/settings —"

                            match read reader cancellation.Token with
                            | Request.Settings(id, body) when ClientJson.text "operation" body = "get" ->
                                respond writer "settings" id settings cancellation.Token
                            | request -> failtestf "Expected Settings get after Ctrl+C, got %A" request

                            waitUntil
                                presentation
                                "reopened Settings is ready"
                                (fun () ->
                                    presentation.Bounds "settings:button:Interface" |> Option.isSome
                                    && presentation.FocusedRegion = Some "settings")
                                cancellation.Token

                            clickControl presentation "settings:button:Interface" cancellation.Token
                            waitFor presentation "Symbols: Simple" cancellation.Token

                            use noSave = new CancellationTokenSource(TimeSpan.FromMilliseconds 200.)

                            try
                                let unexpected = read reader noSave.Token
                                failtestf "Interface preferences unexpectedly sent %A" unexpected
                            with :? OperationCanceledException ->
                                ()

                            cancellation.Cancel()

                            try
                                awaitUnit running
                            with :? OperationCanceledException ->
                                ()
                        finally
                            cancellation.Cancel()

                            if File.Exists socketPath then
                                File.Delete socketPath ] ]
