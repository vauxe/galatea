module Galatea.App.TerminalInteractionTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Reflection
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let isComposerBorder (line: string) =
    line.StartsWith('╭')
    && line.EndsWith('╮')
    && (line.Substring(1, line.Length - 2) |> Seq.forall ((=) '─'))

let hasComposerBorder rows =
    rows
    |> Array.indexed
    |> Array.exists (fun (index, row) -> index > 0 && isComposerBorder row)

/// A color as the test terminal shows it.
[<Struct>]
type TestColor =
    { R: byte
      G: byte
      B: byte }

    static member FromRgb(r, g, b) = { R = r; G = g; B = b }

/// A screen cell with its drawn colors; a null color is the terminal default.
type TestCell =
    { Text: string
      Foreground: Nullable<TestColor>
      Background: Nullable<TestColor>
      Attributes: TextAttributes }

/// The focused control: its key and screen bounds.
type TestFocus = { MetricName: string; Bounds: Rect }

/// A terminal in memory for the real client: input is pushed as text and
/// output is applied to a virtual screen, as a terminal would draw it.
type TestPresentation(?width: int, ?height: int, ?background: byte * byte * byte) =
    let device =
        match background with
        | Some color -> TestTerminalDevice(defaultArg width 80, defaultArg height 24, background = color)
        | None -> TestTerminalDevice(defaultArg width 80, defaultArg height 24)

    let mutable app: UiApp option = None

    let color value =
        match value with
        | Default -> Nullable()
        | Rgb(r, g, b) -> Nullable(TestColor.FromRgb(r, g, b))
        | Indexed index ->
            let r, g, b = ColorPalette.rgbOfIndex index
            Nullable(TestColor.FromRgb(r, g, b))

    member _.Device = device :> ITerminalDevice
    member _.Attach(ui: UiApp) = app <- Some ui
    member _.App = app

    member _.Resize(columns: int, lines: int) = device.Resize(columns, lines)

    member _.Push(value: string) = device.Push value

    member _.Output = device.Output

    member this.Rendered = Regex.Replace(this.Output, "\u001b\\[[0-?]*[ -/]*[@-~]", "")

    member _.Screen = device.Text

    member _.ScreenContains(expected: string) = device.Contains expected

    member _.Cell(x, y) =
        device.Read(fun screen ->
            if x >= 0 && y >= 0 && x < screen.Width && y < screen.Height then
                let cell = screen[x, y]

                Some
                    { Text = cell.Text
                      Foreground = color cell.Style.Foreground
                      Background = color cell.Style.Background
                      Attributes = cell.Style.Attributes }
            else
                None)

    member _.FocusedNode =
        app
        |> Option.bind _.FocusedTarget
        |> Option.map (fun target ->
            { MetricName = target.Key
              Bounds = target.Bounds })

    member _.FocusedRegion = app |> Option.bind _.FocusedRegion

    member _.FocusedEditor =
        app
        |> Option.bind _.FocusedEditor
        |> Option.map fst
        |> Option.map (fun editor -> editor.Text, editor.Cursor)

    /// The focused editor's selected text and selection end.
    member _.FocusedSelection =
        app
        |> Option.bind _.FocusedEditor
        |> Option.map fst
        |> Option.filter _.HasSelection
        |> Option.map (fun editor ->
            let struct (_, finish) = editor.Selection
            editor.SelectedText, finish)

    /// The visible terminal cursor, or None when it is hidden.
    member _.TerminalCursor =
        device.Read(fun screen ->
            let struct (x, y) = screen.Cursor
            if screen.CursorVisible then Some(x, y) else None)

    /// The current row text of the focused list.
    member _.FocusedListItem = app |> Option.bind _.FocusedListItem

    /// The bounds of any keyed element in the last frame.
    member _.Bounds(key: string) =
        app |> Option.bind (fun ui -> ui.Bounds key)

    /// Screen bytes can arrive before the UI commits the corresponding hit-test layout.
    member this.WaitForBounds(key: string, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.
            let mutable bounds = this.Bounds key

            while bounds.IsNone do
                if elapsed.Elapsed >= limit then
                    failtestf "Expected control %s. Screen:\n%s" key this.Screen

                do! Task.Delay(20, cancellation)
                bounds <- this.Bounds key

            return bounds.Value
        }

    member this.WaitForNoBounds(key: string, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            while (this.Bounds key).IsSome do
                if elapsed.Elapsed >= limit then
                    failtestf "Expected control %s to disappear. Screen:\n%s" key this.Screen

                do! Task.Delay(20, cancellation)
        }

    member this.FocusBounds =
        this.FocusedNode
        |> Option.map (fun node -> sprintf "%s %A" node.MetricName node.Bounds)
        |> Option.toList

    member this.WaitForFocusedMetric(expected: string, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            while (this.FocusedNode |> Option.map _.MetricName) <> Some expected do
                if elapsed.Elapsed >= limit then
                    failtestf "Expected focused control %s, got %A. Screen:\n%s" expected this.FocusBounds this.Screen

                do! Task.Delay(20, cancellation)
        }

    member this.WaitForFocusedRegion(expected: string, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            while this.FocusedRegion <> Some expected do
                if elapsed.Elapsed >= limit then
                    failtestf
                        "Expected focus %s, got %A bounds=%A. Screen:\n%s"
                        expected
                        this.FocusedRegion
                        this.FocusBounds
                        this.Screen

                cancellation.ThrowIfCancellationRequested()
                do! Task.Delay(20, cancellation)
        }

    member private this.TabTo(expected: string, current: unit -> string option, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            let waitForFocusChange previous =
                task {
                    while (this.FocusedNode |> Option.map _.MetricName) = previous
                          && elapsed.Elapsed < limit do
                        do! Task.Delay(1, cancellation)

                    return ()
                }

            do! waitForFocusChange None
            let mutable steps = 0
            let mutable focused = current ()

            while focused <> Some expected && steps < 64 && elapsed.Elapsed < limit do
                cancellation.ThrowIfCancellationRequested()
                let previous = this.FocusedNode |> Option.map _.MetricName
                this.Push("\t")
                do! waitForFocusChange previous
                steps <- steps + 1
                focused <- current ()

            return
                Expect.equal
                    focused
                    (Some expected)
                    (sprintf
                        "Tab reaches %s after %d steps; focus=%A. Screen:\n%s"
                        expected
                        steps
                        this.FocusBounds
                        this.Screen)
        }

    member this.TabToRegion(expected: string, cancellation: CancellationToken) =
        task { return! this.TabTo(expected, (fun () -> this.FocusedRegion), cancellation) }

    member this.TabToMetric(expected: string, cancellation: CancellationToken) =
        task { return! this.TabTo(expected, (fun () -> this.FocusedNode |> Option.map _.MetricName), cancellation) }

    member this.WaitForEditorCursor(expected: int, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 3.

            while (this.FocusedEditor |> Option.map snd) <> Some expected do
                if elapsed.Elapsed >= limit then
                    failtestf "Expected editor cursor %d, got %A. Screen:\n%s" expected this.FocusedEditor this.Screen

                cancellation.ThrowIfCancellationRequested()
                do! Task.Delay(20, cancellation)

            return ()
        }

    member this.WaitFor(value: string, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            try
                while not (this.ScreenContains value) do
                    if elapsed.Elapsed >= limit then
                        failtestf
                            "Expected %A; focus=%A editor=%A bounds=%A. Screen:\n%s"
                            value
                            this.FocusedRegion
                            this.FocusedEditor
                            this.FocusBounds
                            this.Screen

                    cancellation.ThrowIfCancellationRequested()
                    do! Task.Delay(20, cancellation)
            with :? OperationCanceledException ->
                failtestf
                    "Expected %A; focus=%A editor=%A. Screen:\n%s"
                    value
                    this.FocusedRegion
                    this.FocusedEditor
                    this.Screen
        }

    member this.WaitForAbsent(value: string, cancellation: CancellationToken) =
        task {
            let elapsed = System.Diagnostics.Stopwatch.StartNew()
            let limit = TimeSpan.FromSeconds 5.

            while this.ScreenContains value do
                if elapsed.Elapsed >= limit then
                    failtestf
                        "Expected %A to disappear; focus=%A editor=%A. Screen:\n%s"
                        value
                        this.FocusedRegion
                        this.FocusedEditor
                        this.Screen

                cancellation.ThrowIfCancellationRequested()
                do! Task.Delay(20, cancellation)
        }

