module Galatea.App.TerminalLayoutInteractionTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private await (work: Task<'a>) = task { return! work }

let private awaitUnit (work: Task) = task { return! work }

let private read (reader: ClientConnectionFixture) cancellation =
    task { return! reader.ReadRequest(cancellation) }

let private send (writer: ClientConnectionFixture) notification cancellation =
    task { return! writer.Notify(notification, cancellation) }

let private respond (writer: ClientConnectionFixture) kind id (value: string) cancellation =
    task {
        use document = JsonDocument.Parse value

        return!
            send
                writer
                ((if kind = "settings" && not (document.RootElement.TryGetProperty("entries") |> fst) then
                      Notification.Settings(id, SettingsFixtures.snapshot document.RootElement)
                  elif kind = "workspace" then
                      WorkspaceResponseFixtures.forRequest id None document.RootElement
                  else
                      (if kind = "history" then
                           HistoryResponseFixtures.notification (id, document.RootElement)
                       else
                           QueryResponseFixtures.notification (kind, id, document.RootElement))))
                cancellation

    }

let private settings =
    SettingsFixtures.json
        """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo"],"reasoning_choices":[],"local":{"saved_enabled":true}}"""

let private next
    (reader: ClientConnectionFixture)
    (writer: ClientConnectionFixture)
    (presentation: TestPresentation)
    cancellation
    expected
    =
    task {
        let rec loop () =
            task {
                let! request = read reader cancellation

                match request with
                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                    do! respond writer "settings" id settings cancellation
                    return! loop ()
                | HistoryRequest(id, _) ->
                    do! respond writer "history" id """{"entries":[]}""" cancellation
                    return! loop ()
                | WorkspaceRequest(_, body) when ClientJson.text "operation" body = expected -> return request
                | other ->
                    return failtestf "Expected workspace %s, got %A. Screen:\n%s" expected other presentation.Screen
            }

        return! loop ()
    }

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
    task { return! await (presentation.WaitFor(text, cancellation)) }

let private waitAbsent (presentation: TestPresentation) text cancellation =
    task { return! await (presentation.WaitForAbsent(text, cancellation)) }

let private waitSize (presentation: TestPresentation) columns rows (cancellation: CancellationToken) =
    task {
        let deadline = DateTime.UtcNow.AddSeconds 3.

        let settled () =
            let lines = presentation.Screen.TrimEnd('\n').Split('\n')

            lines.Length = rows
            && (lines |> Array.forall (fun line -> line.Length = columns))

        while not (settled ()) do
            if DateTime.UtcNow >= deadline then
                failtestf "Expected %dx%d screen. Current screen:\n%s" columns rows presentation.Screen

            cancellation.ThrowIfCancellationRequested()
            do! Task.Delay(20, cancellation)

        return ()
    }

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
    task {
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
            do! Task.Delay(20, cancellation)

        return ()
    }

let private clickControl (presentation: TestPresentation) key (cancellation: CancellationToken) =
    task {
        do!
            waitUntil
                presentation
                (sprintf "control %s" key)
                (fun () -> presentation.Bounds key |> Option.isSome)
                cancellation


        let bounds =
            presentation.Bounds key
            |> Option.defaultWith (fun () ->
                failtestf "Control %s disappeared before click. Screen:\n%s" key presentation.Screen)

        let x = bounds.X + 1
        let y = bounds.Y + 1
        return presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
    }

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
              [ testCaseTask "Shell buttons advertise their activation without running the draft"
                <| fun () ->
                    task {
                        use peer = new ClientConnectionFixture()
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        let presentation = TestPresentation(width = 40, height = 12)

                        let running =
                            TerminalClient.runWith
                                presentation.Device
                                presentation.Attach
                                (fun _ -> Ok())
                                (Path.GetTempPath())
                                "main"
                                peer.Connection
                                cancellation.Token

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitFor presentation "Message Galatea" cancellation.Token
                                        presentation.Push "!printf hello"
                                        do! waitFor presentation "Enter Run" cancellation.Token

                                        do! presentation.TabToMetric("composer.sharing", cancellation.Token)

                                        do! waitFor presentation "Enter Keep local" cancellation.Token

                                        Expect.isFalse
                                            (presentation.ScreenContains "Enter Run")
                                            "activation hint follows the button"

                                        presentation.Push "\r"

                                        do! waitFor presentation "Enter Share with agent" cancellation.Token

                                        do! presentation.TabToMetric("composer", cancellation.Token)

                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("printf hello", 12))
                                            "activation leaves command unsent"

                                        do! presentation.TabToMetric("conversation", cancellation.Token)
                                        presentation.Push "\u001b"

                                        return!
                                            waitUntil
                                                presentation
                                                "Escape returns to input"
                                                (fun () -> presentation.FocusedRegion = Some "composer")
                                                cancellation.Token

                                    })
                                (fun () ->
                                    task {
                                        cancellation.Cancel()

                                        try
                                            return! awaitUnit running
                                        with :? OperationCanceledException ->
                                            return ()
                                    }))
                    }
                testCaseTask "composer footer follows focus and survives compact resize"
                <| fun () ->
                    task {
                        use peer = new ClientConnectionFixture()
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)
                        let presentation = TestPresentation(width = 40, height = 12)

                        let running =
                            TerminalClient.runWith
                                presentation.Device
                                presentation.Attach
                                (fun _ -> Ok())
                                (Path.GetTempPath())
                                "main"
                                peer.Connection
                                cancellation.Token

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitFor presentation "Message Galatea" cancellation.Token
                                        presentation.Push(String.replicate 37 "x")
                                        do! waitFor presentation "Enter Send" cancellation.Token

                                        do!
                                            waitUntil
                                                presentation
                                                "one text row and visible cursor"
                                                (fun () ->
                                                    presentation.Bounds "composer"
                                                    |> Option.exists (fun bounds -> bounds.Height = 1)
                                                    && presentation.TerminalCursor.IsSome)
                                                cancellation.Token

                                        presentation.Push "x"

                                        do!
                                            waitUntil
                                                presentation
                                                "wrapped insertion point"
                                                (fun () ->
                                                    presentation.Bounds "composer"
                                                    |> Option.exists (fun bounds -> bounds.Height = 2))
                                                cancellation.Token

                                        presentation.Push "\u0001/help"
                                        do! waitFor presentation "/help —" cancellation.Token
                                        presentation.Push "\r"

                                        do!
                                            waitUntil
                                                presentation
                                                "Help focus"
                                                (fun () -> presentation.FocusedRegion = Some "panel")
                                                cancellation.Token

                                        do! presentation.TabToMetric("composer", cancellation.Token)
                                        do! waitFor presentation "Enter Send" cancellation.Token

                                        Expect.isFalse
                                            (presentation.ScreenContains "Enter choose")
                                            "the composer owns Enter over Help"

                                        presentation.Push "\u001b"

                                        do!
                                            waitUntil
                                                presentation
                                                "Help dismissed"
                                                (fun () ->
                                                    presentation.FocusedRegion = Some "composer"
                                                    && presentation.Bounds "panel:scroll" |> Option.isNone)
                                                cancellation.Token

                                        do! presentation.TabToMetric("conversation", cancellation.Token)
                                        presentation.Push "\u001b"

                                        do!
                                            waitUntil
                                                presentation
                                                "reading Escape restores composer"
                                                (fun () -> presentation.FocusedRegion = Some "composer")
                                                cancellation.Token


                                        for columns, rows in [ 40, 8; 80, 24; 40, 12 ] do
                                            presentation.Resize(columns, rows)

                                            do!
                                                waitUntil
                                                    presentation
                                                    "composer and context remain visible"
                                                    (fun () ->
                                                        presentation.Bounds "composer"
                                                        |> Option.exists (fun bounds ->
                                                            bounds.Height >= 1 && bounds.Bottom <= rows)
                                                        && presentation.Bounds "status"
                                                           |> Option.exists (fun bounds -> bounds.Bottom <= rows)
                                                        && presentation.TerminalCursor.IsSome)
                                                    cancellation.Token


                                            Expect.equal
                                                (presentation.FocusedEditor |> Option.map fst)
                                                (Some(String.replicate 38 "x"))
                                                "navigation and resizing preserve the unsent draft"

                                        return ()
                                    })
                                (fun () ->
                                    task {
                                        cancellation.Cancel()

                                        try
                                            return! awaitUnit running
                                        with :? OperationCanceledException ->
                                            return ()
                                    }))
                    }
                testCaseTask "Workspace reader, picker, and draft survive layout changes"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsWindows()) then
                            let workdir = Path.GetTempPath()
                            let file = Path.Combine(workdir, "layout-note.fs")
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                            try
                                let reader = peer
                                let writer = peer
                                let presentation = TestPresentation(width = 120, height = 40)

                                let running =
                                    TerminalClient.runWith
                                        presentation.Device
                                        presentation.Attach
                                        (fun _ -> Ok())
                                        workdir
                                        "main"
                                        peer.Connection
                                        cancellation.Token

                                let expectComposerAtBottom columns rows =
                                    task {
                                        return!
                                            waitUntil
                                                presentation
                                                (sprintf "%d-column padded composer above status" columns)
                                                (fun () ->
                                                    let lines = presentation.Screen.TrimEnd('\n').Split('\n')
                                                    let statusY = presentation.Bounds "status" |> Option.map _.Y

                                                    let composerY =
                                                        lines |> Array.tryFindIndex (fun line -> line.StartsWith("> "))

                                                    lines.Length = rows
                                                    && (lines |> Array.forall (fun line -> line.Length = columns))
                                                    && String.IsNullOrWhiteSpace lines[rows - 1]
                                                    && (presentation.Bounds "footer.padding"
                                                        |> Option.exists (fun bounds -> bounds.Y = rows - 1))
                                                    && (composerY
                                                        |> Option.exists (fun y ->
                                                            y > 0
                                                            && y + 1 < rows
                                                            && (rows < 12
                                                                || lines[y - 1] = String.replicate columns "─")
                                                            && (rows < 12
                                                                || lines[y + 1] = String.replicate columns "─")))
                                                    && not (lines |> hasComposerBorder)
                                                    && (statusY
                                                        |> Option.exists (fun y ->
                                                            lines[y].Contains(workdir)
                                                            && not (lines[y].Contains("Idle")))))
                                                cancellation.Token

                                    }

                                let clickStatus () =
                                    let bounds = presentation.Bounds "status" |> Option.get
                                    let x = bounds.X + 2
                                    let y = bounds.Y + 1
                                    presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

                                let openCompletion () =
                                    task {
                                        do! presentation.TabToMetric("composer", cancellation.Token)
                                        presentation.Push("\u001b[H")
                                        do! presentation.WaitForEditorCursor(0, cancellation.Token)
                                        presentation.Push("/")
                                        do! waitFor presentation "Tab complete" cancellation.Token

                                        return
                                            Expect.equal
                                                presentation.FocusedRegion
                                                (Some "composer")
                                                "editor owns command completion"
                                    }

                                let dismissCompletion () =
                                    task {
                                        presentation.Push("\u001b")
                                        do! waitAbsent presentation "Tab complete" cancellation.Token

                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("/draft survives", 1))
                                            "Escape preserves the slash and draft"

                                        presentation.Push("\u007f")

                                        return!
                                            waitUntil
                                                presentation
                                                "test slash removed explicitly after dismissal"
                                                (fun () -> presentation.FocusedEditor = Some("draft survives", 0))
                                                cancellation.Token

                                    }

                                let awaitSettings () =
                                    task {
                                        do! waitFor presentation "Interface" cancellation.Token
                                        return! waitAbsent presentation "Loading" cancellation.Token
                                    }

                                let openWorkspace () =
                                    task {
                                        do! openCompletion ()
                                        presentation.Push("Workspace")

                                        do! waitFor presentation "/Workspacedraft survives" cancellation.Token

                                        do! waitFor presentation "/workspace —" cancellation.Token
                                        return clickText presentation "/workspace —"
                                    }

                                do! waitFor presentation "Message Galatea" cancellation.Token
                                do! expectComposerAtBottom 120 40
                                presentation.Push("draft survives")
                                do! waitFor presentation "draft survives" cancellation.Token
                                do! openWorkspace ()
                                let! listing = next reader writer presentation cancellation.Token "list"

                                let listedFiles =
                                    [| for index in 1..15 do
                                           let name = sprintf "layout-item-%02d.fs" index

                                           yield
                                               {| path = Path.Combine(workdir, name)
                                                  name = name
                                                  directory = false
                                                  link = false
                                                  git = (None: obj option) |}

                                       yield
                                           {| path = file
                                              name = "layout-note.fs"
                                              directory = false
                                              link = false
                                              git = (None: obj option) |} |]

                                let listBody =
                                    HostJson.serialize
                                        {| path = workdir
                                           complete = true
                                           repository = (None: string option)
                                           items = listedFiles
                                           cursor = "" |}

                                do! respond writer "workspace" (Request.id listing) listBody cancellation.Token

                                do! waitFor presentation "layout-note.fs" cancellation.Token
                                do! waitFor presentation "Options" cancellation.Token

                                let expectFullBrowser columns rows =
                                    task {
                                        do! waitSize presentation columns rows cancellation.Token

                                        return!
                                            waitUntil
                                                presentation
                                                (sprintf
                                                    "Files fills %dx%d terminal and hides the composer"
                                                    columns
                                                    rows)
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

                                    }

                                do! expectFullBrowser 120 40
                                do! waitFor presentation "layout-item-15.fs" cancellation.Token
                                presentation.Resize(80, 24)
                                do! expectFullBrowser 80 24
                                presentation.Resize(40, 12)
                                do! expectFullBrowser 40 12
                                do! presentation.TabToMetric("files:list", cancellation.Token)

                                for _ in 1..15 do
                                    presentation.Push("\u001b[B")
                                    do! Task.Delay(20, cancellation.Token)

                                do! waitFor presentation "layout-note.fs" cancellation.Token
                                presentation.Resize(120, 40)
                                do! expectFullBrowser 120 40

                                Expect.isFalse
                                    (presentation.ScreenContains "Use directory")
                                    "Files starts with a compact toolbar"

                                Expect.isFalse
                                    (presentation.ScreenContains "Show ignored")
                                    "ignored-file option starts hidden"

                                Expect.isFalse
                                    (presentation.ScreenContains "Create directory")
                                    "creation option starts hidden"

                                Expect.isFalse
                                    (presentation.ScreenContains "Diff:")
                                    "Files has no Git comparison control"

                                let waitForDraftAfterBrowser () =
                                    task {
                                        return!
                                            waitUntil
                                                presentation
                                                "Ctrl+C closes Files and restores the exact draft"
                                                (fun () ->
                                                    presentation.FocusedRegion = Some "composer"
                                                    && presentation.FocusedEditor = Some("draft survives", 0)
                                                    && (presentation.Screen.Split('\n')
                                                        |> Array.exists (fun row -> row.StartsWith("> "))))
                                                cancellation.Token

                                    }

                                let reopenFiles () =
                                    task {
                                        do! openWorkspace ()
                                        let! request = next reader writer presentation cancellation.Token "list"

                                        do! respond writer "workspace" (Request.id request) listBody cancellation.Token

                                        do! waitFor presentation "Options" cancellation.Token
                                        return! expectFullBrowser 120 40
                                    }

                                presentation.Push("\u0003")
                                do! waitForDraftAfterBrowser ()
                                do! reopenFiles ()
                                do! presentation.TabToMetric("files:button:Options", cancellation.Token)
                                presentation.Push("\u0003")
                                do! waitForDraftAfterBrowser ()
                                do! reopenFiles ()

                                do! presentation.TabToMetric("files:entry:Path or name", cancellation.Token)

                                presentation.Push("\u001b[F")
                                do! Task.Delay(30, cancellation.Token)
                                presentation.Push("\u007f")
                                do! Task.Delay(30, cancellation.Token)
                                presentation.Push("other")

                                do!
                                    waitUntil
                                        presentation
                                        "edited Path or name field"
                                        (fun () -> presentation.FocusedEditor |> Option.map fst = Some "other")
                                        cancellation.Token

                                presentation.Push("\u0003")
                                do! waitForDraftAfterBrowser ()
                                do! reopenFiles ()

                                do! presentation.TabToMetric("files:entry:Path or name", cancellation.Token)


                                do!
                                    waitUntil
                                        presentation
                                        "dismissing Files retains its edited path field"
                                        (fun () -> presentation.FocusedEditor |> Option.map fst = Some "other")
                                        cancellation.Token

                                presentation.Push("\r")
                                let! searched = next reader writer presentation cancellation.Token "search"

                                match searched with
                                | WorkspaceRequest(_, body) ->
                                    Expect.equal (ClientJson.text "query" body) "other" "Enter searches Path or name"
                                | _ -> failtest "Expected a workspace search."

                                let searchBody =
                                    HostJson.serialize
                                        {| complete = true
                                           skipped_excluded = 0
                                           skipped_links = 0
                                           skipped_binary = 0
                                           skipped_oversized = 0
                                           hits =
                                            [| {| path = Path.Combine(workdir, "search-hit.fs")
                                                  preview = "search-only-marker"
                                                  kind = "File"
                                                  line = (None: int option)
                                                  column = (None: int option)
                                                  preview_truncated = false |} |]
                                           continuation = "" |}

                                do! respond writer "workspace" (Request.id searched) searchBody cancellation.Token

                                do! waitFor presentation "search-only-marker" cancellation.Token

                                Expect.isFalse
                                    (presentation.ScreenContains "layout-note.fs")
                                    "search results replace the cached file tree"

                                do! presentation.TabToMetric("files:button:Files", cancellation.Token)
                                presentation.Push("\r")
                                let! restoredTree = next reader writer presentation cancellation.Token "list"

                                do! respond writer "workspace" (Request.id restoredTree) listBody cancellation.Token

                                do! waitFor presentation "layout-note.fs" cancellation.Token

                                Expect.isFalse
                                    (presentation.ScreenContains "search-only-marker")
                                    "returning to Files replaces search results"

                                clickText presentation "layout-note.fs"
                                let! preview = next reader writer presentation cancellation.Token "preview"

                                let previewBody =
                                    HostJson.serialize
                                        {| path = file
                                           text = "module LayoutMarker"
                                           media_type = "text/plain"
                                           source_version = WorkspaceResponseFixtures.digest "module LayoutMarker"
                                           range_start = 0
                                           range_end = 19
                                           file_byte_length = 19
                                           complete = true
                                           line_start = (None: int option) |}

                                do! respond writer "workspace" (Request.id preview) previewBody cancellation.Token

                                do! waitFor presentation "LayoutMarker" cancellation.Token

                                Expect.isTrue
                                    (presentation.ScreenContains "draft survives")
                                    "composer draft remains on the wide reader view"

                                let wideMarkerRow = rowOf presentation "LayoutMarker"
                                do! openCompletion ()
                                do! dismissCompletion ()

                                Expect.isTrue
                                    (presentation.ScreenContains "LayoutMarker")
                                    "dismissing the action picker keeps the reader"

                                do! openCompletion ()
                                clickStatus ()

                                Expect.isTrue
                                    (presentation.ScreenContains "LayoutMarker")
                                    "status click leaves the reader visible"

                                if presentation.ScreenContains "Tab complete" then
                                    presentation.Push("\u001b")

                                do! waitAbsent presentation "Tab complete" cancellation.Token
                                do! presentation.TabToMetric("composer", cancellation.Token)

                                do!
                                    waitUntil
                                        presentation
                                        "outside click keeps the typed slash and draft"
                                        (fun () -> presentation.FocusedEditor = Some("/draft survives", 1))
                                        cancellation.Token

                                presentation.Push("\u007f")

                                do!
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
                                    do! waitSize presentation columns rows cancellation.Token
                                    do! waitFor presentation "draft survives" cancellation.Token

                                    if columns = 60 then
                                        do!
                                            waitUntil
                                                presentation
                                                "stacked reader below the conversation"
                                                (fun () ->
                                                    presentation.ScreenContains "LayoutMarker"
                                                    && rowOf presentation "LayoutMarker" > wideMarkerRow + 4)
                                                cancellation.Token


                                    if columns = 80 || columns = 160 || columns = 40 then
                                        do! waitFor presentation "LayoutMarker" cancellation.Token

                                    if columns = 160 then
                                        do! expectComposerAtBottom columns rows

                                presentation.Resize(18, 4)
                                do! waitSize presentation 18 4 cancellation.Token
                                do! waitFor presentation "Resize terminal" cancellation.Token
                                presentation.Resize(120, 40)
                                do! waitSize presentation 120 40 cancellation.Token
                                do! waitFor presentation "draft survives" cancellation.Token
                                do! waitFor presentation "LayoutMarker" cancellation.Token
                                presentation.Push("\u001b")

                                do!
                                    waitUntil
                                        presentation
                                        "reader to close on Escape"
                                        (fun () -> not (presentation.ScreenContains "LayoutMarker"))
                                        cancellation.Token

                                do! openWorkspace ()
                                do! waitFor presentation "LayoutMarker" cancellation.Token
                                use idle = new CancellationTokenSource(TimeSpan.FromMilliseconds 200.)

                                try
                                    let! unexpected = read reader idle.Token
                                    failtestf "Reading a file unexpectedly sent %A" unexpected
                                with :? OperationCanceledException ->
                                    ()

                                clickText presentation "Actions"
                                do! waitFor presentation "Add to message" cancellation.Token
                                clickText presentation "Add to message"
                                let! capture = next reader writer presentation cancellation.Token "capture"

                                let captureBody =
                                    match capture with
                                    | WorkspaceRequest(_, body) ->
                                        Expect.equal
                                            (ClientJson.text "path" body)
                                            file
                                            "capture uses the displayed file"

                                        Expect.equal
                                            (ClientJson.text "expected_version" body)
                                            (WorkspaceResponseFixtures.digest "module LayoutMarker")
                                            "capture binds the preview version"

                                        (WorkspaceResponseFixtures.captureFile "layout-ref" file "module LayoutMarker")
                                            .GetRawText()
                                    | _ -> failtest "Expected file capture."

                                do! respond writer "workspace" (Request.id capture) captureBody cancellation.Token

                                do! waitFor presentation "References (1)" cancellation.Token
                                presentation.Push("\u001b")
                                do! waitAbsent presentation "Add to message" cancellation.Token

                                Expect.isTrue
                                    (presentation.ScreenContains "draft survives")
                                    "explicit capture keeps draft text"

                                do! presentation.TabToMetric("composer", cancellation.Token)
                                presentation.Push "\u001b[H/"
                                do! waitFor presentation "Tab complete" cancellation.Token
                                presentation.Push "\u001b[Z"

                                do!
                                    waitUntil
                                        presentation
                                        "reference button owns focus"
                                        (fun () ->
                                            presentation.FocusedNode
                                            |> Option.exists (fun node -> node.MetricName = "composer.references"))
                                        cancellation.Token


                                do!
                                    waitUntil
                                        presentation
                                        "completion closes outside the editor"
                                        (fun () -> presentation.Bounds "command-completion" |> Option.isNone)
                                        cancellation.Token

                                presentation.Push "\r"
                                do! waitFor presentation "retained reference(s)" cancellation.Token
                                clickText presentation "19 bytes"
                                do! waitFor presentation "LayoutMarker" cancellation.Token

                                do! await (presentation.WaitForFocusedRegion("reader", cancellation.Token))

                                do! waitFor presentation "captured snapshot" cancellation.Token
                                presentation.Push("\u001b")
                                do! waitAbsent presentation "LayoutMarker" cancellation.Token
                                do! presentation.TabToMetric("composer", cancellation.Token)
                                presentation.Push "\u001b[H\u001b[3~"

                                do!
                                    waitUntil
                                        presentation
                                        "reference inspection preserves the original draft"
                                        (fun () -> presentation.FocusedEditor = Some("draft survives", 0))
                                        cancellation.Token

                                do! openCompletion ()
                                presentation.Push("Settings")
                                do! waitFor presentation "/settings —" cancellation.Token
                                clickText presentation "/settings —"
                                let! awaited137 = read reader cancellation.Token

                                match awaited137 with
                                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                                    do! respond writer "settings" id settings cancellation.Token
                                | request -> failtestf "Expected Settings get, got %A" request

                                do! awaitSettings ()

                                do! clickControl presentation "settings:button:Interface" cancellation.Token


                                do! waitFor presentation "Preview — unapplied preferences" cancellation.Token

                                do! waitFor presentation "Symbols: Unicode" cancellation.Token

                                do! clickControl presentation "preferences:button:Symbols: Unicode" cancellation.Token

                                do! waitFor presentation "Symbols: Simple" cancellation.Token
                                do! waitFor presentation "> Running" cancellation.Token

                                do! clickControl presentation "preferences:button:Discard changes" cancellation.Token

                                do! waitFor presentation "Symbols: Unicode" cancellation.Token
                                do! waitFor presentation "› Running" cancellation.Token

                                do! clickControl presentation "preferences:button:Symbols: Unicode" cancellation.Token

                                do! waitFor presentation "Symbols: Simple" cancellation.Token

                                do! clickControl presentation "preferences:button:Apply preferences" cancellation.Token

                                do! waitFor presentation "Symbols: Simple" cancellation.Token
                                presentation.Push("\u0003")

                                do!
                                    waitUntil
                                        presentation
                                        "Ctrl+C returns from Interface to Settings"
                                        (fun () ->
                                            presentation.Bounds "preferences:button:Back" |> Option.isNone
                                            && (presentation.Bounds "settings:button:Interface" |> Option.isSome))
                                        cancellation.Token

                                presentation.Push("\u0003")

                                do!
                                    waitUntil
                                        presentation
                                        "Ctrl+C returns from Settings to conversation"
                                        (fun () ->
                                            presentation.Bounds "settings:button:Back" |> Option.isNone
                                            && presentation.FocusedRegion = Some "composer")
                                        cancellation.Token

                                do! waitFor presentation "draft survives" cancellation.Token
                                do! openCompletion ()
                                presentation.Push("Settings")
                                do! waitFor presentation "/settings —" cancellation.Token
                                clickText presentation "/settings —"
                                let! awaited158 = read reader cancellation.Token

                                match awaited158 with
                                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                                    do! respond writer "settings" id settings cancellation.Token
                                | request -> failtestf "Expected Settings get after Ctrl+C, got %A" request

                                do! awaitSettings ()

                                do!
                                    waitUntil
                                        presentation
                                        "reopened Settings has focus"
                                        (fun () -> presentation.FocusedRegion = Some "settings")
                                        cancellation.Token


                                do! clickControl presentation "settings:button:Interface" cancellation.Token

                                do! waitFor presentation "Symbols: Simple" cancellation.Token
                                use noSave = new CancellationTokenSource(TimeSpan.FromMilliseconds 200.)

                                try
                                    let! unexpected = read reader noSave.Token
                                    failtestf "Interface preferences unexpectedly sent %A" unexpected
                                with :? OperationCanceledException ->
                                    ()

                                cancellation.Cancel()

                                try
                                    do! awaitUnit running
                                with :? OperationCanceledException ->
                                    ()
                            finally
                                cancellation.Cancel()

                                cancellation.Cancel()
                    } ] ]
