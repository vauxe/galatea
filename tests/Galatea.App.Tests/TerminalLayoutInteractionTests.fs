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
                  else
                      (if kind = "history" then
                           HistoryResponseFixtures.notification (id, document.RootElement)
                       else
                           QueryResponseFixtures.notification (kind, id, document.RootElement))))
                cancellation

    }

let private settings =
    SettingsFixtures.json
        """{"version":"v1","saved":{"kind":"openai","model":"echo"},"model_choices":["echo"],"reasoning_choices":[]}"""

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
            | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                do! respond writer "settings" id settings cancellation
                return! loop ()
            | HistoryRequest(id, _) ->
                do! respond writer "history" id """{"entries":[]}""" cancellation
                return! loop ()
            | other -> return failtestf "Expected workspace %s, got %A. Screen:\n%s" expected other presentation.Screen
        }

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
    task { return! await (presentation.WaitFor(text, cancellation)) }

let private waitAbsent (presentation: TestPresentation) text cancellation =
    task { return! await (presentation.WaitForAbsent(text, cancellation)) }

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
    |> Option.defaultWith (fun () -> failtestf "Missing %A. Screen:\n%s" marker presentation.Screen)

let private waitUntil
    (presentation: TestPresentation)
    description
    (check: unit -> bool)
    (cancellation: CancellationToken)
    =
    task {
        let elapsed = System.Diagnostics.Stopwatch.StartNew()
        let limit = TimeSpan.FromSeconds 3.

        while not (check ()) do
            if elapsed.Elapsed >= limit then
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
              "integration"
              [ testCaseTask "the todo row handles click, Enter and scrolling without changing the draft"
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
                            [ for index in 1..12 ->
                                  { title = sprintf "Checklist %02d" index
                                    status = if index = 1 then "in_progress" else "pending" } ]

                        let mutable state =
                            ClientState.create session.binding.workdir session.selector
                            |> update (ClientEvent.Received(Notification.Session { session with todos = Some items }))
                            |> update (ClientEvent.Act(ClientAction.TypeComposerText "preserved draft"))

                        let mutable redraw = ignore

                        let view () =
                            TerminalClientView.render
                                { columns = 80
                                  lines = 24
                                  palette = palette
                                  terminalLink = None
                                  pulse = 0
                                  dispatch =
                                    fun action ->
                                        state <- update (ClientEvent.Act action) state
                                        redraw ()
                                  nextCompanionDisplay = id
                                  nextCompanionCharacter = None
                                  renderAvatar = None }
                                state

                        let app = UiApp(presentation.Device, view, (fun _ -> TerminalTheme.theme palette))
                        redraw <- app.Invalidate
                        presentation.Attach app
                        let running = app.RunAsync token
                        let key = ComposerControl.Todo.key
                        let listKey = "composer:todo-items:" + session.session

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        do! waitFor presentation "▸ 0/12 · Checklist 01" token
                                        do! clickControl presentation key token
                                        let! list = presentation.WaitForBounds(listKey, token)
                                        Expect.equal list.Height 7 "seven rows can scroll"
                                        do! waitFor presentation "Checklist 07" token

                                        Expect.isFalse
                                            (presentation.ScreenContains "Checklist 12")
                                            "last item starts below the fold"

                                        presentation.Push(
                                            String.replicate 6 (sprintf "\u001b[<65;%d;%dM" (list.X + 3) (list.Y + 2))
                                        )

                                        do! waitFor presentation "Checklist 12" token

                                        do! presentation.WaitForFocusedMetric(key, token)
                                        presentation.Push("\r")
                                        do! presentation.WaitForNoBounds(listKey, token)
                                        do! waitAbsent presentation "Checklist 12" token
                                        do! presentation.WaitForFocusedMetric(key, token)
                                        presentation.Push("\r")
                                        let! repeated = presentation.WaitForBounds(listKey, token)
                                        Expect.equal repeated.Height 7 "Enter toggles the same strip"

                                        app.Post(fun () ->
                                            state <- update (ClientEvent.Received(Notification.Session session)) state
                                            app.Invalidate())

                                        do! presentation.WaitForNoBounds(key, token)
                                        do! waitFor presentation "preserved draft" token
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

                        let session: SessionSnapshot =
                            { session = "s"
                              selector = "main"
                              title = None
                              preview = ""
                              parent = None
                              state = SessionRunState.Idle
                              stepping = false
                              binding =
                                { provider = None
                                  model = "echo"
                                  reasoning_effort = None
                                  workdir = initial.workdir
                                  tools = []
                                  permission_mode = SessionPermissionMode.Ask }
                              todos = None
                              question = None
                              root = "s"
                              profile = None
                              workspace_write = None
                              head = None
                              budget_limit = None
                              instance = "fixture"
                              tokens_charged = 0L
                              context =
                                { estimated_tokens = Some 48000L
                                  window_tokens = 200000L } }

                        let state =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(Notification.Session session))
                                { initial with connected = true }
                            |> fst

                        let view () =
                            TerminalClientView.render
                                { columns = 100
                                  lines = 24
                                  palette = palette
                                  terminalLink = None
                                  pulse = 0
                                  dispatch = actions.Enqueue
                                  nextCompanionDisplay = id
                                  nextCompanionCharacter = None
                                  renderAvatar = None }
                                state

                        let app = UiApp(presentation.Device, view, (fun _ -> TerminalTheme.theme palette))
                        presentation.Attach app
                        let running = app.RunAsync token

                        do!
                            withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! bounds = presentation.WaitForBounds("horizon.context", token)
                                        do! waitFor presentation "24% · 48k/200k" token
                                        let y = bounds.Y + 1

                                        let readColor () =
                                            presentation.Cell(bounds.X, bounds.Y) |> Option.map _.Foreground

                                        let ordinary = readColor ()

                                        let click x =
                                            sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y

                                        presentation.Push(click 2)
                                        presentation.Push(sprintf "\u001b[<35;%d;%dM" (bounds.X + 1) y)

                                        do!
                                            waitUntil
                                                presentation
                                                "context hover"
                                                (fun () -> readColor () <> ordinary)
                                                token

                                        Expect.isEmpty actions "clicking the gauge does not open context"

                                        presentation.Push(click (bounds.X + 1))

                                        do!
                                            waitUntil
                                                presentation
                                                "context mouse activation"
                                                (fun () -> actions.Count = 1)
                                                token

                                        do! presentation.TabToMetric("horizon.context", token)
                                        presentation.Push("\r ")

                                        do!
                                            waitUntil
                                                presentation
                                                "context keyboard activation"
                                                (fun () -> actions.Count = 3)
                                                token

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
                                        do! waitFor presentation "❯ " cancellation.Token
                                        presentation.Push "!printf hello"
                                        do! waitFor presentation "Enter run" cancellation.Token

                                        do! presentation.TabToMetric("composer:sharing", cancellation.Token)

                                        do! waitFor presentation "Enter keep output local" cancellation.Token

                                        Expect.isFalse
                                            (presentation.ScreenContains "Enter run")
                                            "activation hint follows the button"

                                        presentation.Push "\r"

                                        do! waitFor presentation "Enter share output" cancellation.Token

                                        do! presentation.TabToMetric("composer:editor", cancellation.Token)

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
                                        do! waitFor presentation "❯ " cancellation.Token
                                        presentation.Push(String.replicate 31 "x")
                                        do! waitFor presentation "Enter send" cancellation.Token

                                        do!
                                            waitUntil
                                                presentation
                                                "one text row and visible cursor"
                                                (fun () ->
                                                    presentation.Bounds "composer:editor"
                                                    |> Option.exists (fun bounds -> bounds.Height = 1)
                                                    && presentation.TerminalCursor.IsSome)
                                                cancellation.Token

                                        presentation.Push "x"

                                        do!
                                            waitUntil
                                                presentation
                                                "wrapped insertion point"
                                                (fun () ->
                                                    presentation.Bounds "composer:editor"
                                                    |> Option.exists (fun bounds -> bounds.Height = 2))
                                                cancellation.Token

                                        presentation.Push "\u0010help"
                                        do! waitFor presentation "❯ help" cancellation.Token
                                        presentation.Push "\r"

                                        do!
                                            waitUntil
                                                presentation
                                                "Help focus"
                                                (fun () -> presentation.FocusedRegion = Some "panel")
                                                cancellation.Token

                                        presentation.Push("\t")
                                        do! Task.Delay(50, cancellation.Token)

                                        Expect.equal
                                            presentation.FocusedRegion
                                            (Some "panel")
                                            "centered scrim modal traps focus until dismissed"

                                        presentation.Push "\u001b"

                                        do!
                                            waitUntil
                                                presentation
                                                "Help dismissed"
                                                (fun () ->
                                                    presentation.FocusedRegion = Some "composer"
                                                    && presentation.Bounds "panel:scroll" |> Option.isNone)
                                                cancellation.Token

                                        do! waitFor presentation "Enter send" cancellation.Token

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
                                                        presentation.Bounds "composer:editor"
                                                        |> Option.exists (fun bounds ->
                                                            bounds.Height >= 1 && bounds.Bottom <= rows)
                                                        && presentation.Bounds "footer.supporting"
                                                           |> Option.exists (fun bounds -> bounds.Bottom <= rows)
                                                        && presentation.TerminalCursor.IsSome)
                                                    cancellation.Token


                                            Expect.equal
                                                (presentation.FocusedEditor |> Option.map fst)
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
                    } ] ]