/// Run a view on a test terminal until the token is cancelled.
let startView (presentation: TestPresentation) (view: unit -> Element) (cancellation: CancellationToken) =
    let app = UiApp(presentation.Device, view)
    presentation.Attach app
    app, app.RunAsync cancellation

/// Wait for a view started with `startView` to finish after cancellation.
let stopView (app: UiApp) (running: Task) =
    task {
        app.Stop()
        do! running.WaitAsync(TimeSpan.FromSeconds 5.)
    }

let private readRequest (reader: ClientConnectionFixture) cancellation = reader.ReadRequest cancellation

let private send (writer: ClientConnectionFixture) notification cancellation =
    task { return! writer.Notify(notification, cancellation) }

let private sendQuery (writer: ClientConnectionFixture) kind id (json: string) cancellation =
    task {
        use value = JsonDocument.Parse json

        return!
            (send
                writer
                ((if kind = "settings" && not (value.RootElement.TryGetProperty("entries") |> fst) then
                      Notification.Settings(id, SettingsFixtures.snapshot value.RootElement)
                  else
                      (if kind = "history" then
                           HistoryResponseFixtures.notification (id, value.RootElement)
                       else
                           QueryResponseFixtures.notification (kind, id, value.RootElement))))
                cancellation)

    }

let private testSettings =
    """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo","review-model"],"reasoning_choices":[],"local":{}}"""

let private expectRequest
    (reader: ClientConnectionFixture)
    (writer: ClientConnectionFixture)
    (presentation: TestPresentation)
    cancellation
    expected
    accept
    =
    let rec loop () =
        task {
            let! request =
                task {
                    try
                        return! (readRequest reader cancellation)
                    with :? OperationCanceledException ->
                        return failtestf "Expected %s. Screen: %s" expected presentation.Screen
                }


            if accept request then
                return request
            else
                match request with
                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                    do! sendQuery writer "settings" id testSettings cancellation
                    return! loop ()
                | HistoryRequest(id, _) ->
                    do! sendQuery writer "history" id """{"entries":[]}""" cancellation
                    return! loop ()
                | other -> return failtestf "Expected %s, got %A. Screen: %s" expected other presentation.Screen
        }

    loop ()

let private completionTests =
    testList
        "unit"
        [ testCase "completion transitions preserve the previous snapshot"
          <| fun _ ->
              let choices =
                  [ { name = "Help"
                      description = "Help"
                      disabledReason = None
                      action = ClientAction.OpenPanel PanelKind.Help }
                    { name = "Sessions"
                      description = "Sessions"
                      disabledReason = None
                      action = ClientAction.OpenPanel PanelKind.Sessions } ]

              let original = CommandCompletion.empty |> CommandCompletion.updateQuery "" choices
              let moved = original |> CommandCompletion.move 1
              let narrowed = original |> CommandCompletion.updateQuery "help" choices

              Expect.equal
                  (CommandCompletion.selected original |> Option.map _.name)
                  (Some "Help")
                  "original keeps index 0"

              Expect.equal
                  (CommandCompletion.selected moved |> Option.map _.name)
                  (Some "Sessions")
                  "moving returns a new value"

              Expect.equal
                  (CommandCompletion.matches narrowed |> List.map _.name)
                  [ "Help" ]
                  "querying returns independent filtered matches"

          testCase "completion keeps the selected command when choices reorder"
          <| fun _ ->
              let choice name =
                  { name = name
                    description = name
                    disabledReason = None
                    action = name }

              let moved =
                  CommandCompletion.empty
                  |> CommandCompletion.updateQuery "" [ choice "new"; choice "sessions"; choice "settings" ]
                  |> CommandCompletion.move 1

              Expect.equal
                  (CommandCompletion.selected moved |> Option.map _.name)
                  (Some "sessions")
                  "Down selects Sessions"

              let reordered =
                  moved
                  |> CommandCompletion.updateQuery "" [ choice "settings"; choice "new"; choice "sessions" ]

              Expect.equal
                  (CommandCompletion.selected reordered |> Option.map _.name)
                  (Some "sessions")
                  "reorder retains selection"

              let removed =
                  reordered
                  |> CommandCompletion.updateQuery "" [ choice "settings"; choice "new" ]

              Expect.equal
                  (CommandCompletion.selected removed |> Option.map _.name)
                  (Some "settings")
                  "removed choice resets selection"
          testCase "completion finds actions by name and description"
          <| fun _ ->
              let choices =
                  [ { name = "New session"
                      description = "Open a conversation"
                      disabledReason = None
                      action = ClientAction.NewSession "" } ]

              for query in [ "SESSION"; "new"; "conversation" ] do
                  let completion =
                      CommandCompletion.empty |> CommandCompletion.updateQuery query choices

                  Expect.equal (CommandCompletion.selected completion |> Option.map _.name) (Some "New session") query

          testCase "new conversations have one command with an explicit purpose"
          <| fun _ ->
              let commands =
                  ClientCommands.registry
                  |> List.filter (fun entry ->
                      match entry.action with
                      | ClientAction.NewSession _ -> true
                      | _ -> false)

              Expect.equal commands.Length 1 "one action in the menu"
              Expect.equal commands.Head.name "clear" "one command name"
              Expect.equal commands.Head.purpose "Start a new chat" "the purpose names the action"

          testCase "slash and Ctrl+P start with the same short list"
          <| fun _ ->
              let state = ClientState.create (Path.GetTempPath()) "main"

              let slash, _ =
                  ClientTransition.update (ClientEvent.Act(ClientAction.TypeComposerText "/")) state

              let omni, _ =
                  ClientTransition.update (ClientEvent.Act ClientAction.ToggleOmniPalette) state

              let names completion =
                  CommandCompletion.matches completion |> List.map _.name

              let expected =
                  [ "clear"
                    "resume"
                    "model"
                    "config"
                    "tools"
                    "avatar"
                    "status"
                    "compact"
                    "rewind"
                    "cd"
                    "copy"
                    "search"
                    "exit" ]

              Expect.equal (CommandSuggestions.slash slash |> Option.get |> names) expected "slash root commands"

              Expect.equal
                  (CommandSuggestions.omni (Option.get omni.interaction.omniPalette) omni |> names)
                  expected
                  "Ctrl+P root commands"

          testCase "Help lists the keys to press in each area"
          <| fun _ ->
              let help = TerminalHelp.content

              for shortcut in
                  [ "/ commands"
                    "! run shell command"
                    "@ attach file"
                    "? shortcuts"
                    "Enter send"
                    "Shift+Enter newline"
                    "Ctrl+C stop / clear"
                    "Esc Esc rewind"
                    "Ctrl+P command menu"
                    "Ctrl+R search prompt history"
                    "Shift+Tab cycle permission mode"
                    "Alt+P choose model and effort"
                    "Alt+V hide/show UI"
                    "Shift+M display"
                    "Tab / Shift+Tab switch focus"
                    "Esc close drawer / cancel" ] do
                  Expect.stringContains help shortcut "the shortcut is listed"

              Expect.isLessThan (help.Split(' ').Length) 125 "the guide fits a short panel" ]

