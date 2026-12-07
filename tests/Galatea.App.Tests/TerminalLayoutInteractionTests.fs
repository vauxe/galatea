module Galatea.App.TerminalLayoutInteractionTests

open System
open System.IO
open System.Collections.Concurrent
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Tui
open Galatea.Terminal
open Galatea.App.TerminalInteractionTests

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
                      ServerFrame.Reply(id, HostReply.Settings(SettingsFixtures.snapshot document.RootElement))
                  else
                      (if kind = "history" then
                           HistoryResponseFixtures.notification "s" (id, document.RootElement)
                       else
                           QueryResponseFixtures.notification (kind, id, document.RootElement))))
                cancellation

    }

let private settings =
    SettingsFixtures.json
        """{"version":"v1","saved":{"kind":"openai","model":"echo"},"provider_models":{"openai":["echo"]}}"""

let private next
    (reader: ClientConnectionFixture)
    (writer: ClientConnectionFixture)
    (presentation: TestPresentation)
    cancellation
    expected
    =
    let rec loop () =
        task {
            let! request = read reader cancellation

            match request with
            | SettingsRequest(id, body) when ClientJson.text "kind" body = "get" ->
                do! respond writer "settings" id settings cancellation
                return! loop ()
            | HistoryRequest(id, _) ->
                do! respond writer "history" id """{"entries":[]}""" cancellation
                return! loop ()
            | other -> return failtestf "Expected workspace %s, got %O. Screen:\n%s" expected other presentation.Screen
        }

    loop ()

let private waitSize (presentation: TestPresentation) columns rows (cancellation: CancellationToken) =
    task {
        let elapsed = System.Diagnostics.Stopwatch.StartNew()
        let limit = TimeSpan.FromSeconds 3.

        let settled () =
            let lines = presentation.Screen.TrimEnd('\n').Split('\n')

            lines.Length = rows
            && (lines |> Array.forall (fun line -> line.Length = columns))

        while not (settled ()) do
            if elapsed.Elapsed >= limit then
                failtestf "Expected %dx%d screen. Current screen:\n%s" columns rows presentation.Screen

            cancellation.ThrowIfCancellationRequested()
            do! Task.Delay(20, cancellation)

        return ()
    }

let private rowOf (presentation: TestPresentation) (marker: string) =
    presentation.Screen.Split('\n')
    |> Array.tryFindIndex (fun row -> row.Contains(marker, StringComparison.Ordinal))
    |> Option.defaultWith (fun () -> failtestf "Missing %O. Screen:\n%s" marker presentation.Screen)