let tests =
    testList
        "terminal interaction"
        [ completionTests
          testList
              "integration"
              [ testCaseTask "control bounds wait for layout after screen text becomes visible"
                <| fun () ->
                    task {
                        let presentation = TestPresentation()
                        let inner = presentation.Device
                        use written = new ManualResetEventSlim(false)
                        use release = new ManualResetEventSlim(false)
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

                        let device =
                            { new ITerminalDevice with
                                member _.Size = inner.Size
                                member _.Start() = inner.Start()
                                member _.Stop() = inner.Stop()
                                member _.Read(token) = inner.Read token

                                member _.Write(text, token) =
                                    inner.Write(text, token)

                                    if text.Contains "VISIBLE" then
                                        written.Set()
                                        release.Wait token

                                [<CLIEvent>]
                                member _.Resized = inner.Resized }

                        let app = UiApp(device, fun () -> Ui.button "VISIBLE" ignore |> Ui.key "control")
                        presentation.Attach app
                        let running = app.RunAsync cancellation.Token

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! awaited1 =
                                            Galatea.TestSupport.TestWait.ForSignal(
                                                written.WaitHandle,
                                                TimeSpan.FromSeconds 5.
                                            )

                                        Expect.isTrue (awaited1) "frame bytes reach the screen"
                                        do! presentation.WaitFor("VISIBLE", cancellation.Token)

                                        Expect.isNone
                                            (presentation.Bounds "control")
                                            "visible bytes precede layout commit"

                                        let bounds = presentation.WaitForBounds("control", cancellation.Token)

                                        Expect.isFalse
                                            bounds.IsCompleted
                                            "the bounds waiter does not accept screen text alone"

                                        release.Set()
                                        let! committed = bounds

                                        Expect.isGreaterThan
                                            committed.Width
                                            0
                                            "the committed control has usable bounds"

                                        return
                                            Expect.equal
                                                (presentation.Bounds "control")
                                                (Some committed)
                                                "the waiter returns committed bounds"
                                    })
                                (fun () ->
                                    task {
                                        release.Set()
                                        return! stopView app running
                                    }))
                    }

                testCaseTask "double Escape previews turns and Enter restores the selected prompt"
                <| fun () ->
                    task {
                        for columns, lines in [ 80, 24; 40, 12 ] do
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                            let presentation = TestPresentation(columns, lines)

                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attach
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "main"
                                    peer.Connection
                                    cancellation.Token

                            let notify value =
                                task { return! peer.Notify(value, cancellation.Token) }

                            let wait text =
                                task { return! presentation.WaitFor(text, cancellation.Token) }

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            let session =
                                                { session = "session-id"
                                                  selector = "main"
                                                  title = None
                                                  preview = ""
                                                  parent = None
                                                  state = SessionRunState.Idle
                                                  stepping = false
                                                  binding =
                                                    { model = "echo"
                                                      reasoning_effort = None
                                                      workdir = Path.GetTempPath()
                                                      tools = []
                                                      permission_mode = SessionPermissionMode.Default }
                                                  question = None
                                                  root = "session-id"
                                                  head = Some "2"
                                                  budget_limit = None
                                                  instance = "fixture"
                                                  tokens_charged = 0L
                                                  owner_host = None
                                                  context =
                                                    { estimated_tokens = None
                                                      window_tokens = 10000L } }

                                            do! notify (Notification.Session session)

                                            let! history =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "history"
                                                    (function
                                                     | Request.ReadHistory(_, { view = HistoryReadView.Conversation _ }) ->
                                                         true
                                                     | _ -> false)


                                            do!
                                                notify (
                                                    Notification.History(
                                                        Request.id history,
                                                        HistoryReply.Conversation
                                                            { snapshot = Some 2L
                                                              messages =
                                                                [ HistoryResponseFixtures.user
                                                                      "session-id"
                                                                      "1"
                                                                      None
                                                                      1L
                                                                      "older prompt"
                                                                  HistoryResponseFixtures.user
                                                                      "session-id"
                                                                      "2"
                                                                      (Some "1")
                                                                      2L
                                                                      "latest prompt" ]
                                                              tasks = []
                                                              cursor = None }
                                                    )
                                                )

                                            do! wait "latest prompt"

                                            do!
                                                notify (
                                                    Notification.Session
                                                        { session with
                                                            state = SessionRunState.Running
                                                            stepping = true }
                                                )

                                            do! wait "Interrupt"
                                            presentation.Push "keep this draft"

                                            do!
                                                presentation.WaitForEditorCursor(
                                                    "keep this draft".Length,
                                                    cancellation.Token
                                                )


                                            do! presentation.TabToRegion("conversation", cancellation.Token)

                                            presentation.Push "\u001b"

                                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                            presentation.Push "\u001b"

                                            let! stop =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "Escape stops running work"
                                                    (function
                                                     | Request.Control(_, ControlRequest.Cancel _) -> true
                                                     | _ -> false)


                                            Expect.equal
                                                (presentation.FocusedEditor |> Option.map fst)
                                                (Some "keep this draft")
                                                "stopping preserves newer typing"

                                            do!
                                                notify (
                                                    Notification.Accepted(
                                                        Request.id stop,
                                                        "session-id",
                                                        "stop-record",
                                                        2L
                                                    )
                                                )


                                            do!
                                                notify (
                                                    Notification.Session
                                                        { session with
                                                            state = SessionRunState.Idle }
                                                )


                                            do! presentation.WaitForAbsent("Interrupt", cancellation.Token)

                                            presentation.Push "\u0015"
                                            do! presentation.WaitForEditorCursor(0, cancellation.Token)
                                            presentation.Push "\u001b[27u"
                                            do! wait "Esc Esc rewind"
                                            presentation.Push "\u001b[27u"
                                            do! wait "Select a prompt"
                                            presentation.Push "\u001b"

                                            do! presentation.WaitForAbsent("Select a prompt", cancellation.Token)

                                            presentation.Push "\u001b[27u\u001b[27u"
                                            do! wait "Select a prompt"
                                            presentation.Push "\u001b[D\r"

                                            let! read =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "original input"
                                                    (function
                                                     | Request.ReadHistory(_, { view = HistoryReadView.InputDraft _ }) ->
                                                         true
                                                     | _ -> false)


                                            match read with
                                            | Request.ReadHistory(_, { view = HistoryReadView.InputDraft input }) ->
                                                Expect.equal input.value "1" "Left selects the older turn"
                                            | _ -> failtest "expected input read"

                                            do!
                                                notify (
                                                    Notification.History(
                                                        Request.id read,
                                                        HistoryReply.InputDraft
                                                            { input = "1"
                                                              text = "restored exact prompt" }
                                                    )
                                                )


                                            let! rewind =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "rewind"
                                                    (function
                                                     | Request.Control(_, ControlRequest.Rewind(_, "1")) -> true
                                                     | _ -> false)


                                            do! notify (Notification.Session { session with head = None })


                                            let! refresh =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "changed history"
                                                    (function
                                                     | Request.ReadHistory(_, { view = HistoryReadView.Conversation _ }) ->
                                                         true
                                                     | _ -> false)


                                            do!
                                                notify (
                                                    Notification.History(
                                                        Request.id refresh,
                                                        HistoryReply.Conversation
                                                            { snapshot = Some 3L
                                                              messages = []
                                                              tasks = []
                                                              cursor = None }
                                                    )
                                                )

                                            // Await the committed picker before dismissing it; a queued reply is not a frame.
                                            let! _ = presentation.WaitForBounds("rewind:list", cancellation.Token)
                                            presentation.Push "\u001b"

                                            do! presentation.WaitForNoBounds("rewind:list", cancellation.Token)

                                            do! presentation.TabToRegion("composer", cancellation.Token)
                                            presentation.Push "\u0004"
                                            do! wait "Unconfirmed"

                                            Expect.isFalse
                                                running.IsCompleted
                                                "empty-composer exit preserves pending recovery"

                                            let! _ =
                                                presentation.WaitForBounds("notice:button:back", cancellation.Token)

                                            presentation.Push "\u001b"

                                            do! presentation.WaitForNoBounds("notice:button:back", cancellation.Token)

                                            do! presentation.TabToRegion("composer", cancellation.Token)
                                            presentation.Push "\u001b[27u\u001b[27u"
                                            do! wait "Confirm pending rewind"

                                            do! presentation.WaitForFocusedMetric("rewind:list", cancellation.Token)

                                            presentation.Push "\r"

                                            let! retried =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "confirm pending rewind"
                                                    (function
                                                     | Request.Control(_, ControlRequest.Rewind _) -> true
                                                     | _ -> false)


                                            Expect.equal
                                                retried
                                                rewind
                                                "normal prompt confirmation preserves the pending request identity and payload"

                                            do!
                                                notify (
                                                    Notification.Accepted(
                                                        Request.id rewind,
                                                        "session-id",
                                                        "rewind-record",
                                                        3L
                                                    )
                                                )


                                            do!
                                                presentation.WaitForEditorCursor(
                                                    "restored exact prompt".Length,
                                                    cancellation.Token
                                                )


                                            Expect.equal
                                                (presentation.FocusedEditor |> Option.map fst)
                                                (Some "restored exact prompt")
                                                "confirmation returns an editable draft"

                                            do!
                                                notify (
                                                    Notification.Session
                                                        { session with
                                                            state = SessionRunState.Running }
                                                )


                                            do! presentation.TabToRegion("conversation", cancellation.Token)

                                            presentation.Push "\u001b"

                                            do!
                                                presentation.WaitForFocusedMetric(
                                                    "composer:editor",
                                                    cancellation.Token
                                                )


                                            return
                                                Expect.equal
                                                    (presentation.FocusedEditor |> Option.map fst)
                                                    (Some "restored exact prompt")
                                                    "reading the conversation and returning preserves the draft"
                                        })
                                    (fun () ->
                                        task {
                                            cancellation.Cancel()
                                            return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        }))
                    }
                testCaseTask "standalone quit and shared quit agent bypass pending TUI admission"
                <| fun () ->
                    task {
                        for mode, command in [ HostMode.Standalone, "\u0010quit"; HostMode.Shared, "\u0010quit agent" ] do
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                            let release =
                                TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)

                            let connection =
                                { new IClientConnection with
                                    member _.Read token = peer.Connection.Read token
                                    member _.Reconnect token = peer.Connection.Reconnect token
                                    member _.Close() = peer.Connection.Close()

                                    member _.Send(request, token) =
                                        task {
                                            let! result = peer.Connection.Send(request, token)

                                            match request with
                                            | Request.Message _ -> do! release.Task.WaitAsync token
                                            | _ -> ()

                                            return result
                                        } }

                            let presentation = TestPresentation()

                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attach
                                    (fun _ -> Ok())
                                    "/tmp"
                                    "main"
                                    connection
                                    cancellation.Token

                            do!
                                (Galatea.TestSupport.withAsyncCleanup
                                    (fun () ->
                                        task {
                                            do!
                                                peer.Notify(
                                                    Notification.Host { instance = "test-host"; mode = mode },
                                                    cancellation.Token
                                                )


                                            presentation.Push "\u0010status\r"
                                            do! presentation.WaitFor("◂Status▸", cancellation.Token)

                                            Expect.isFalse
                                                (presentation.ScreenContains "Launch mode")
                                                "Status omits host mode"

                                            presentation.Push "\u001b"
                                            do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                            presentation.Push "pending message\r"

                                            let! awaited62 =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "held message"
                                                    (function
                                                     | Request.Message _ -> true
                                                     | _ -> false)

                                            awaited62 |> ignore
                                            presentation.Push(command + "\r")

                                            let! awaited63 =
                                                expectRequest
                                                    peer
                                                    peer
                                                    presentation
                                                    cancellation.Token
                                                    "immediate host shutdown"
                                                    (function
                                                     | Request.QuitAgent _ -> true
                                                     | _ -> false)

                                            awaited63 |> ignore

                                            return
                                                Expect.isFalse
                                                    release.Task.IsCompleted
                                                    "shutdown request bypassed the blocked message sender"
                                        })
                                    (fun () ->
                                        task {
                                            release.TrySetResult() |> ignore
                                            cancellation.Cancel()
                                            return! running.WaitAsync(TimeSpan.FromSeconds 5.)
                                        }))
                    }
                testCaseTask "editing a draft model in Settings keeps project reasoning inherited"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsWindows()) then
                            let directory =
                                Path.GetFullPath(
                                    Path.Combine(
                                        Path.GetTempPath(),
                                        "galatea-settings-work-" + Guid.NewGuid().ToString("N")
                                    )
                                )

                            Directory.CreateDirectory directory |> ignore
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                            try
                                let reader = peer
                                let writer = peer
                                let presentation = TestPresentation()

                                let running =
                                    TerminalClient.runWith
                                        presentation.Device
                                        presentation.Attach
                                        (fun _ -> Error "No graphical clipboard session is available.")
                                        directory
                                        "main"
                                        peer.Connection
                                        cancellation.Token

                                let projectSettings =
                                    HostJson.serialize
                                        {| version = "project-v1"
                                           effective = {| kind = "stub"; model = "echo" |}
                                           saved = {| kind = "stub"; model = "echo" |}
                                           project =
                                            {| workdir = directory
                                               model = "inherited-model"
                                               reasoning_effort = "high" |}
                                           model_choices = [| "echo"; "selected-model" |]
                                           reasoning_choices = [| "high" |]
                                           local = Map.empty<string, string> |}

                                let! initial =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "initial settings"
                                        (function
                                         | SettingsRequest _ -> true
                                         | _ -> false)


                                do! sendQuery writer "settings" (Request.id initial) projectSettings cancellation.Token

                                do! presentation.WaitFor("Message Galatea", cancellation.Token)
                                presentation.Push("\u0010settings\r")

                                let! settings =
                                    expectRequest reader writer presentation cancellation.Token "Settings" (function
                                        | SettingsRequest(_, body) when ClientJson.text "operation" body = "get" -> true
                                        | _ -> false)


                                do! sendQuery writer "settings" (Request.id settings) projectSettings cancellation.Token

                                do!
                                    Galatea.TestSupport.TestWait.Until(
                                        (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun (r: string) ->
                                                r.Contains "Reasoning effort" && r.Contains "high")),
                                        TimeSpan.FromSeconds 3.
                                    )
                                    |> fun t ->
                                        task {
                                            let! ok = t
                                            Expect.isTrue ok "Reasoning effort shows high"
                                        }

                                do! presentation.TabToMetric("settings:list:settings-fields", cancellation.Token)

                                presentation.Push("\r")
                                do! presentation.WaitFor("Edit · Model", cancellation.Token)

                                do!
                                    presentation.WaitForFocusedMetric(
                                        "settings:entry:session:model",
                                        cancellation.Token
                                    )

                                presentation.Push("\u001b[F")

                                do! presentation.WaitForEditorCursor("inherited-model".Length, cancellation.Token)


                                for _ in "inherited-model" do
                                    presentation.Push("\u007f")
                                    do! Task.Delay(20, cancellation.Token)

                                presentation.Push("selected-model")
                                do! presentation.WaitFor("selected-model", cancellation.Token)
                                presentation.Push("\r")

                                do!
                                    Galatea.TestSupport.TestWait.Until(
                                        (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun (r: string) ->
                                                r.Contains "Reasoning effort" && r.Contains "high")),
                                        TimeSpan.FromSeconds 3.
                                    )
                                    |> fun t ->
                                        task {
                                            let! ok = t
                                            Expect.isTrue ok "Reasoning effort retains high after model edit"
                                        }

                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                presentation.Push("first message\r")

                                let! submitted =
                                    expectRequest reader writer presentation cancellation.Token "first message" (function
                                        | Request.Message value when not value.context_only -> true
                                        | _ -> false)


                                match submitted with
                                | Request.Message value ->
                                    Expect.equal
                                        (Message.model value)
                                        (Some "selected-model")
                                        "the edited draft model is sent"

                                    Expect.isNone
                                        (Message.reasoningEffort value)
                                        "the inherited project effort is not sent as an explicit draft choice"
                                | _ -> failtest "Expected the first message."

                                cancellation.Cancel()

                                try
                                    do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                with
                                | :? OperationCanceledException -> ()
                                | :? TimeoutException -> failtest "Settings regression test client did not stop."
                            finally
                                cancellation.Cancel()

                                cancellation.Cancel()

                                if Directory.Exists directory then
                                    Directory.Delete(directory, true)
                    }

                testCaseTask "panel dismissal restores the exact control through resize and late replies"
                <| fun () ->
                    task {
                        if not (OperatingSystem.IsWindows()) then
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                            let prefDir =
                                Path.Combine(Path.GetTempPath(), "galatea-auto-prefs-" + Guid.NewGuid().ToString("N"))

                            Directory.CreateDirectory prefDir |> ignore
                            let prefPath = Path.Combine(prefDir, "tui.json")

                            match ClientPresentationFixture.writePreferences prefPath ClientPreferences.defaults with
                            | Ok() -> ()
                            | Error err -> failtestf "Failed to write auto preferences: %s" err

                            try
                                let reader = peer
                                let writer = peer
                                let connection = peer.Connection
                                let presentation = TestPresentation(background = (0xfauy, 0xf8uy, 0xf5uy))

                                let running =
                                    TerminalClient.runWithPreferences
                                        presentation.Device
                                        presentation.Attach
                                        (fun _ -> Ok())
                                        (Some prefPath)
                                        (Path.GetTempPath())
                                        "main"
                                        connection
                                        cancellation.Token

                                let! settings = (readRequest reader cancellation.Token)

                                do! sendQuery writer "settings" (Request.id settings) testSettings cancellation.Token

                                do! presentation.WaitFor("Demo mode · /config", cancellation.Token)
                                let! awaited85 = presentation.WaitForBounds("footer.details", cancellation.Token)
                                awaited85 |> ignore
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                do! presentation.WaitFor("echo", cancellation.Token)
                                let! footerBounds = presentation.WaitForBounds("footer.supporting", cancellation.Token)
                                Expect.isNone (presentation.Bounds "header.ribbon") "the top row has no chrome"
                                let! horizonBounds = presentation.WaitForBounds("composer:horizon", cancellation.Token)
                                let initialRows = presentation.Screen.Split('\n')
                                let footerY = footerBounds.Y
                                let horizonY = horizonBounds.Y
                                let footer = initialRows[footerY]
                                let horizon = initialRows[horizonY]

                                Expect.isFalse
                                    (presentation.ScreenContains "New session")
                                    "the draft needs no placeholder title"

                                Expect.isFalse (horizon.Contains "Idle") "ordinary draft omits routine execution state"
                                Expect.stringContains horizon "echo" "horizon shows the configured model"

                                let titleCell =
                                    presentation.Cell(footer.IndexOf("default", StringComparison.Ordinal), footerY)
                                    |> Option.get

                                Expect.equal
                                    titleCell.Background
                                    (Nullable())
                                    "the main surface preserves the terminal default background"

                                Expect.isTrue
                                    titleCell.Foreground.HasValue
                                    "light terminals give status text an explicit ink"

                                let titleInk = titleCell.Foreground.Value

                                Expect.isTrue
                                    (TerminalTheme.contrast
                                        (Rgb(titleInk.R, titleInk.G, titleInk.B))
                                        (Rgb(0xfauy, 0xf8uy, 0xf5uy))
                                     >= 4.5)
                                    "status text remains readable against the reported light terminal background"

                                let inputY = initialRows |> Array.findIndex (fun row -> row.StartsWith("┃ "))

                                Expect.isTrue
                                    (presentation.Bounds "composer:horizon"
                                     |> Option.exists (fun b -> b.Y = inputY - 1))
                                    "known terminal background keeps composer horizon above input"

                                Expect.equal footerY (inputY + 1) "supporting status begins directly below the composer"

                                for y = 0 to initialRows.Length - 1 do
                                    if abs (y - inputY) > 1 then
                                        for x = 0 to initialRows[y].Length - 1 do
                                            let cell = presentation.Cell(x, y) |> Option.get

                                            if awaited85.Contains(x, y) then
                                                Expect.isTrue
                                                    cell.Background.HasValue
                                                    (sprintf "pill button (%d,%d) uses an elevated surface" x y)
                                            else
                                                Expect.isFalse
                                                    cell.Background.HasValue
                                                    (sprintf
                                                        "chrome and empty space (%d,%d) retain the terminal background"
                                                        x
                                                        y)

                                Expect.equal
                                    presentation.TerminalCursor
                                    (Some(2, inputY))
                                    "the terminal cursor sits at the insertion point"

                                Expect.stringContains footer "default" "idle footer shows the permission mode"
                                Expect.isFalse (horizon.Contains "Menu") "horizon has no menu labels"
                                presentation.Push("draft")
                                do! presentation.WaitFor("draft", cancellation.Token)
                                presentation.Push("\u001b[D")
                                presentation.Push("\u001b[17~")
                                do! Task.Delay(80, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedRegion
                                    (Some "composer")
                                    "legacy F6 does not move to the next region"

                                presentation.Push("\u001b[21~")
                                do! Task.Delay(80, cancellation.Token)

                                Expect.isFalse
                                    (presentation.ScreenContains "Find action")
                                    "legacy F10 does not open actions"

                                Expect.equal
                                    presentation.FocusedRegion
                                    (Some "composer")
                                    "legacy F10 leaves focus in the composer"

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 4))
                                    "legacy function keys leave the draft and cursor unchanged"

                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                do! presentation.TabToRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 4))
                                    "Tab navigation preserves the draft and cursor"

                                presentation.Push("\u001b[H")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "Home moves to the start of the draft"

                                presentation.Push("\u0010Sessions")
                                do! presentation.WaitFor("▍ resume", cancellation.Token)

                                Expect.equal presentation.FocusedRegion (Some "omni") "omni-palette owns focus"

                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "Escape keeps draft untouched"

                                presentation.Push("\u0010Sessions\r")

                                let waitName expected =
                                    task {
                                        let deadline = DateTime.UtcNow.AddSeconds 3.

                                        try
                                            while presentation.FocusedNode |> Option.map _.MetricName <> Some expected do
                                                if DateTime.UtcNow >= deadline then
                                                    raise (OperationCanceledException())

                                                cancellation.Token.ThrowIfCancellationRequested()
                                                do! Task.Delay(20, cancellation.Token)

                                            return ()
                                        with :? OperationCanceledException ->
                                            return
                                                failtestf
                                                    "Expected focus %s, got %A in %A; client=%A %A. Screen: %s"
                                                    expected
                                                    (presentation.FocusedNode |> Option.map _.MetricName)
                                                    presentation.FocusedRegion
                                                    running.Status
                                                    running.Exception
                                                    presentation.Screen
                                    }

                                let! sessions =
                                    expectRequest reader writer presentation cancellation.Token "sessions" (function
                                        | Request.Sessions _ -> true
                                        | _ -> false)

                                do! presentation.WaitForFocusedRegion("panel", cancellation.Token)
                                presentation.Resize(120, 30)
                                do! Task.Delay(80, cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id sessions)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                do! Task.Delay(80, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "late reply does not redirect focus"

                                presentation.Push("\u001b[200~/Sessions\u001b[201~")
                                do! presentation.WaitForEditorCursor(9, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("/Sessionsdraft", 9))
                                    "pasted command remains in the composer before the draft"

                                do! Task.Delay(100, cancellation.Token)

                                Expect.equal peer.PendingRequests 0 "pasting a command does not send a request"

                                Expect.isFalse
                                    (presentation.ScreenContains "Enter run")
                                    "paste does not open omni-palette"

                                presentation.Push("\u001f")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "undo removes pasted literal slash text"

                                presentation.Push("\u0010Sessions\r")

                                let! narrowSessions =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "sessions at narrow width"
                                        (function
                                         | Request.Sessions _ -> true
                                         | _ -> false)

                                do! presentation.WaitForFocusedRegion("panel", cancellation.Token)
                                presentation.Resize(40, 16)
                                do! Task.Delay(80, cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "narrow dismissal restores the draft"

                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id narrowSessions)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                presentation.Resize(120, 30)
                                do! Task.Delay(80, cancellation.Token)

                                let backgroundBeforeRename =
                                    Array.init 30 (fun y ->
                                        Array.init 120 (fun x -> (presentation.Cell(x, y) |> Option.get).Background))

                                presentation.Push("\u0010Rename")
                                do! presentation.WaitFor("▍ rename", cancellation.Token)
                                presentation.Push("\r")
                                do! presentation.WaitFor("╭─ Title ─", cancellation.Token)
                                do! presentation.TabToMetric("rename:entry:title", cancellation.Token)

                                let inlineBounds () =
                                    let backBounds =
                                        presentation.Bounds "rename:button:back"
                                        |> Option.defaultWith (fun () ->
                                            failtestf "Rename form lacks Back button: %s" presentation.Screen)

                                    let submitBounds =
                                        presentation.Bounds "rename:button:rename"
                                        |> Option.defaultWith (fun () ->
                                            failtestf "Rename form lacks Rename button: %s" presentation.Screen)

                                    let rows = presentation.Screen.Split('\n')
                                    let first = backBounds.Y
                                    let last = submitBounds.Y

                                    { X = 0
                                      Y = first
                                      Width = rows[first].Length
                                      Height = last - first + 1 }

                                let compactBounds = inlineBounds ()

                                Expect.isLessThan
                                    compactBounds.Height
                                    10
                                    "a short form does not reserve a list-sized dialog"

                                Expect.isGreaterThan
                                    (presentation.FocusedNode |> Option.get).Bounds.Width
                                    50
                                    "short labels leave space for the value"

                                presentation.Resize(28, 12)
                                do! Task.Delay(100, cancellation.Token)

                                Expect.isGreaterThan
                                    (presentation.FocusedNode |> Option.get).Bounds.Width
                                    12
                                    "narrow form inputs retain most of the available width"

                                presentation.Push("kept title")
                                do! presentation.WaitFor("kept title", cancellation.Token)
                                presentation.Resize(120, 30)
                                do! Task.Delay(100, cancellation.Token)
                                let resizedBounds = inlineBounds ()
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "closing the inline Rename form restores the draft"

                                do! presentation.WaitForAbsent("Current Session:", cancellation.Token)

                                for y = resizedBounds.Y to resizedBounds.Y + resizedBounds.Height - 1 do
                                    for x = resizedBounds.X to resizedBounds.X + resizedBounds.Width - 1 do
                                        Expect.equal
                                            (presentation.Cell(x, y) |> Option.get).Background
                                            (backgroundBeforeRename[y][x])
                                            "closing the inline form restores the underlying background without residue"

                                presentation.Push("\u0010Search")
                                do! presentation.WaitFor("▍ search", cancellation.Token)
                                presentation.Push("\r")
                                do! presentation.WaitFor("Find in conversation", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)
                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u0010Help")
                                do! presentation.WaitFor("▍ help", cancellation.Token)
                                presentation.Push("\r")
                                do! presentation.WaitFor("Shortcuts", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("draft", 0))
                                    "panel navigation preserves the editor and cursor"

                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u001b[F\u001b[D")
                                do! waitName "composer:editor"
                                presentation.Push("X")
                                do! presentation.WaitFor("drafXt", cancellation.Token)
                                presentation.Push("\u001b[H")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)
                                presentation.Push("\u0010Sessions")
                                do! presentation.WaitFor("▍ resume", cancellation.Token)
                                presentation.Push("\r")

                                let! sessions =
                                    expectRequest reader writer presentation cancellation.Token "sessions" (function
                                        | Request.Sessions _ -> true
                                        | _ -> false)


                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id sessions)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                do! presentation.WaitFor("Resume chat", cancellation.Token)
                                do! presentation.WaitFor("Search…", cancellation.Token)
                                do! waitName "sessions:entry:session-query"

                                for hidden in [ "Directory (exact)"; "Alerts only"; "State: all"; "New session" ] do
                                    Expect.isFalse (presentation.ScreenContains hidden) ("Resume omits " + hidden)

                                presentation.Push("src/project\r")

                                let! filtered =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "filtered sessions"
                                        (function
                                         | Request.Sessions(_, query) ->
                                             query.query = Some "src/project" && query.directory.IsNone
                                         | _ -> false)

                                do!
                                    sendQuery
                                        writer
                                        "sessions"
                                        (Request.id filtered)
                                        "{\"entries\":[]}"
                                        cancellation.Token

                                do! waitName "sessions:entry:session-query"
                                presentation.Push("\u001b")
                                do! presentation.WaitForEditorCursor(0, cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.equal
                                    presentation.FocusedEditor
                                    (Some("drafXt", 0))
                                    "searching Sessions preserves the draft and cursor"

                                presentation.Push("\u0003")

                                while presentation.FocusedEditor <> Some("", 0) do
                                    do! Task.Delay(20, cancellation.Token)

                                presentation.Push("\u0003")
                                do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                            finally
                                cancellation.Cancel()

                                if Directory.Exists prefDir then
                                    Directory.Delete(prefDir, true)
                    }
                testCaseTask "keyboard workflow configures and inspects a conversation"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            let directory =
                                Path.Combine(Path.GetTempPath(), "galatea-work-" + Guid.NewGuid().ToString("N"))

                            Directory.CreateDirectory directory |> ignore
                            use peer = new ClientConnectionFixture()
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                            try
                                let reader = peer
                                let writer = peer
                                let presentation = TestPresentation()

                                let running =
                                    TerminalClient.runWith
                                        presentation.Device
                                        presentation.Attach
                                        (fun _ -> Error "No graphical clipboard session is available.")
                                        directory
                                        "main"
                                        peer.Connection
                                        cancellation.Token

                                let! initial =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "initial settings"
                                        (function
                                         | SettingsRequest _ -> true
                                         | _ -> false)


                                do! sendQuery writer "settings" (Request.id initial) testSettings cancellation.Token

                                do! presentation.WaitFor("Message Galatea", cancellation.Token)
                                presentation.Push("\u0010new session\r")
                                do! Task.Delay(100, cancellation.Token)
                                presentation.Push("\u0010model\r")

                                let! modelRequest =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "model settings"
                                        (function
                                         | SettingsRequest(_, body) when
                                             ClientJson.text "operation" body = "get"
                                             && (ClientJson.field "workdir" body |> Option.isNone)
                                             ->
                                             true
                                         | _ -> false)


                                do!
                                    sendQuery
                                        writer
                                        "settings"
                                        (Request.id modelRequest)
                                        testSettings
                                        cancellation.Token

                                let waitKvRow (key: string) (value: string) =
                                    Galatea.TestSupport.TestWait.Until(
                                        (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun r -> r.Contains key && r.Contains value)),
                                        TimeSpan.FromSeconds 3.
                                    )
                                    |> fun t ->
                                        task {
                                            let! ok = t

                                            if not ok then
                                                failtestf
                                                    "Expected KV row %A -> %A. Screen:\n%s"
                                                    key
                                                    value
                                                    presentation.Screen
                                        }

                                do! presentation.WaitFor("Select model · Draft · echo", cancellation.Token)
                                do! presentation.WaitFor("1. echo · ✓", cancellation.Token)

                                let focusByKeyboard target key =
                                    task {
                                        let mutable steps = 0

                                        while (presentation.FocusedNode |> Option.map _.MetricName) <> Some target
                                              && steps < 30 do
                                            presentation.Push(key)
                                            do! Task.Delay(30, cancellation.Token)
                                            steps <- steps + 1

                                        return
                                            Expect.equal
                                                (presentation.FocusedNode |> Option.map _.MetricName)
                                                (Some target)
                                                (sprintf
                                                    "keyboard can focus %s; bounds=%A"
                                                    target
                                                    presentation.FocusBounds)
                                    }

                                do! presentation.WaitForFocusedMetric("model-picker:list", cancellation.Token)
                                presentation.Push("\u001b[B\r")
                                do! presentation.WaitForAbsent("Select model", cancellation.Token)

                                let! saved =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "model defaults"
                                        (function
                                         | Request.Settings(_, SettingsRequest.SetDefaults("v1", edits)) ->
                                             edits = [ SettingEdit.Model(Some "review-model")
                                                       SettingEdit.ReasoningEffort None ]
                                         | _ -> false)

                                do! sendQuery writer "settings" (Request.id saved) testSettings cancellation.Token
                                presentation.Push("summarize the note\r")

                                let! submitted =
                                    expectRequest reader writer presentation cancellation.Token "new message" (function
                                        | Request.Message value when not value.context_only -> true
                                        | _ -> false)


                                let message =
                                    match submitted with
                                    | Request.Message value -> value
                                    | _ -> failtest "Expected message."

                                Expect.equal message.text "summarize the note" "composer sends the draft"

                                Expect.equal
                                    (Message.model message)
                                    (Some "review-model")
                                    "selected draft model is sent"

                                Expect.equal
                                    (Message.workdir message)
                                    (Some directory)
                                    "the launch directory is sent with the first message"

                                Expect.notEqual
                                    (Message.selector message)
                                    (Some "main")
                                    "New conversation uses a fresh selector"

                                do!
                                    (send
                                        writer
                                        (Notification.Accepted(message.id, "session-id", "input-id", 1L))
                                        cancellation.Token)


                                let session =
                                    { session = "session-id"
                                      selector = (Message.selector message).Value
                                      title = None
                                      preview = ""
                                      parent = None
                                      state = SessionRunState.Idle
                                      stepping = false
                                      binding =
                                        { model = "review-model"
                                          reasoning_effort = None
                                          workdir = directory
                                          tools = []
                                          permission_mode = SessionPermissionMode.Default }
                                      question = None
                                      root = "session-id"
                                      head = None
                                      budget_limit = None
                                      instance = "fixture"
                                      tokens_charged = 0L
                                      owner_host = None
                                      context =
                                        { estimated_tokens = None
                                          window_tokens = 10000L } }

                                do! (send writer (Notification.Session session) cancellation.Token)

                                do!
                                    (send
                                        writer
                                        (HistoryResponseFixtures.reply "session-id" "reply-call" 2L "review answer")
                                        cancellation.Token)

                                do! presentation.WaitFor("review answer", cancellation.Token)
                                presentation.Push("\u0010search\r")
                                do! presentation.WaitFor("Find in conversation", cancellation.Token)
                                presentation.Push("review\r")

                                let! searchHistory =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "conversation search"
                                        (function
                                         | HistoryRequest(_, body) when ClientJson.text "query" body = "review" -> true
                                         | _ -> false)


                                match searchHistory with
                                | HistoryRequest(_, body) ->
                                    Expect.equal
                                        (ClientJson.text "session_id" body)
                                        "session-id"
                                        "search targets selected conversation"
                                | _ -> failtest "Expected conversation search."

                                do!
                                    sendQuery
                                        writer
                                        "history"
                                        (Request.id searchHistory)
                                        """{"entries":[{"id":"stream:reply-call","text":"review answer"}]}"""
                                        cancellation.Token

                                do! presentation.WaitFor("Assistant · review answer", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitFor("Type to filter", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("Find in conversation", cancellation.Token)

                                presentation.Push("\u0010copy\r")

                                // The stored reply is exact, so copying needs no further read.
                                do!
                                    presentation.WaitFor(
                                        "No graphical clipboard session is available.",
                                        cancellation.Token
                                    )

                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u0010model\r")

                                let! reopenedModel =
                                    expectRequest
                                        reader
                                        writer
                                        presentation
                                        cancellation.Token
                                        "reopened model settings"
                                        (function
                                         | SettingsRequest(_, body) when
                                             ClientJson.text "operation" body = "get"
                                             && (ClientJson.field "workdir" body |> Option.isNone)
                                             ->
                                             true
                                         | _ -> false)


                                do!
                                    sendQuery
                                        writer
                                        "settings"
                                        (Request.id reopenedModel)
                                        testSettings
                                        cancellation.Token


                                do! presentation.WaitFor("Select model · Session · review-model", cancellation.Token)

                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("Select model", cancellation.Token)
                                presentation.Push("!")
                                do! presentation.WaitFor("! Shell", cancellation.Token)

                                let waitLocalText expected =
                                    task {
                                        let deadline = DateTime.UtcNow.AddSeconds 3.

                                        while presentation.FocusedEditor |> Option.map fst <> Some expected do
                                            if DateTime.UtcNow >= deadline then
                                                failtestf
                                                    "Expected local command %A, got %A. Screen: %s"
                                                    expected
                                                    presentation.FocusedEditor
                                                    presentation.Screen

                                            cancellation.Token.ThrowIfCancellationRequested()
                                            do! Task.Delay(20, cancellation.Token)

                                        return ()
                                    }

                                do! waitLocalText ""
                                presentation.Push("pending-local-command")
                                do! waitLocalText "pending-local-command"
                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("! Shell", cancellation.Token)
                                presentation.Push("!")
                                do! presentation.WaitFor("! Shell", cancellation.Token)
                                do! waitLocalText "pending-local-command"
                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("! Shell", cancellation.Token)

                                let child =
                                    { session with
                                        session = "child-id"
                                        selector = "child"
                                        title = Some "Child analysis"
                                        parent = Some "session-id" }

                                do! (send writer (Notification.Session child) cancellation.Token)
                                presentation.Push("\u0010sessions\r")

                                let! sessionList =
                                    expectRequest reader writer presentation cancellation.Token "session list" (function
                                        | Request.Sessions _ -> true
                                        | _ -> false)


                                match sessionList with
                                | Request.Sessions(_, body) ->
                                    Expect.equal
                                        body.query
                                        (Some "")
                                        "Sessions starts unfiltered after conversation search"
                                | _ -> failtest "Expected Sessions query."

                                let sessionsBody =
                                    HostJson.serialize
                                        {| entries =
                                            [| {| session = "session-id"
                                                  selector = (Message.selector message).Value
                                                  title = "Root analysis"
                                                  preview = ""
                                                  parent = ""
                                                  state = "idle"
                                                  activity = "Idle"
                                                  priority = 2
                                                  last_activity = 2
                                                  binding = {| workdir = directory |} |}
                                               {| session = "child-id"
                                                  selector = "child"
                                                  title = "Child analysis"
                                                  preview = ""
                                                  parent = "session-id"
                                                  state = "idle"
                                                  activity = "Idle"
                                                  priority = 2
                                                  last_activity = 3
                                                  binding = {| workdir = directory |} |} |]
                                           cursor = "" |}

                                do! sendQuery writer "sessions" (Request.id sessionList) sessionsBody cancellation.Token

                                do! presentation.WaitFor("╭─ Search… ─", cancellation.Token)

                                Expect.isFalse
                                    (presentation.ScreenContains "⌕ review"
                                     || presentation.ScreenContains "⌕  review")
                                    "conversation search does not filter the Sessions list"

                                do! presentation.WaitFor("Show children", cancellation.Token)
                                do! focusByKeyboard "sessions:button:toggle-children" "\t"
                                presentation.Push("\r")
                                do! presentation.WaitFor("Child analysis · Idle", cancellation.Token)
                                do! focusByKeyboard "sessions:list" "\t"
                                presentation.Push("\u001b[B")
                                do! Task.Delay(20, cancellation.Token)
                                presentation.Push("\r")

                                let! childHistory =
                                    expectRequest reader writer presentation cancellation.Token "child history" (function
                                        | HistoryRequest(_, body) when ClientJson.text "session_id" body = "child-id" ->
                                            true
                                        | _ -> false)


                                do!
                                    sendQuery
                                        writer
                                        "history"
                                        (Request.id childHistory)
                                        """{"entries":[]}"""
                                        cancellation.Token

                                do! presentation.WaitFor("Child analysis", cancellation.Token)
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                Expect.isFalse
                                    (presentation.ScreenContains "Describe what you want to do.")
                                    "an existing empty Session does not display new-conversation guidance"

                                presentation.Push("\u0010status\r")

                                do! waitKvRow "Title" "Child analysis"
                                do! waitKvRow "Session" "child-id"
                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("◂Status▸", cancellation.Token)
                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token)

                                do!
                                    send
                                        writer
                                        (Notification.Message(
                                            HistoryResponseFixtures.assistant
                                                "child-id"
                                                "a1"
                                                None
                                                4L
                                                ""
                                                [ HistoryResponseFixtures.call
                                                      "tool-call"
                                                      "demo.inspect"
                                                      "inspection argument marker" ]
                                        ))
                                        cancellation.Token

                                do!
                                    send
                                        writer
                                        (Notification.Task(
                                            HistoryResponseFixtures.task
                                                "child-id"
                                                "t1"
                                                "tool-call"
                                                "demo.inspect"
                                                TaskRunState.Running
                                        ))
                                        cancellation.Token

                                do! presentation.WaitFor("demo.inspect", cancellation.Token)
                                do! presentation.TabToRegion("conversation", cancellation.Token)
                                presentation.Push("\r")

                                // Expanding a call shows its stored outcome; it needs no further read.
                                do! presentation.WaitFor("No output is available yet.", cancellation.Token)


                                Expect.isFalse
                                    (presentation.ScreenContains "inspection argument marker")
                                    "ordinary tool expansion prioritizes the outcome"

                                let clickTextButton button (label: string) =
                                    let rows = presentation.Screen.Split('\n')

                                    let row =
                                        rows
                                        |> Array.tryFindIndex (fun line ->
                                            line.Contains(label, StringComparison.Ordinal))
                                        |> Option.defaultWith (fun () ->
                                            failtestf "Missing %s. Screen: %s" label presentation.Screen)

                                    let column = rows[row].IndexOf(label, StringComparison.Ordinal)

                                    presentation.Push(
                                        sprintf
                                            "\u001b[<%d;%d;%dM\u001b[<%d;%d;%dm"
                                            button
                                            (column + 1)
                                            (row + 1)
                                            button
                                            (column + 1)
                                            (row + 1)
                                    )

                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u0010message actions\r")
                                do! presentation.WaitFor("Copy displayed output", cancellation.Token)
                                clickTextButton 0 "Details"
                                do! presentation.WaitFor("Copy exact arguments", cancellation.Token)
                                do! presentation.WaitFor("inspection argument marker", cancellation.Token)

                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("Copy exact arguments", cancellation.Token)

                                do! presentation.WaitFor("Expand or collapse", cancellation.Token)
                                presentation.Push("\u001b")
                                do! presentation.WaitForAbsent("Expand or collapse", cancellation.Token)

                                do! presentation.TabToRegion("composer", cancellation.Token)
                                presentation.Push("\u0004")

                                try
                                    do! running.WaitAsync(TimeSpan.FromSeconds 3.)
                                with :? TimeoutException ->
                                    cancellation.Cancel()

                                    failtestf
                                        "Ctrl+D did not exit the empty child composer. Screen: %s"
                                        presentation.Screen
                            finally
                                cancellation.Cancel()

                                if Directory.Exists directory then
                                    Directory.Delete directory
                    } ] ]