let tests =
    testList
        "terminal layout interaction"
        [
            testList
                "integration"
                [
                    testCaseTask "the todo row handles click, Enter and scrolling without changing the draft"
                    <| fun () ->
                        task {
                            let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))
                            let presentation = TestPresentation(80, 24)
                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let token = deadline.Token
                            let session = QueryResponseFixtures.snapshot "todo-session"

                            let update event state =
                                ClientTransition.update 0L event state |> fst

                            let items =
                                [
                                    for index in 1..12 ->
                                        {
                                            title = sprintf "Checklist %02d" index
                                            status =
                                                if index = 1 then
                                                    TodoStatus.InProgress
                                                else
                                                    TodoStatus.Pending
                                        }
                                ]

                            let mutable state =
                                ClientState.create
                                    (WorkspaceSnapshot.directory session.workspace |> Option.get)
                                    session.selector
                                |> update (
                                    ClientEvent.Received(
                                        ServerFrame.Event(HostEvent.Session { session with todos = Some items })
                                    )
                                )
                                |> update (ClientEvent.Act(ClientAction.TypeComposerText "preserved draft"))

                            let mutable redraw = ignore

                            let view () =
                                ClientPresentationFixture.renderView
                                    {
                                        columns = 80
                                        lines = 24
                                        palette = palette
                                        terminalLink = None
                                        pulse = 0
                                        dispatch =
                                            fun action ->
                                                state <- update (ClientEvent.Act action) state
                                                redraw ()
                                        nextCompanionCharacter = None
                                        renderAvatar = None
                                    }
                                    state

                            let app =
                                UiApp(
                                    presentation.Device,
                                    (fun () ->
                                        { UiFrame.Plain(view ()) with
                                            Theme = TerminalTheme.theme palette
                                        }),
                                    frameCommitted = presentation.CommitFrame
                                )

                            redraw <- app.Invalidate
                            presentation.Attach app
                            let running = app.RunAsync token
                            let key = ComposerControl.Todo.key
                            let listKey = "composer:todo-items:" + session.session

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! presentation.WaitFor("▸ 0/12 · Checklist 01", token)

                                            do!
                                                presentation.ClickControl(
                                                    key,
                                                    token,
                                                    whenFrame =
                                                        (fun frame -> frame.ScreenContains "▸ 0/12 · Checklist 01")
                                                )

                                            let! frame, list =
                                                presentation.WaitForFrame(
                                                    "seven visible checklist rows",
                                                    (fun frame ->
                                                        frame.ClippedBounds listKey
                                                        |> Option.filter (fun _ ->
                                                            frame.ScreenContains "Checklist 07")
                                                        |> Option.map (fun bounds -> frame, bounds)),
                                                    token
                                                )

                                            Expect.equal list.Height 7 "seven rows can scroll"

                                            Expect.isFalse
                                                (frame.ScreenContains "Checklist 12")
                                                "last item starts below the fold"

                                            presentation.Push(
                                                String.replicate
                                                    6
                                                    (sprintf "\u001b[<65;%d;%dM" (list.X + 3) (list.Y + 2))
                                            )

                                            do! presentation.WaitFor("Checklist 12", token)

                                            do! presentation.WaitForFocusedMetric(key, token)
                                            presentation.Push("\r")
                                            do! presentation.WaitForNoBounds(listKey, token)
                                            do! presentation.WaitForAbsent("Checklist 12", token)
                                            do! presentation.WaitForFocusedMetric(key, token)
                                            presentation.Push("\r")
                                            let! repeated = presentation.WaitForBounds(listKey, token)
                                            Expect.equal repeated.Height 7 "Enter toggles the same strip"

                                            app.Post(fun () ->
                                                state <-
                                                    update
                                                        (ClientEvent.Received(
                                                            ServerFrame.Event(HostEvent.Session session)
                                                        ))
                                                        state

                                                app.Invalidate())

                                            do! presentation.WaitForNoBounds(key, token)
                                            do! presentation.WaitFor("preserved draft", token)
                                        })
                                    (fun () -> stopView app running)
                        }

                    testCaseTask "the context track is passive and its metrics are a keyboard and mouse button"
                    <| fun () ->
                        task {
                            let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))
                            let actions = ConcurrentQueue<ClientAction>()
                            let presentation = TestPresentation(100, 24)
                            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 8.)
                            let token = deadline.Token
                            let initial = ClientState.create (Path.GetTempPath()) "main"

                            let session: SessionDetail =
                                { QueryResponseFixtures.snapshot "s" with
                                    selector = "main"
                                    binding.model = "echo"
                                    workspace = WorkspaceSnapshot.Dir(initial.workdir, SnapshotAccess.ReadWrite)
                                    context.estimated_tokens = Some 48000L
                                    context.window_tokens = 200000L
                                }

                            let state =
                                ClientTransition.update
                                    0L
                                    (ClientEvent.Received(ServerFrame.Event(HostEvent.Session session)))
                                    { initial with
                                        connection = ConnectionState.Connected
                                    }
                                |> fst

                            let view () =
                                ClientPresentationFixture.renderView
                                    {
                                        columns = 100
                                        lines = 24
                                        palette = palette
                                        terminalLink = None
                                        pulse = 0
                                        dispatch = actions.Enqueue
                                        nextCompanionCharacter = None
                                        renderAvatar = None
                                    }
                                    state

                            let app =
                                UiApp(
                                    presentation.Device,
                                    (fun () ->
                                        { UiFrame.Plain(view ()) with
                                            Theme = TerminalTheme.theme palette
                                        }),
                                    frameCommitted = presentation.CommitFrame
                                )

                            presentation.Attach app
                            let running = app.RunAsync token

                            do!
                                withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let! frame, bounds =
                                                presentation.WaitForFrame(
                                                    "context metrics on the horizon",
                                                    (fun frame ->
                                                        if frame.ScreenContains "24% · 48k/200k" then
                                                            frame.ClippedBounds "horizon.context"
                                                            |> Option.map (fun bounds -> frame, bounds)
                                                        else
                                                            None),
                                                    token
                                                )

                                            let y = bounds.Y + 1

                                            let ordinary = frame.Cell(bounds.X, bounds.Y) |> Option.get

                                            Expect.isFalse
                                                (ordinary.Attributes.HasFlag TextAttributes.Underline)
                                                "ordinary context button"

                                            let rgb =
                                                function
                                                | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
                                                | color -> failtestf "Expected an RGB palette color, got %O" color

                                            let hovered =
                                                { ordinary with
                                                    Foreground = rgb palette.Foreground
                                                    Background = rgb palette.Hover
                                                    Attributes = ordinary.Attributes ||| TextAttributes.Underline
                                                }


                                            presentation.ClickAt(1, bounds.Y)
                                            presentation.Push(sprintf "\u001b[<35;%d;%dM" (bounds.X + 1) y)

                                            do!
                                                presentation.WaitForFrame(
                                                    "context hover",
                                                    (fun frame ->
                                                        frame.ClippedBounds "horizon.context"
                                                        |> Option.bind (fun rect -> frame.Cell(rect.X, rect.Y))
                                                        |> Option.filter ((=) hovered)
                                                        |> Option.map ignore),
                                                    token
                                                )

                                            Expect.isEmpty actions "clicking the gauge does not open context"

                                            do! presentation.ClickControl("horizon.context", token)

                                            do!
                                                presentation.WaitUntil(
                                                    "context mouse activation",
                                                    (fun () -> actions.Count = 1),
                                                    token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

                                            do! presentation.WaitForFocusedMetric("horizon.context", token)
                                            presentation.Push("\r ")

                                            do!
                                                presentation.WaitUntil(
                                                    "context keyboard activation",
                                                    (fun () -> actions.Count = 3),
                                                    token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

                                            Expect.all
                                                actions
                                                ((=) (ClientAction.OpenPanel PanelKind.Context))
                                                "mouse, Enter and Space activate the same context button"
                                        })
                                    (fun () -> stopView app running)
                        }

                    testCaseTask "The shell sharing button changes sharing without running the draft"
                    <| fun () ->
                        task {
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                            let presentation = TestPresentation(width = 40, height = 12)

                            let running =
                                TestTerminalClient.runWith
                                    presentation.Device
                                    presentation.Attachments
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "main"
                                    peer.Connection
                                    cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! presentation.WaitFor("❯ ", cancellation.Token)
                                            presentation.Push "!printf hello"
                                            do! presentation.WaitFor("Enter run", cancellation.Token)

                                            do! presentation.TabToMetric("composer:sharing", cancellation.Token)

                                            do! presentation.WaitFor("Enter keep output local", cancellation.Token)

                                            Expect.isFalse
                                                (presentation.ScreenContains "Enter run")
                                                "activation hint follows the button"

                                            presentation.Push "\r"

                                            do! presentation.WaitFor("Enter share output", cancellation.Token)

                                            do! presentation.TabToMetric("composer:editor", cancellation.Token)

                                            Expect.equal
                                                presentation.FocusedEditor
                                                (Some("printf hello", 12))
                                                "activation leaves command unsent"

                                            do! presentation.TabToMetric("conversation", cancellation.Token)
                                            presentation.Push "\u001b"

                                            return!
                                                presentation.WaitUntil(
                                                    "Escape returns to input",
                                                    (fun () -> presentation.FocusedRegion = Some "composer"),
                                                    cancellation.Token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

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
                                TestTerminalClient.runWith
                                    presentation.Device
                                    presentation.Attachments
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "main"
                                    peer.Connection
                                    cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do! presentation.WaitFor("❯ ", cancellation.Token)
                                            presentation.Push(String.replicate 31 "x")
                                            do! presentation.WaitFor("Enter send", cancellation.Token)

                                            do!
                                                presentation.WaitUntil(
                                                    "one text row and visible cursor",
                                                    (fun () ->
                                                        presentation.Bounds "composer:editor"
                                                        |> Option.exists (fun bounds -> bounds.Height = 1)
                                                        && presentation.TerminalCursor.IsSome),
                                                    cancellation.Token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

                                            presentation.Push "x"

                                            do!
                                                presentation.WaitUntil(
                                                    "wrapped insertion point",
                                                    (fun () ->
                                                        presentation.Bounds "composer:editor"
                                                        |> Option.exists (fun bounds -> bounds.Height = 2)),
                                                    cancellation.Token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

                                            presentation.Push "\u0010help"
                                            do! presentation.WaitFor("❯ help", cancellation.Token)
                                            presentation.Push "\r"

                                            do!
                                                presentation.WaitUntil(
                                                    "Help focus",
                                                    (fun () -> presentation.FocusedRegion = Some "panel"),
                                                    cancellation.Token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

                                            presentation.Push("\t")
                                            do! Task.Delay(50, cancellation.Token)

                                            Expect.equal
                                                presentation.FocusedRegion
                                                (Some "panel")
                                                "centered scrim modal traps focus until dismissed"

                                            presentation.Push "\u001b"

                                            do!
                                                presentation.WaitUntil(
                                                    "Help dismissed",
                                                    (fun () ->
                                                        presentation.FocusedRegion = Some "composer"
                                                        && presentation.Bounds "panel:scroll" |> Option.isNone),
                                                    cancellation.Token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )

                                            do! presentation.WaitFor("Enter send", cancellation.Token)

                                            do! presentation.TabToMetric("conversation", cancellation.Token)
                                            presentation.Push "\u001b"

                                            do!
                                                presentation.WaitUntil(
                                                    "reading Escape restores composer",
                                                    (fun () -> presentation.FocusedRegion = Some "composer"),
                                                    cancellation.Token,
                                                    timeout = TimeSpan.FromSeconds 3.
                                                )


                                            for columns, rows in [ 40, 8; 80, 24; 40, 12 ] do
                                                presentation.Resize(columns, rows)

                                                let! resized =
                                                    presentation.WaitForFrame(
                                                        "composer and context remain visible",
                                                        (fun frame ->
                                                            let visible key =
                                                                frame.Bounds key
                                                                |> Option.exists (fun bounds ->
                                                                    bounds.Height >= 1 && bounds.Bottom <= rows)

                                                            if
                                                                frame.Size = struct (columns, rows)
                                                                && visible "composer:editor"
                                                                && visible "footer.supporting"
                                                                && frame.TerminalCursor.IsSome
                                                            then
                                                                Some frame
                                                            else
                                                                None),
                                                        cancellation.Token,
                                                        timeout = TimeSpan.FromSeconds 3.
                                                    )

                                                Expect.equal
                                                    (resized.FocusedEditor |> Option.map fst)
                                                    (Some(String.replicate 32 "x"))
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
                ]
        ]
