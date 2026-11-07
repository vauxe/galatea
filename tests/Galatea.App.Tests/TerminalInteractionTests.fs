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
            let deadline = DateTime.UtcNow.AddSeconds 5.
            let mutable bounds = this.Bounds key

            while bounds.IsNone do
                if DateTime.UtcNow >= deadline then
                    failtestf "Expected control %s. Screen:\n%s" key this.Screen

                do! Task.Delay(20, cancellation)
                bounds <- this.Bounds key

            return bounds.Value
        }

    member this.WaitForNoBounds(key: string, cancellation: CancellationToken) =
        task {
            let deadline = DateTime.UtcNow.AddSeconds 5.

            while (this.Bounds key).IsSome do
                if DateTime.UtcNow >= deadline then
                    failtestf "Expected control %s to disappear. Screen:\n%s" key this.Screen

                do! Task.Delay(20, cancellation)
        }

    member this.FocusBounds =
        this.FocusedNode
        |> Option.map (fun node -> sprintf "%s %A" node.MetricName node.Bounds)
        |> Option.toList

    member this.WaitForFocusedMetric(expected: string, cancellation: CancellationToken) =
        task {
            let deadline = DateTime.UtcNow.AddSeconds 5.

            while (this.FocusedNode |> Option.map _.MetricName) <> Some expected do
                if DateTime.UtcNow >= deadline then
                    failtestf "Expected focused control %s, got %A. Screen:\n%s" expected this.FocusBounds this.Screen

                do! Task.Delay(20, cancellation)
        }

    member this.WaitForFocusedRegion(expected: string, cancellation: CancellationToken) =
        task {
            let deadline = DateTime.UtcNow.AddSeconds 5.

            while this.FocusedRegion <> Some expected do
                if DateTime.UtcNow >= deadline then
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
        let deadline = DateTime.UtcNow.AddSeconds 5.

        let waitForFocusChange previous =
            while (this.FocusedNode |> Option.map _.MetricName) = previous
                  && DateTime.UtcNow < deadline do
                Task.Delay(1, cancellation).GetAwaiter().GetResult()

        // Wait for initial focus, then acknowledge each Tab before sending another.
        waitForFocusChange None

        let mutable steps = 0
        let mutable focused = current ()

        while focused <> Some expected && steps < 64 && DateTime.UtcNow < deadline do
            cancellation.ThrowIfCancellationRequested()
            let previous = this.FocusedNode |> Option.map _.MetricName
            this.Push("\t")
            waitForFocusChange previous
            steps <- steps + 1
            focused <- current ()

        Expect.equal focused (Some expected) (sprintf "Tab reaches %s after %d steps" expected steps)

    member this.TabToRegion(expected: string, cancellation: CancellationToken) =
        this.TabTo(expected, (fun () -> this.FocusedRegion), cancellation)

    member this.TabToMetric(expected: string, cancellation: CancellationToken) =
        this.TabTo(expected, (fun () -> this.FocusedNode |> Option.map _.MetricName), cancellation)

    member this.WaitForEditorCursor(expected: int, cancellation: CancellationToken) =
        let deadline = DateTime.UtcNow.AddSeconds 3.

        while (this.FocusedEditor |> Option.map snd) <> Some expected do
            if DateTime.UtcNow >= deadline then
                failtestf "Expected editor cursor %d, got %A. Screen:\n%s" expected this.FocusedEditor this.Screen

            cancellation.ThrowIfCancellationRequested()
            Task.Delay(20, cancellation).GetAwaiter().GetResult()

    member this.WaitFor(value: string, cancellation: CancellationToken) =
        task {
            let deadline = DateTime.UtcNow.AddSeconds 5.

            try
                while not (this.ScreenContains value) do
                    if DateTime.UtcNow >= deadline then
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
            let deadline = DateTime.UtcNow.AddSeconds 5.

            while this.ScreenContains value do
                if DateTime.UtcNow >= deadline then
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
    app.Stop()

    if not (running.Wait(TimeSpan.FromSeconds 5.)) then
        failtest "The terminal view did not stop within five seconds."

let private readRequest (reader: ClientConnectionFixture) cancellation = reader.ReadRequest cancellation

let private send (writer: ClientConnectionFixture) notification cancellation =
    writer.Notify(notification, cancellation)

let private sendQuery (writer: ClientConnectionFixture) kind id (json: string) cancellation =
    use value = JsonDocument.Parse json

    send
        writer
        ((if kind = "settings" && not (value.RootElement.TryGetProperty("entries") |> fst) then
              Notification.Settings(id, SettingsFixtures.snapshot value.RootElement)
          elif kind = "workspace" then
              WorkspaceResponseFixtures.forRequest id None value.RootElement
          else
              (if kind = "history" then
                   HistoryResponseFixtures.notification (id, value.RootElement)
               else
                   QueryResponseFixtures.notification (kind, id, value.RootElement))))
        cancellation
    |> fun work -> work.GetAwaiter().GetResult()

let private testSettings =
    """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo","review-model"],"reasoning_choices":[],"local":{"saved_enabled":true}}"""

let private expectRequest
    (reader: ClientConnectionFixture)
    (writer: ClientConnectionFixture)
    (presentation: TestPresentation)
    cancellation
    expected
    accept
    =
    let rec loop () =
        let request =
            try
                readRequest reader cancellation |> fun work -> work.GetAwaiter().GetResult()
            with :? OperationCanceledException ->
                failtestf "Expected %s. Screen: %s" expected presentation.Screen

        if accept request then
            request
        else
            match request with
            | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                sendQuery writer "settings" id testSettings cancellation

                loop ()
            | HistoryRequest(id, _) ->
                sendQuery writer "history" id """{"entries":[],"cursor":null}""" cancellation
                loop ()
            | other -> failtestf "Expected %s, got %A. Screen: %s" expected other presentation.Screen

    loop ()

let private completionTests =
    testList
        "unit"
        [ testCase "completion transitions preserve the previous snapshot"
          <| fun _ ->
              let original =
                  CommandCompletion()
                      .Update(
                          "/",
                          1,
                          [ { command = "help"
                              name = "Help"
                              description = "Help"
                              disabledReason = None
                              run = ignore } ]
                      )

              let dismissed = original.Dismiss()
              Expect.isTrue original.Visible "dismissing returns a replacement without changing the original"
              Expect.isFalse dismissed.Visible "the replacement records dismissal"

              Expect.isFalse
                  ((dismissed.TextChanged("/help").Dismiss()).Visible)
                  "subsequent transitions are independent values"
          testCase "dismissed completion stays hidden while command token is unchanged"
          <| fun _ ->
              let mutable completion = CommandCompletion()

              let choices =
                  [ { command = "sessions"
                      name = "Sessions"
                      description = "Sessions"
                      disabledReason = None
                      run = fun () -> () } ]

              completion <- completion.Update("/sessions", 9, choices)
              Expect.isTrue completion.Visible "slash text offers candidates"
              completion <- completion.Dismiss()
              completion <- completion.Update("/sessions", 3, choices)
              Expect.isFalse completion.Visible "moving inside unchanged text does not reopen candidates"
              completion <- completion.Update("/sessions", 9, choices)
              Expect.isFalse completion.Visible "returning to the original cursor still leaves candidates hidden"
              completion <- completion.TextChanged("/sessions draft")
              completion <- completion.Update("/sessions draft", 9, choices)
              Expect.isFalse completion.Visible "editing command arguments keeps the same token dismissed"
              completion <- completion.TextChanged("/sessionsx draft")
              completion <- completion.Update("/sessionsx draft", 10, choices)
              Expect.isTrue completion.Visible "editing the command token reopens candidates"
          testCase "completion reopens when rapid edits restore the previous text before rendering"
          <| fun _ ->
              let mutable completion = CommandCompletion()

              let choices =
                  [ { command = "sessions"
                      name = "Sessions"
                      description = "Sessions"
                      disabledReason = None
                      run = fun () -> () } ]

              completion <- completion.Update("/sessions", 9, choices)
              completion <- completion.Dismiss()
              completion <- completion.TextChanged("/sessionsx")
              completion <- completion.TextChanged("/sessions")
              completion <- completion.Update("/sessions", 9, choices)
              Expect.isTrue completion.Visible "editing and restoring slash text reopens candidates"
          testCase "completion keeps the selected command when choices reorder"
          <| fun _ ->
              let mutable completion = CommandCompletion()

              let choice command =
                  { command = command
                    name = command
                    description = command
                    disabledReason = None
                    run = fun () -> () }

              completion <- completion.Update("/", 1, [ choice "new"; choice "sessions"; choice "settings" ])
              completion <- completion.Move 1
              Expect.equal (completion.Selected |> Option.map _.command) (Some "sessions") "Down selects Sessions"
              completion <- completion.Update("/", 1, [ choice "settings"; choice "new"; choice "sessions" ])
              Expect.equal (completion.Selected |> Option.map _.command) (Some "sessions") "reorder retains selection"
              completion <- completion.Update("/", 1, [ choice "settings"; choice "new" ])

              Expect.equal
                  (completion.Selected |> Option.map _.command)
                  (Some "settings")
                  "removed choice resets selection"
          testCase "completion finds actions by name, command, and description"
          <| fun _ ->
              let mutable completion = CommandCompletion()

              let choices =
                  [ { command = "clear"
                      name = "New session"
                      description = "Open a conversation"
                      disabledReason = None
                      run = ignore } ]

              for query in [ "/SESSION"; "/clear"; "/conversation" ] do
                  completion <- completion.Update(query, query.Length, choices)
                  Expect.equal (completion.Selected |> Option.map _.command) (Some "clear") query

          testCase "new conversations have one command with an explicit purpose"
          <| fun _ ->
              let commands =
                  ClientCommands.registry
                  |> List.filter (fun entry ->
                      match entry.action with
                      | ClientAction.NewSession _ -> true
                      | _ -> false)

              Expect.equal commands.Length 1 "one action in the menu"
              Expect.equal commands.Head.slash (Some "/clear") "one direct command"
              Expect.isNone (ClientCommands.parse "/new") "no duplicate spelling"
              Expect.stringContains commands.Head.purpose "new conversation" "the purpose explains the action"
              Expect.stringContains commands.Head.purpose "keep history" "the purpose explains retention"
              let help = TerminalHelp.content ClientPreferences.defaults
              Expect.stringContains help "/clear" "help uses the current command"
              Expect.isFalse (help.Contains "/new") "help does not advertise the removed command"

          testCase "help shows effective bindings and contextual actions"
          <| fun _ ->
              let preferences =
                  { ClientPreferences.defaults with
                      bindings =
                          ClientPreferences.defaults.bindings
                          |> Map.add KeyActionId.ComposerSend [ "Ctrl+S" ]
                          |> Map.add KeyActionId.ComposerInterrupt [ "Ctrl+X" ]
                          |> Map.add KeyActionId.PanelNextControl [ "Ctrl+N" ] }

              let help = TerminalHelp.content preferences
              Expect.stringContains help "Send or execute: Ctrl+S" "send uses the configured chord"
              Expect.stringContains help "Interrupt, clear input, or quit: Ctrl+X" "interrupt uses the configured chord"
              Expect.stringContains help "Next control: Ctrl+N" "the action list uses effective bindings"
              Expect.stringContains help "pending interruption keep the draft" "pending cancel is explained"
              Expect.stringContains help "unsent reference remains" "reference draft prevents contextual exit"
              Expect.stringContains help "Up/Down browse inputs" "composer history is explained"
              Expect.isFalse (help.Contains "Send or execute: Enter") "default send chord is not shown as active" ]

let tests =
    testList
        "terminal interaction"
        [ completionTests
          testList
              "integration"
              [ testCaseOnDedicatedThread "control bounds wait for layout after screen text becomes visible"
                <| fun () ->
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

                    try
                        Expect.isTrue (written.Wait(TimeSpan.FromSeconds 5.)) "frame bytes reach the screen"
                        presentation.WaitFor("VISIBLE", cancellation.Token).GetAwaiter().GetResult()
                        Expect.isNone (presentation.Bounds "control") "visible bytes precede layout commit"
                        let bounds = presentation.WaitForBounds("control", cancellation.Token)
                        Expect.isFalse bounds.IsCompleted "the bounds waiter does not accept screen text alone"
                        release.Set()
                        let committed = bounds.GetAwaiter().GetResult()
                        Expect.isGreaterThan committed.Width 0 "the committed control has usable bounds"

                        Expect.equal
                            (presentation.Bounds "control")
                            (Some committed)
                            "the waiter returns committed bounds"
                    finally
                        release.Set()
                        stopView app running

                testCaseOnDedicatedThread "double Escape previews turns and Enter restores the selected prompt"
                <| fun () ->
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
                            peer.Notify(value, cancellation.Token).GetAwaiter().GetResult()

                        let wait text =
                            presentation.WaitFor(text, cancellation.Token).GetAwaiter().GetResult()

                        try
                            let session =
                                { session = "session-id"
                                  selector = "main"
                                  title = None
                                  preview = ""
                                  parent = None
                                  state = SessionRunState.Idle
                                  goal = None
                                  binding =
                                    { model = "echo"
                                      reasoning_effort = None
                                      workdir = Path.GetTempPath()
                                      tools = [] }
                                  question = None
                                  budget_owner = "session-id"
                                  budget_limit = None
                                  balance = None
                                  instance = "fixture"
                                  revision = 0L
                                  history_position = 2L
                                  path_position = 0L
                                  active_calls = []
                                  tokens_charged = 0L
                                  blocked_calls = []
                                  running_calls = 0
                                  context =
                                    { estimated_tokens = None
                                      window_tokens = 10000L } }

                            notify (Notification.Session session)

                            let history =
                                expectRequest peer peer presentation cancellation.Token "history" (function
                                    | Request.ReadHistory(_, { view = HistoryReadView.Conversation _ }) -> true
                                    | _ -> false)

                            let item position text =
                                { id = "input:" + string position
                                  record = Some(RecordId.create (string position))
                                  session = "session-id"
                                  sequence = position
                                  recorded_at_ms = position
                                  kind = ItemKind.User
                                  label = "You"
                                  tool = None
                                  text = Some text
                                  state = Some ItemState.Complete
                                  call = None
                                  turn = None
                                  source = Some "user"
                                  parts = []
                                  part_count = 0
                                  arguments = None
                                  metadata = Some(JsonSerializer.SerializeToElement {| starts_turn = true |})
                                  availability = ContentAvailability.Exact }

                            notify (
                                Notification.History(
                                    Request.id history,
                                    HistoryReply.Conversation
                                        { snapshot = Some 2L
                                          entries = [ item 2L "latest prompt"; item 1L "older prompt" ]
                                          cursor = None }
                                )
                            )

                            wait "latest prompt"

                            notify (
                                Notification.Session
                                    { session with
                                        revision = 1L
                                        state = SessionRunState.Running
                                        running_calls = 1 }
                            )

                            wait "Interrupt"
                            presentation.Push "keep this draft"
                            presentation.WaitForEditorCursor("keep this draft".Length, cancellation.Token)
                            presentation.TabToRegion("conversation", cancellation.Token)
                            presentation.Push "\u001b"
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push "\u001b"

                            let stop =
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

                            notify (Notification.Accepted(Request.id stop, "session-id", "stop-record", 2L))

                            notify (
                                Notification.Session
                                    { session with
                                        revision = 2L
                                        state = SessionRunState.Stopped }
                            )

                            presentation.WaitForAbsent("Interrupt", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push "\u0015"
                            presentation.WaitForEditorCursor(0, cancellation.Token)
                            presentation.Push "\u001b"
                            wait "again"
                            presentation.Push "\u001b"
                            wait "Select a prompt"
                            presentation.Push "\u001b"
                            presentation.WaitForAbsent("Select a prompt", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push "\u001b"
                            wait "again"
                            presentation.Push "\u001b"
                            wait "Select a prompt"
                            presentation.Push "\u001b[D\r"

                            let read =
                                expectRequest peer peer presentation cancellation.Token "original input" (function
                                    | Request.ReadHistory(_, { view = HistoryReadView.InputDraft _ }) -> true
                                    | _ -> false)

                            match read with
                            | Request.ReadHistory(_, { view = HistoryReadView.InputDraft input }) ->
                                Expect.equal input.value "1" "Left selects the older turn"
                            | _ -> failtest "expected input read"

                            notify (
                                Notification.History(
                                    Request.id read,
                                    HistoryReply.InputDraft
                                        { input = "1"
                                          text = "restored exact prompt"
                                          references =
                                            [ WorkspaceResponseFixtures.captured "original" "notes.txt" "source" ] }
                                )
                            )

                            let rewind =
                                expectRequest peer peer presentation cancellation.Token "rewind" (function
                                    | Request.Control(_, ControlRequest.Rewind(_, "1")) -> true
                                    | _ -> false)

                            notify (
                                Notification.Session
                                    { session with
                                        history_position = 3L
                                        path_position = 3L
                                        revision = 3L }
                            )

                            let refresh =
                                expectRequest peer peer presentation cancellation.Token "changed history" (function
                                    | Request.ReadHistory(_, { view = HistoryReadView.Conversation _ }) -> true
                                    | _ -> false)

                            notify (
                                Notification.History(
                                    Request.id refresh,
                                    HistoryReply.Conversation
                                        { snapshot = Some 3L
                                          entries = []
                                          cursor = None }
                                )
                            )

                            presentation.Push "\u001b"
                            presentation.WaitForNoBounds("rewind:list", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push "\u0004"
                            wait "Unconfirmed"
                            Expect.isFalse running.IsCompleted "empty-composer exit preserves pending recovery"
                            presentation.Push "\u001b"

                            presentation
                                .WaitForNoBounds("notice:button:Back", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push "\u001b"
                            wait "again"
                            presentation.Push "\u001b"
                            wait "Confirm the pending"

                            presentation
                                .WaitForFocusedMetric("rewind:list", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push "\r"

                            let retried =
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

                            notify (Notification.Accepted(Request.id rewind, "session-id", "rewind-record", 3L))
                            presentation.WaitForEditorCursor("restored exact prompt".Length, cancellation.Token)

                            Expect.equal
                                (presentation.FocusedEditor |> Option.map fst)
                                (Some "restored exact prompt")
                                "confirmation returns an editable draft"

                            notify (
                                Notification.Session
                                    { session with
                                        revision = 4L
                                        history_position = 3L
                                        path_position = 3L
                                        state = SessionRunState.Running
                                        running_calls = 1 }
                            )

                            presentation.TabToMetric("composer.references", cancellation.Token)
                            presentation.Push "\u001b"
                            presentation.WaitForFocusedMetric("composer", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                (presentation.FocusedEditor |> Option.map fst)
                                (Some "restored exact prompt")
                                "leaving an attachment control preserves the draft"
                        finally
                            cancellation.Cancel()
                            running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                testCaseOnDedicatedThread "standalone quit and shared quit agent bypass pending TUI admission"
                <| fun () ->
                    for mode, command in [ HostMode.Standalone, "/quit"; HostMode.Shared, "/quit-agent" ] do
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

                        try
                            peer
                                .Notify(Notification.Host { instance = "test-host"; mode = mode }, cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            let label =
                                if mode = HostMode.Standalone then
                                    "Standalone"
                                else
                                    "Shared"

                            presentation.WaitFor(label, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push "pending message\r"

                            expectRequest peer peer presentation cancellation.Token "held message" (function
                                | Request.Message _ -> true
                                | _ -> false)
                            |> ignore

                            presentation.Push(command + "\r")

                            expectRequest peer peer presentation cancellation.Token "immediate host shutdown" (function
                                | Request.QuitAgent _ -> true
                                | _ -> false)
                            |> ignore

                            Expect.isFalse
                                release.Task.IsCompleted
                                "shutdown request bypassed the blocked message sender"
                        finally
                            release.TrySetResult() |> ignore
                            cancellation.Cancel()
                            running.WaitAsync(TimeSpan.FromSeconds 5.).GetAwaiter().GetResult()
                testCaseOnDedicatedThread "editing a draft model in Settings keeps project reasoning inherited"
                <| fun _ ->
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
                                JsonSerializer.Serialize
                                    {| version = "project-v1"
                                       effective = {| kind = "stub"; model = "echo" |}
                                       saved = {| kind = "stub"; model = "echo" |}
                                       project =
                                        {| workdir = directory
                                           model = "inherited-model"
                                           reasoning_effort = "high" |}
                                       model_choices = [| "echo"; "selected-model" |]
                                       reasoning_choices = [| "high" |]
                                       local = {| saved_enabled = true |} |}

                            let initial =
                                expectRequest reader writer presentation cancellation.Token "initial settings" (function
                                    | SettingsRequest _ -> true
                                    | _ -> false)

                            sendQuery writer "settings" (Request.id initial) projectSettings cancellation.Token

                            presentation.WaitFor("Message Galatea", cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("/settings\r")

                            let settings =
                                expectRequest reader writer presentation cancellation.Token "Settings" (function
                                    | SettingsRequest(_, body) when ClientJson.text "operation" body = "get" -> true
                                    | _ -> false)

                            sendQuery writer "settings" (Request.id settings) projectSettings cancellation.Token
                            presentation.WaitFor("reasoning_effort · high", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToMetric("settings:list:settings-fields", cancellation.Token)
                            presentation.Push("\r")
                            presentation.WaitFor("Model choices", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToMetric("settings:entry:model", cancellation.Token)
                            presentation.Push("\u001b[F")
                            presentation.WaitForEditorCursor("inherited-model".Length, cancellation.Token)

                            for _ in "inherited-model" do
                                presentation.Push("\u007f")
                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("selected-model")
                            presentation.WaitFor("selected-model", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToMetric("settings:button:Apply", cancellation.Token)
                            presentation.Push("\r")
                            presentation.WaitFor("reasoning_effort · high", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("first message\r")

                            let submitted =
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
                                running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                            with
                            | :? OperationCanceledException -> ()
                            | :? TimeoutException -> failtest "Settings regression test client did not stop."
                        finally
                            cancellation.Cancel()

                            cancellation.Cancel()

                            if Directory.Exists directory then
                                Directory.Delete(directory, true)

                testCaseOnDedicatedThread "panel dismissal restores the exact control through resize and late replies"
                <| fun _ ->
                    if not (OperatingSystem.IsWindows()) then
                        use peer = new ClientConnectionFixture()
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                        try
                            let reader = peer
                            let writer = peer
                            let connection = peer.Connection

                            let presentation = TestPresentation(background = (0xfauy, 0xf8uy, 0xf5uy))


                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attach
                                    (fun _ -> Ok())
                                    (Path.GetTempPath())
                                    "main"
                                    connection
                                    cancellation.Token

                            let settings =
                                readRequest reader cancellation.Token
                                |> fun work -> work.GetAwaiter().GetResult()

                            sendQuery writer "settings" (Request.id settings) testSettings cancellation.Token
                            presentation.WaitFor("Demo echo", cancellation.Token).GetAwaiter().GetResult()

                            presentation.WaitForBounds("footer.details", cancellation.Token).GetAwaiter().GetResult()
                            |> ignore

                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.WaitFor("echo", cancellation.Token).GetAwaiter().GetResult()

                            let statusBounds =
                                presentation.WaitForBounds("status", cancellation.Token).GetAwaiter().GetResult()

                            let initialRows = presentation.Screen.Split('\n')
                            let statusY = statusBounds.Y
                            let status = initialRows[statusY]

                            Expect.isFalse
                                (presentation.ScreenContains "New session")
                                "the draft needs no placeholder title"

                            Expect.stringContains status (Path.GetTempPath()) "status identifies the directory"
                            Expect.isFalse (status.Contains "Idle") "ordinary draft omits routine execution state"
                            Expect.stringContains status "echo" "the bottom row shows the configured model"

                            let titleCell =
                                presentation.Cell(status.IndexOf(Path.GetTempPath()), statusY) |> Option.get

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

                            let inputY = initialRows |> Array.findIndex (fun row -> row.StartsWith("> "))

                            Expect.isTrue
                                (String.IsNullOrWhiteSpace initialRows[inputY - 1])
                                "known terminal background keeps the top composer padding clear"

                            Expect.isTrue
                                (String.IsNullOrWhiteSpace initialRows[inputY + 1])
                                "known terminal background keeps the bottom composer padding clear"

                            for y = 0 to initialRows.Length - 1 do
                                if abs (y - inputY) > 1 then
                                    for x = 0 to initialRows[y].Length - 1 do
                                        Expect.equal
                                            (presentation.Cell(x, y) |> Option.get).Background
                                            (Nullable())
                                            "chrome and empty space retain the terminal background"

                            // The terminal draws the insertion cursor, where input methods compose text.
                            Expect.equal
                                presentation.TerminalCursor
                                (Some(2, inputY))
                                "the terminal cursor sits at the insertion point"

                            Expect.isFalse (status.Contains "New session") "status has no draft placeholder"
                            Expect.isFalse (status.Contains "Workspace") "status contains no navigation controls"
                            Expect.isFalse (status.Contains "Menu") "status has no controls"
                            presentation.Push("draft")
                            presentation.WaitFor("draft", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b[D")

                            // The retired function-key defaults no longer move focus or open actions.
                            presentation.Push("\u001b[17~")
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedRegion
                                (Some "composer")
                                "legacy F6 does not move to the next region"

                            presentation.Push("\u001b[21~")
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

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

                            presentation.TabToRegion("conversation", cancellation.Token)
                            presentation.TabToRegion("composer", cancellation.Token)

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("draft", 4))
                                "Tab navigation preserves the draft and cursor"

                            presentation.Push("\u001b[H")
                            presentation.WaitForEditorCursor(0, cancellation.Token)

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("draft", 0))
                                "Home moves to the start of the draft"

                            presentation.Push("/Workspace")
                            presentation.WaitForEditorCursor(10, cancellation.Token)

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("/Workspacedraft", 10))
                                "completion text stays in the composer ahead of the existing draft"

                            presentation.WaitFor("/workspace —", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Find action")
                                "there is no separate action field"

                            presentation.Push("\u001b")

                            presentation.WaitForAbsent("Tab complete", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("/Workspacedraft", 10))
                                "Escape keeps the exact command and trailing draft"

                            presentation.Push("\r")

                            let waitName expected =
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                try
                                    while presentation.FocusedNode |> Option.map _.MetricName <> Some expected do
                                        if DateTime.UtcNow >= deadline then
                                            raise (OperationCanceledException())

                                        cancellation.Token.ThrowIfCancellationRequested()
                                        Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()
                                with :? OperationCanceledException ->
                                    failtestf
                                        "Expected focus %s, got %A in %A; client=%A %A. Screen: %s"
                                        expected
                                        (presentation.FocusedNode |> Option.map _.MetricName)
                                        presentation.FocusedRegion
                                        running.Status
                                        running.Exception
                                        presentation.Screen

                            let workspace =
                                expectRequest reader writer presentation cancellation.Token "workspace" (function
                                    | WorkspaceRequest _ -> true
                                    | _ -> false)

                            presentation.WaitForFocusedRegion("panel", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Resize(120, 30)
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            sendQuery
                                writer
                                "workspace"
                                (Request.id workspace)
                                "{\"path\":\"/tmp\",\"entries\":[]}"
                                cancellation.Token

                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("draft", 0))
                                "late reply does not redirect focus"

                            presentation.Push("\u001b[200~/Workspace\u001b[201~")
                            presentation.WaitForEditorCursor(10, cancellation.Token)

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("/Workspacedraft", 10))
                                "pasted command remains in the composer before the draft"

                            Task.Delay(100, cancellation.Token).GetAwaiter().GetResult()
                            Expect.equal peer.PendingRequests 0 "pasting a command does not send a workspace request"

                            Expect.isFalse
                                (presentation.ScreenContains "Tab complete")
                                "paste leaves suggestions dismissed"

                            presentation.Push("\r")

                            let narrowWorkspace =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "workspace at narrow width"
                                    (function
                                     | WorkspaceRequest _ -> true
                                     | _ -> false)

                            presentation.WaitForFocusedRegion("panel", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Resize(40, 16)
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("draft", 0))
                                "narrow dismissal restores the draft"

                            sendQuery
                                writer
                                "workspace"
                                (Request.id narrowWorkspace)
                                "{\"path\":\"/tmp\",\"entries\":[]}"
                                cancellation.Token

                            presentation.Resize(120, 30)
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

                            let backgroundBeforeRename =
                                Array.init 30 (fun y ->
                                    Array.init 120 (fun x -> (presentation.Cell(x, y) |> Option.get).Background))

                            presentation.Push("/Rename")
                            presentation.WaitFor("/rename —", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")
                            presentation.WaitFor("Title:", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToMetric("rename:entry:Title", cancellation.Token)

                            let inlineBounds () =
                                let rows = presentation.Screen.Split('\n')

                                let find (marker: string) =
                                    rows
                                    |> Array.tryFindIndex (fun row -> row.Contains(marker, StringComparison.Ordinal))
                                    |> Option.defaultWith (fun () ->
                                        failtestf "Rename form lacks %s: %s" marker presentation.Screen)

                                let first = find "Rename [Back]"
                                let last = find "[Rename]"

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
                            Task.Delay(100, cancellation.Token).GetAwaiter().GetResult()

                            Expect.isGreaterThan
                                (presentation.FocusedNode |> Option.get).Bounds.Width
                                12
                                "narrow form inputs retain most of the available width"

                            presentation.Push("kept title")
                            presentation.WaitFor("kept title", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Resize(120, 30)
                            Task.Delay(100, cancellation.Token).GetAwaiter().GetResult()
                            let resizedBounds = inlineBounds ()
                            presentation.Push("\u001b")

                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("draft", 0))
                                "closing the inline Rename form restores the draft"

                            presentation.WaitForAbsent("Current Session:", cancellation.Token).GetAwaiter().GetResult()

                            for y = resizedBounds.Y to resizedBounds.Y + resizedBounds.Height - 1 do
                                for x = resizedBounds.X to resizedBounds.X + resizedBounds.Width - 1 do
                                    Expect.equal
                                        (presentation.Cell(x, y) |> Option.get).Background
                                        (backgroundBeforeRename[y][x])
                                        "closing the inline form restores the underlying background without residue"

                            presentation.Push("/Search")
                            presentation.WaitFor("/search —", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")
                            presentation.WaitFor("Find in conversation", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            presentation.TabToRegion("conversation", cancellation.Token)
                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push("/Help")
                            presentation.WaitFor("/help —", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")
                            presentation.WaitFor("Keyboard and commands", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("draft", 0))
                                "panel navigation preserves the editor and cursor"

                            presentation.TabToRegion("conversation", cancellation.Token)
                            presentation.TabToRegion("composer", cancellation.Token)

                            presentation.Push("\u001b[F\u001b[D")
                            waitName "composer"
                            presentation.Push("X")
                            presentation.WaitFor("drafXt", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b[H")
                            presentation.WaitForEditorCursor(0, cancellation.Token)
                            presentation.Push("/Sessions")
                            presentation.WaitFor("/sessions —", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")

                            let sessions =
                                expectRequest reader writer presentation cancellation.Token "sessions" (function
                                    | Request.Sessions _ -> true
                                    | _ -> false)

                            sendQuery
                                writer
                                "sessions"
                                (Request.id sessions)
                                "{\"entries\":[],\"cursor\":null}"
                                cancellation.Token

                            presentation.WaitFor("State: all", cancellation.Token).GetAwaiter().GetResult()
                            presentation.WaitForFocusedRegion("panel", cancellation.Token).GetAwaiter().GetResult()

                            while presentation.FocusedNode |> Option.map _.MetricName
                                  <> Some "sessions:button:State: all" do
                                presentation.Push("\t")
                                Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()

                            waitName "sessions:button:State: all"
                            presentation.Push("\r")
                            waitName "sessions:button:State: blocked"
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("drafXt", 0))
                                "changing a control label preserves focus and draft"

                            presentation.Push("\u0003")

                            while presentation.FocusedEditor <> Some("", 0) do
                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("\u0003")
                            running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                        finally
                            cancellation.Cancel()

                            cancellation.Cancel()
                testCaseOnDedicatedThread
                    "pasted text stays in composer; continuation newline sends one multiline message; stream updates in place"
                <| fun _ ->
                    if OperatingSystem.IsLinux() then
                        use peer = new ClientConnectionFixture()
                        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                        try
                            let reader = peer
                            let writer = peer
                            let connection = peer.Connection
                            let presentation = TestPresentation()


                            let copies = ConcurrentQueue<string>()

                            let running =
                                TerminalClient.runWith
                                    presentation.Device
                                    presentation.Attach
                                    (fun text ->
                                        copies.Enqueue text
                                        Ok())
                                    (Path.GetTempPath())
                                    "main"
                                    connection
                                    cancellation.Token

                            let settingsRequest =
                                readRequest reader cancellation.Token
                                |> fun work -> work.GetAwaiter().GetResult()

                            match settingsRequest with
                            | SettingsRequest(id, _) -> sendQuery writer "settings" id testSettings cancellation.Token
                            | other -> failtestf "Expected startup settings, got %A" other

                            presentation.WaitFor("Message Galatea", cancellation.Token).GetAwaiter().GetResult()

                            presentation.WaitFor("Demo echo", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Describe what you want to do.")
                                "startup has no introduction"

                            Expect.isFalse
                                (presentation.ScreenContains "/sessions to resume")
                                "the action picker replaces the old history hint"

                            let statusBounds =
                                presentation.WaitForBounds("status", cancellation.Token).GetAwaiter().GetResult()

                            let initialRows = presentation.Screen.Split('\n')

                            Expect.isFalse
                                (presentation.ScreenContains "New session")
                                "empty conversation has no placeholder title"

                            let initialStatus = initialRows[statusBounds.Y]
                            Expect.stringContains initialStatus "echo" "draft status shows the configured model"
                            Expect.isFalse (initialStatus.Contains "Idle") "idle draft omits routine activity"

                            Expect.isFalse
                                (initialStatus.Contains "New session")
                                "bottom status does not repeat session identity"

                            Expect.isFalse
                                (presentation.Screen.Split('\n') |> hasComposerBorder)
                                "the composer has no enclosing border"

                            Expect.equal presentation.FocusedEditor (Some("", 0)) "the placeholder is not draft text"

                            Expect.isFalse (presentation.ScreenContains "~") "unused composer rows stay blank"

                            let clickLabel (label: string) =
                                let rows = presentation.Screen.Split('\n')

                                let y =
                                    rows
                                    |> Array.findIndex (fun row -> row.Contains(label, StringComparison.Ordinal))

                                let x = rows[y].IndexOf(label, StringComparison.Ordinal)

                                presentation.Push(
                                    sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" (x + 1) (y + 1) (x + 1) (y + 1)
                                )

                            let resize width height =
                                presentation.Resize(width, height)

                                while not (
                                    let rows = presentation.Screen.TrimEnd('\n').Split('\n')

                                    let fullWidthComposer =
                                        rows
                                        |> Array.tryFind (fun row -> row.StartsWith("> "))
                                        |> Option.exists (fun row -> row.Length = width)

                                    let statusY = height - 3

                                    rows.Length = height
                                    && (rows |> Array.forall (fun row -> row.Length = width))
                                    && fullWidthComposer
                                    && (presentation.Bounds "status" |> Option.exists (fun bounds -> bounds.Y = statusY))
                                    && (presentation.Bounds "footer.padding"
                                        |> Option.exists (fun bounds -> bounds.Y = height - 1))
                                    && rows[statusY].Contains("echo", StringComparison.Ordinal)
                                ) do
                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            resize 40 16

                            Expect.isTrue
                                (presentation.ScreenContains "/settings")
                                "narrow notice keeps its configuration action"

                            resize 80 24

                            clickLabel "Details"
                            presentation.WaitFor("Hide notice", cancellation.Token).GetAwaiter().GetResult()
                            clickLabel "Hide notice"
                            clickLabel "Back"
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            let checkEmptyConversation width height (supportingText: string option) =
                                supportingText
                                |> Option.iter (fun text ->
                                    presentation.WaitFor(text, cancellation.Token).GetAwaiter().GetResult())

                                let rows = presentation.Screen.TrimEnd('\n').Split('\n')

                                let frameY = rows |> Array.findIndex (fun row -> row.StartsWith("> "))

                                Expect.equal rows[frameY].Length width "composer uses the available width"

                                Expect.equal frameY (height - 5) "composer stays fixed above the six-row footer"

                                let rule = String.replicate width "─"
                                Expect.equal rows[frameY - 1] rule "unknown background gets a top composer rule"
                                Expect.equal rows[frameY + 1] rule "unknown background gets a bottom composer rule"

                                Expect.equal
                                    (presentation.Bounds "footer.supporting" |> Option.map _.Y)
                                    (Some(height - 2))
                                    "footer row keeps its position in ordinary height"

                                Expect.equal
                                    (presentation.Bounds "footer.padding" |> Option.map _.Y)
                                    (Some(height - 1))
                                    "outer footer padding occupies the final row"

                                Expect.isTrue
                                    (String.IsNullOrWhiteSpace rows[height - 1])
                                    "the final terminal row stays blank"

                                supportingText
                                |> Option.iter (fun text ->
                                    Expect.stringContains rows[height - 2] text "footer describes the current action")

                                Expect.stringContains
                                    rows[(presentation.Bounds "status" |> Option.get).Y]
                                    "echo"
                                    "status retains the configured model"

                                Expect.isTrue
                                    (rows |> Array.take (frameY - 1) |> Array.forall String.IsNullOrWhiteSpace)
                                    "empty conversations contain no introduction or placeholder entries"

                                frameY

                            let wideFrameY = checkEmptyConversation 80 24 (Some "/ commands")

                            presentation.WaitFor("← Sessions", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b[D")
                            presentation.WaitForFocusedRegion("panel", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()


                            resize 40 16

                            Expect.isFalse
                                (presentation.ScreenContains "Demo echo")
                                "dismissed notice stays hidden on resize"

                            Expect.isTrue
                                (presentation.ScreenContains "/ commands")
                                "narrow footer retains command guidance"

                            let narrowRows = presentation.Screen.Split('\n')
                            let narrowStatus = narrowRows[(presentation.Bounds "status" |> Option.get).Y]
                            Expect.isFalse (narrowStatus.Contains "Idle") "narrow idle footer stays quiet"

                            // A narrow status may shorten the path but keeps its final segment.
                            Expect.stringContains
                                narrowStatus
                                (Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetTempPath()))
                                 |> nonNull)
                                "narrow status retains the directory"

                            let narrowFrameY = checkEmptyConversation 40 16 (Some "/ commands")
                            Expect.isLessThan narrowFrameY wideFrameY "composer stays at the bottom as height changes"

                            resize 40 12
                            checkEmptyConversation 40 12 (Some "/ commands") |> ignore

                            let checkShortInput width height =
                                presentation.Resize(width, height)
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                let ready () =
                                    let rows = presentation.Screen.TrimEnd('\n').Split('\n')

                                    rows.Length = height
                                    && (rows |> Array.forall (fun row -> row.Length = width))
                                    && presentation.FocusedRegion = Some "composer"
                                    && presentation.ScreenContains "> "

                                while not (ready ()) do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf
                                            "No compact input at %dx%d. Screen:\n%s"
                                            width
                                            height
                                            presentation.Screen

                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                                presentation.Push("q")

                                while presentation.FocusedEditor <> Some("q", 1) do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf "Cannot type at %dx%d. Screen:\n%s" width height presentation.Screen

                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                                presentation.Push("\u007f")

                                while presentation.FocusedEditor <> Some("", 0) do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf "Cannot edit at %dx%d. Screen:\n%s" width height presentation.Screen

                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            checkShortInput 40 10
                            checkShortInput 20 6

                            resize 80 24
                            let landingFrameY = checkEmptyConversation 80 24 (Some "/ commands")

                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b[200~landing draft\u001b[201~")
                            presentation.WaitFor("landing draft", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Message Galatea")
                                "typing hides the placeholder"

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("landing draft", 13))
                                "landing uses the composer editor"

                            Expect.equal
                                (checkEmptyConversation 80 24 (Some "Enter Send"))
                                landingFrameY
                                "typing keeps landing placement"

                            presentation.Push("\u001f")
                            let undoDeadline = DateTime.UtcNow.AddSeconds 3.

                            while presentation.FocusedEditor <> Some("", 0) do
                                if DateTime.UtcNow >= undoDeadline then
                                    failtestf "Landing undo did not restore empty editor: %A" presentation.FocusedEditor

                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                (checkEmptyConversation 80 24 (Some "/ commands"))
                                landingFrameY
                                "undo keeps landing placement"

                            presentation.WaitFor("Message Galatea", cancellation.Token).GetAwaiter().GetResult()

                            let placeholderRow =
                                presentation.Screen.Split('\n')
                                |> Array.find (fun row -> row.Contains("Message Galatea"))

                            Expect.isFalse (placeholderRow.Contains "Left:") "placeholder omits navigation keys"
                            Expect.isFalse (placeholderRow.Contains "/:") "placeholder omits command keys"
                            Expect.isFalse (placeholderRow.Contains "Up:") "placeholder omits history keys"

                            let click x y =
                                presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

                            let waitUntil check =
                                while not (check ()) do
                                    cancellation.Token.ThrowIfCancellationRequested()
                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            let waitCopy count expected =
                                waitUntil (fun () -> copies.Count >= count)
                                Expect.equal (copies.ToArray()[count - 1]) expected "mouse copies exact source text"

                            let selectedCell x y =
                                presentation.Cell(x, y)
                                |> Option.exists (fun cell -> cell.Attributes.HasFlag TextAttributes.Reverse)

                            let frameBeforeMenu = checkEmptyConversation 80 24 None
                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push("/Sessions")
                            presentation.WaitFor("/sessions —", cancellation.Token).GetAwaiter().GetResult()
                            Expect.equal presentation.FocusedRegion (Some "composer") "completion keeps editor focus"
                            let menuRows = presentation.Screen.Split('\n')

                            let sessionsY = menuRows |> Array.findIndex (fun row -> row.Contains("/sessions —"))

                            let sessionsX =
                                menuRows[sessionsY].IndexOf("/sessions —", StringComparison.Ordinal) + 1

                            let composerY = menuRows |> Array.findIndex (fun row -> row.StartsWith("> "))

                            Expect.isLessThan sessionsY composerY "completion appears above the composer"
                            Expect.equal composerY frameBeforeMenu "slash suggestions retain the landing layout"

                            Expect.equal
                                (presentation.Cell(76, sessionsY) |> Option.map _.Background)
                                (presentation.Cell(3, sessionsY) |> Option.map _.Background)
                                "completion spans the same width as the composer"

                            click sessionsX (sessionsY + 1)

                            let sessionsByMouse =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "Sessions menu item"
                                    (function
                                     | Request.Sessions _ -> true
                                     | _ -> false)

                            sendQuery
                                writer
                                "sessions"
                                (Request.id sessionsByMouse)
                                "{\"entries\":[],\"cursor\":null}"
                                cancellation.Token

                            presentation.WaitForFocusedRegion("panel", cancellation.Token).GetAwaiter().GetResult()
                            Expect.equal copies.Count 0 "clicking a menu action does not copy text"
                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            // Focus changes before the terminal receives the next rendered frame.
                            waitUntil (fun () ->
                                presentation.Screen.Split('\n')
                                |> Array.exists (fun row -> row.StartsWith("> ")))

                            let composerY =
                                presentation.Screen.Split('\n')
                                |> Array.findIndex (fun row -> row.StartsWith("> "))

                            let composerX = 0

                            click (composerX + 4) (composerY + 1)
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            let waitDraft text =
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                while presentation.FocusedEditor |> Option.map fst <> Some text do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf
                                            "Expected draft %A, got %A in %A. Screen: %s"
                                            text
                                            presentation.FocusedEditor
                                            presentation.FocusedRegion
                                            presentation.Screen

                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            let waitHeight height =
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                while presentation.FocusedNode |> Option.map (fun node -> node.Bounds.Height)
                                      <> Some height do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf "Expected composer height %d. Screen: %s" height presentation.Screen

                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            waitHeight 1
                            Expect.isTrue (presentation.ScreenContains "> ") "message prompt is visible"

                            // Wheel and text may arrive before any new frame is rendered.
                            presentation.Push("\u001b[<64;5;10Mup")
                            waitDraft "up"
                            presentation.Push("\u001b[<65;5;10Mdown")
                            waitDraft "updown"
                            presentation.Push("\u001b[D\u001b[<64;5;10M")
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("updown", 5))
                                "wheel alone preserves the exact input cursor"

                            presentation.Push("\u001b[F\u0015")
                            waitDraft ""

                            // A click on unused transcript space must not swallow the next
                            // character, even when both arrive in the same terminal input batch.
                            presentation.Push("\u001b[<0;5;10M\u001b[<0;5;10m~")
                            waitDraft "~"
                            presentation.WaitFor("~", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                (presentation.Screen |> Seq.filter ((=) '~') |> Seq.length)
                                1
                                "literal tilde is preserved"

                            presentation.Push("\u001b[200~" + String.replicate 90 "x" + "~\u001b[201~")
                            waitDraft ("~" + String.replicate 90 "x" + "~")
                            presentation.WaitFor("xxxxxxxxxxxxx~", cancellation.Token).GetAwaiter().GetResult()
                            waitHeight 2
                            resize 40 16
                            waitHeight 3
                            resize 80 24
                            waitHeight 2

                            let bounds = presentation.FocusedNode.Value.Bounds
                            click (bounds.X + 3) (bounds.Y + 2)
                            let wrappedDraft = "~" + String.replicate 90 "x" + "~"
                            let insertion = bounds.Width - 2
                            let cursorDeadline = DateTime.UtcNow.AddSeconds 3.

                            while presentation.FocusedEditor <> Some(wrappedDraft, insertion) do
                                if DateTime.UtcNow >= cursorDeadline then
                                    failtestf
                                        "Click did not reach first cell of wrapped line: expected %d, got %A"
                                        insertion
                                        presentation.FocusedEditor

                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("Z")
                            waitDraft (wrappedDraft.Insert(insertion, "Z"))
                            presentation.Push("\u007f")
                            waitDraft wrappedDraft
                            presentation.Push("\u001b[1;5F")

                            while presentation.FocusedEditor <> Some(wrappedDraft, wrappedDraft.Length) do
                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                (presentation.Screen |> Seq.filter ((=) '~') |> Seq.length)
                                2
                                "wrapped text keeps both literal tildes"

                            presentation.Push("\u001b[200~\n中文🙂\nlast\u001b[201~")
                            waitDraft ("~" + String.replicate 90 "x" + "~\n中文🙂\nlast")
                            presentation.WaitFor("中文🙂", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0003")
                            waitDraft ""
                            presentation.WaitForAbsent("~", cancellation.Token).GetAwaiter().GetResult()
                            waitHeight 1

                            // Deletion and undo act on whole user-perceived characters.
                            presentation.Push("a👍b🇯🇵e\u0301")
                            waitDraft "a👍b🇯🇵e\u0301"
                            presentation.Push("\u007f")
                            waitDraft "a👍b🇯🇵"
                            presentation.Push("\u007f")
                            waitDraft "a👍b"
                            presentation.Push("\u001b[D\u007f")
                            waitDraft "ab"
                            presentation.Push("\u001f")
                            waitDraft "a👍b"
                            presentation.Push("\u001b[H\u001b[C\u001b[3~")
                            waitDraft "ab"
                            presentation.Push("\u001f")
                            waitDraft "a👍b"
                            presentation.Push("\u0003")
                            waitDraft ""

                            // Line edits after an emoji keep the text around them.
                            presentation.Push("x👍yz")
                            waitDraft "x👍yz"
                            presentation.Push("\u001b[D\u000b")
                            waitDraft "x👍y"
                            presentation.Push("\u001b[DQ")
                            waitDraft "x👍Qy"
                            presentation.Push("\u0015")
                            waitDraft "y"
                            presentation.Push("\u001f")
                            waitDraft "x👍Qy"
                            presentation.Push("\u0003")
                            waitDraft ""

                            let multiline = "alpha 中文🙂\nsecond"
                            presentation.Push("\u001b[200~" + multiline + "\u001b[201~")
                            waitDraft multiline
                            waitHeight 2
                            let multilineBounds = presentation.FocusedNode.Value.Bounds
                            let copyCount = copies.Count

                            presentation.Push(
                                sprintf "\u001b[<0;%d;%dM" (multilineBounds.X + 3) (multilineBounds.Y + 1)
                            )

                            presentation.Push(
                                sprintf "\u001b[<32;%d;%dM" (multilineBounds.X + 6) (multilineBounds.Y + 2)
                            )

                            waitUntil (fun () -> selectedCell (multilineBounds.X + 4) multilineBounds.Y)

                            Expect.equal copies.Count copyCount "dragging does not copy before release"

                            presentation.Push(
                                sprintf "\u001b[<0;%d;%dm" (multilineBounds.X + 6) (multilineBounds.Y + 2)
                            )

                            waitCopy (copyCount + 1) "alpha 中文🙂\nsec"
                            waitDraft multiline

                            // A single click clears the range; a second click selects a word.
                            click (multilineBounds.X + 4) (multilineBounds.Y + 1)
                            waitUntil (fun () -> presentation.FocusedEditor = Some(multiline, 1))
                            Expect.equal copies.Count (copyCount + 1) "empty clicks do not overwrite the clipboard"
                            click (multilineBounds.X + 4) (multilineBounds.Y + 1)
                            waitCopy (copyCount + 2) "alpha"
                            presentation.Push("\u0003")
                            waitDraft ""
                            waitHeight 1

                            let longDraft = "FIRST " + String.replicate 240 "界🙂" + " LAST"
                            presentation.Push("\u001b[200~" + longDraft + "\u001b[201~")
                            waitDraft longDraft
                            waitHeight 6
                            presentation.WaitFor("LAST", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "FIRST")
                                "long draft scrolls to the insertion cursor"

                            let inputBounds = presentation.FocusedNode.Value.Bounds

                            for _ = 1 to 30 do
                                if not (presentation.ScreenContains "FIRST") then
                                    presentation.Push(
                                        sprintf "\u001b[<64;%d;%dM" (inputBounds.X + 3) (inputBounds.Y + 1)
                                    )

                            presentation.WaitFor("FIRST", cancellation.Token).GetAwaiter().GetResult()

                            let dragBounds = presentation.FocusedNode.Value.Bounds
                            presentation.Push(sprintf "\u001b[<0;%d;%dM" (dragBounds.X + 3) (dragBounds.Y + 1))

                            presentation.Push(
                                sprintf "\u001b[<32;%d;%dM" (dragBounds.X + 3) (dragBounds.Y + dragBounds.Height + 2)
                            )

                            let selectedEnd () =
                                presentation.FocusedSelection |> Option.map snd |> Option.defaultValue 0

                            while selectedEnd () < 300 do
                                Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            let selectedText =
                                match presentation.FocusedSelection with
                                | Some(text, _) -> text
                                | None -> failtest "Expected composer selection."

                            waitUntil (fun () -> selectedCell (dragBounds.X + 3) (dragBounds.Y + 1))

                            let beforeCopy = copies.Count

                            presentation.Push(
                                sprintf "\u001b[<0;%d;%dm" (dragBounds.X + 3) (dragBounds.Y + dragBounds.Height + 2)
                            )

                            waitCopy (beforeCopy + 1) selectedText
                            Expect.isTrue (selectedText.Contains "界🙂") "copied selection preserves Unicode"
                            Expect.isFalse (selectedText.Contains '\n') "soft wrapping adds no newline"
                            waitDraft longDraft

                            presentation.Push("\u001b[1;5F")
                            presentation.WaitFor("LAST", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0003")
                            waitDraft ""
                            waitHeight 1

                            presentation.Push("alpha\\\r")
                            presentation.Push("\u001b[200~beta\nline\u001b[201~")
                            waitDraft "alpha\nbeta\nline"

                            try
                                presentation
                                    .WaitFor("line", cancellation.Token)
                                    .WaitAsync(TimeSpan.FromSeconds 3.)
                                    .GetAwaiter()
                                    .GetResult()
                            with :? TimeoutException ->
                                failtestf
                                    "Draft is correct but not visible: bounds=%A screen=%s"
                                    (presentation.FocusedNode |> Option.map _.Bounds)
                                    presentation.Screen

                            presentation.Push("\r")
                            let mutable message = None

                            while message.IsNone do
                                let request =
                                    try
                                        readRequest reader cancellation.Token
                                        |> fun task -> task.GetAwaiter().GetResult()
                                    with :? OperationCanceledException ->
                                        let output = presentation.Output

                                        failtestf
                                            "No sent message. Terminal output: %s"
                                            (output.Substring(max 0 (output.Length - 1500)))

                                match request with
                                | Request.Message value -> message <- Some value
                                | SettingsRequest(id, _) ->
                                    use settings =
                                        System.Text.Json.JsonDocument.Parse(
                                            "{\"effective\":{\"kind\":\"stub\",\"model\":\"echo\"},\"saved\":{\"model\":\"echo\"}}"
                                        )

                                    send
                                        writer
                                        (Notification.Settings(id, SettingsFixtures.snapshot settings.RootElement))
                                        cancellation.Token
                                    |> fun task -> task.GetAwaiter().GetResult()
                                | Request.Sessions(id, _) ->
                                    use sessions = System.Text.Json.JsonDocument.Parse("{\"sessions\":[]}")

                                    send
                                        writer
                                        (QueryResponseFixtures.notification ("sessions", id, sessions.RootElement))
                                        cancellation.Token
                                    |> fun task -> task.GetAwaiter().GetResult()
                                | _ -> ()

                            Expect.equal
                                message.Value.text
                                "alpha\nbeta\nline"
                                "continuation and paste do not submit early"

                            send
                                writer
                                (Notification.Accepted(message.Value.id, "session-id", "input-id", 1L))
                                cancellation.Token
                            |> fun task -> task.GetAwaiter().GetResult()

                            let session =
                                { session = "session-id"
                                  selector = "sess"
                                  title = None
                                  preview = ""
                                  parent = None
                                  state = SessionRunState.Idle
                                  goal = None
                                  binding =
                                    { model = "echo"
                                      reasoning_effort = None
                                      workdir = Path.GetTempPath()
                                      tools = [] }
                                  question = None
                                  budget_owner = "session-id"
                                  budget_limit = None
                                  balance = None
                                  instance = "fixture"
                                  revision = 0L
                                  history_position = 0L
                                  path_position = 0L
                                  active_calls = []
                                  tokens_charged = 0L
                                  blocked_calls = []
                                  running_calls = 0
                                  context =
                                    { estimated_tokens = None
                                      window_tokens = 10000L } }

                            send writer (Notification.Session session) cancellation.Token
                            |> fun task -> task.GetAwaiter().GetResult()

                            send
                                writer
                                (Notification.Delta("session-id", "turn", false, "partial reply"))
                                cancellation.Token
                            |> fun task -> task.GetAwaiter().GetResult()

                            presentation.WaitFor("partial reply", cancellation.Token).GetAwaiter().GetResult()

                            let acceptedRows = presentation.Screen.Split('\n')

                            let acceptedComposerY =
                                acceptedRows |> Array.findIndex (fun row -> row.StartsWith("> "))

                            Expect.isFalse
                                (presentation.ScreenContains "Describe what you want to do.")
                                "accepted messages have no introduction"

                            Expect.equal
                                acceptedComposerY
                                ((presentation.Bounds "status" |> Option.get).Y - 2)
                                "accepted input retains one blank row below the composer"

                            let acceptedStatus = acceptedRows[(presentation.Bounds "status" |> Option.get).Y]
                            Expect.stringContains acceptedStatus "#sess" "status identifies the admitted Session"

                            Expect.stringContains
                                acceptedStatus
                                (Path.GetTempPath())
                                "status keeps the Session directory"

                            Expect.stringContains acceptedStatus "echo" "status keeps the configured model"
                            Expect.isFalse (acceptedStatus.Contains "idle") "routine idle activity stays out of status"

                            send
                                writer
                                (Notification.Session
                                    { session with
                                        state = SessionRunState.Running
                                        running_calls = 1 })
                                cancellation.Token
                            |> fun task -> task.GetAwaiter().GetResult()

                            // Copy feedback has priority until the user dismisses it.
                            clickLabel "Details"
                            presentation.WaitFor("Hide notice", cancellation.Token).GetAwaiter().GetResult()
                            clickLabel "Hide notice"
                            clickLabel "Back"
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.WaitFor("Esc Interrupt", cancellation.Token).GetAwaiter().GetResult()

                            let supportingRow () =
                                let bounds = presentation.Bounds "footer.supporting" |> Option.get
                                let rows = presentation.Screen.Split('\n')
                                rows[bounds.Y].Trim()

                            Expect.equal
                                (supportingRow ())
                                "Esc Interrupt · ← Sessions"
                                "empty draft keeps the session-management shortcut discoverable"

                            presentation.Push("followup")
                            presentation.WaitFor("Send to next request", cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                (supportingRow ())
                                "Esc Interrupt · Enter Send to next request"
                                "draft adds one relevant action without a clock or routine editor hints"

                            presentation.Push(String.replicate 8 "\u007f")

                            presentation
                                .WaitForAbsent("Send to next request", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            send writer (Notification.Session session) cancellation.Token
                            |> fun task -> task.GetAwaiter().GetResult()

                            presentation.WaitFor("/ commands", cancellation.Token).GetAwaiter().GetResult()

                            Expect.stringContains
                                (supportingRow ())
                                "↑ History"
                                "input history is discoverable when available"

                            Expect.equal acceptedRows[acceptedComposerY].Length 80 "regular editor is full width"

                            Expect.isTrue
                                ((presentation.Cell(0, acceptedComposerY) |> Option.get).Attributes.HasFlag
                                    TextAttributes.Bold)
                                "focused prompt has a non-color cue"

                            let waitComposerFrame width =
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                let settled () =
                                    presentation.Screen.Split('\n')
                                    |> Array.tryFind (fun row -> row.StartsWith("> "))
                                    |> Option.exists (fun row -> row.Length = width)

                                while not (settled ()) do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf
                                            "Composer did not reach expected %d-column bounds. Screen:\n%s"
                                            width
                                            presentation.Screen

                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            presentation.Resize(160, 24)
                            waitComposerFrame 160
                            presentation.Resize(80, 24)
                            waitComposerFrame 80

                            let replyLine =
                                presentation.Screen.Split('\n')
                                |> Array.findIndex (fun line -> line.Contains("partial reply"))

                            click 5 (replyLine + 1)

                            presentation
                                .WaitForFocusedRegion("conversation", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            let unfocusedComposerY =
                                presentation.Screen.Split('\n')
                                |> Array.findIndex (fun line -> line.StartsWith("> "))

                            presentation.Push(sprintf "\u001b[<64;5;%dM" (unfocusedComposerY + 1))
                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

                            Expect.equal
                                presentation.FocusedRegion
                                (Some "conversation")
                                "scrolling the editor preserves reading focus"

                            Expect.equal unfocusedComposerY acceptedComposerY "focus keeps composer geometry"

                            waitUntil (fun () ->
                                presentation.Cell(0, unfocusedComposerY)
                                |> Option.exists (fun cell -> not (cell.Attributes.HasFlag TextAttributes.Bold)))

                            Expect.isFalse
                                ((presentation.Cell(0, unfocusedComposerY) |> Option.get).Attributes.HasFlag
                                    TextAttributes.Bold)
                                "unfocused prompt loses its emphasis"

                            Expect.isFalse
                                (presentation.Screen.Split('\n') |> hasComposerBorder)
                                "unfocused composer remains borderless"

                            let composerLine =
                                presentation.Screen.Split('\n')
                                |> Array.findIndex (fun line -> line.StartsWith("> "))

                            // Clicking the prompt focuses the same editor without moving its cursor.
                            click 2 (composerLine + 1)
                            presentation.Push("back")
                            waitDraft "back"
                            presentation.Push("\u0015")
                            waitDraft ""

                            Expect.isFalse
                                (presentation.ScreenContains "Describe what you want to do.")
                                "conversation history contains no introduction"

                            let initialHistory =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "accepted message history"
                                    (function
                                     | HistoryRequest _ -> true
                                     | _ -> false)

                            sendQuery
                                writer
                                "history"
                                (Request.id initialHistory)
                                """{"entries":[],"cursor":null}"""
                                cancellation.Token

                            presentation.Push("\u001b[A")
                            waitDraft "alpha\nbeta\nline"
                            presentation.WaitForEditorCursor(15, cancellation.Token)
                            presentation.Push("\u001b[D")
                            presentation.WaitForEditorCursor(14, cancellation.Token)
                            presentation.Push("\u001b[A")
                            presentation.WaitForEditorCursor(9, cancellation.Token)

                            Expect.equal
                                (presentation.FocusedEditor |> Option.map fst)
                                (Some "alpha\nbeta\nline")
                                "Up at an interior recalled cursor navigates draft rows instead of history"

                            presentation.Push("\u001b[1;5F\r")

                            let repeated =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "message recalled with Up"
                                    (function
                                     | Request.Message value when not value.context_only -> true
                                     | _ -> false)

                            match repeated with
                            | Request.Message value ->
                                Expect.equal value.text message.Value.text "Up recalls the previous message"

                                send
                                    writer
                                    (Notification.Accepted(value.id, "session-id", "repeated-input", 2L))
                                    cancellation.Token
                                |> fun work -> work.GetAwaiter().GetResult()
                            | _ -> failtest "Expected recalled message."

                            presentation.Push("\u001b[A\u001b[Bfresh draft\r")

                            let fresh =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "draft restored after Down"
                                    (function
                                     | Request.Message value when not value.context_only -> true
                                     | _ -> false)

                            match fresh with
                            | Request.Message value ->
                                Expect.equal value.text "fresh draft" "Down past history restores the empty draft"

                                send
                                    writer
                                    (Notification.Accepted(value.id, "session-id", "fresh-input", 3L))
                                    cancellation.Token
                                |> fun work -> work.GetAwaiter().GetResult()
                            | _ -> failtest "Expected restored draft."

                            presentation.Push("/help\r")

                            try
                                presentation
                                    .WaitFor("Keyboard and commands", cancellation.Token)
                                    .GetAwaiter()
                                    .GetResult()
                            with :? OperationCanceledException ->
                                let output = presentation.Output

                                failtestf
                                    "Single-chunk /help Enter did not open help: %s"
                                    (output.Substring(max 0 (output.Length - 1500)))

                            presentation.Push("\u001b")
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("/")

                            let waitComposerEditor expected description =
                                let deadline = DateTime.UtcNow.AddSeconds 3.
                                let mutable editor = presentation.FocusedEditor
                                let mutable region = presentation.FocusedRegion

                                while editor <> Some expected || region <> Some "composer" do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf
                                            "%s; editor=%A region=%A. Screen: %s"
                                            description
                                            editor
                                            region
                                            presentation.Screen

                                    cancellation.Token.ThrowIfCancellationRequested()
                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()
                                    editor <- presentation.FocusedEditor
                                    region <- presentation.FocusedRegion

                                Expect.equal editor (Some expected) description
                                Expect.equal region (Some "composer") "completion keeps editor focus"

                            let waitCompletedCommand () =
                                let deadline = DateTime.UtcNow.AddSeconds 3.
                                let mutable completed = None

                                while completed.IsNone do
                                    match presentation.FocusedEditor, presentation.FocusedRegion with
                                    | Some(value, cursor), Some "composer" when
                                        value.Length > 1 && cursor = value.Length
                                        ->
                                        completed <- Some value
                                    | _ ->
                                        if DateTime.UtcNow >= deadline then
                                            failtestf
                                                "Tab did not complete a command; editor=%A region=%A. Screen: %s"
                                                presentation.FocusedEditor
                                                presentation.FocusedRegion
                                                presentation.Screen

                                        cancellation.Token.ThrowIfCancellationRequested()
                                        Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                                completed.Value

                            presentation.WaitFor("Tab complete", cancellation.Token).GetAwaiter().GetResult()

                            waitComposerEditor ("/", 1) "slash is editor text"
                            presentation.Push("\t")

                            let firstCompletion = waitCompletedCommand ()
                            Expect.isTrue (firstCompletion.StartsWith('/')) "Tab fills a slash command"
                            presentation.Push("\u0015")
                            waitDraft ""
                            presentation.Push("/")

                            presentation.WaitFor("Tab complete", cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("\u001b[B")
                            presentation.Push("\t")

                            let secondCompletion = waitCompletedCommand ()
                            Expect.notEqual secondCompletion firstCompletion "Down selects a different completion"
                            presentation.Push("\u001b")

                            presentation.WaitForAbsent("Tab complete", cancellation.Token).GetAwaiter().GetResult()

                            waitComposerEditor
                                (secondCompletion, secondCompletion.Length)
                                "Esc hides candidates but preserves typed command"

                            Task.Delay(80, cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Tab complete")
                                "unchanged command does not reopen completion"

                            presentation.Push("z")
                            presentation.WaitFor("No matching commands", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0015")
                            waitDraft ""

                            // Earlier reader clicks left follow mode. Resume it before
                            // asserting that new local command output is visible.
                            presentation.Screen.Split('\n')
                            |> Array.tryFindIndex (fun row -> row.Contains("Jump to latest"))
                            |> Option.iter (fun y ->
                                let bounds =
                                    presentation
                                        .WaitForBounds("conversation.latest", cancellation.Token)
                                        .GetAwaiter()
                                        .GetResult()

                                let screenRows = presentation.Screen.Split('\n')
                                let width = screenRows[y].Length

                                Expect.isLessThanOrEqual
                                    (abs (bounds.X * 2 + bounds.Width - width))
                                    1
                                    "latest action is centered"

                                let style = presentation.Cell(bounds.X + 1, y) |> Option.get
                                Expect.isTrue style.Foreground.HasValue "latest action has an accent color"

                                Expect.isTrue
                                    (style.Attributes.HasFlag TextAttributes.Bold)
                                    "latest action is emphasized"

                                click (bounds.X + 2) (y + 1)

                                presentation
                                    .WaitForAbsent("Jump to latest", cancellation.Token)
                                    .GetAwaiter()
                                    .GetResult()

                                presentation
                                    .WaitForFocusedRegion("conversation", cancellation.Token)
                                    .GetAwaiter()
                                    .GetResult())

                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push("!printf shell-marker\r")

                            try
                                presentation
                                    .WaitFor("printf shell-marker · Exit 0", cancellation.Token)
                                    .GetAwaiter()
                                    .GetResult()
                            with :? OperationCanceledException ->
                                let output = presentation.Rendered

                                failtestf
                                    "Single-chunk ! command did not run in Shell mode: %s"
                                    (output.Substring(max 0 (output.Length - 1500)))

                            presentation.Push("keep")
                            presentation.Push("\u001b[200~" + String.replicate 262145 "x" + "\u001b[201~")

                            try
                                presentation
                                    .WaitFor("Nothing was inserted", cancellation.Token)
                                    .GetAwaiter()
                                    .GetResult()
                            with :? OperationCanceledException ->
                                let output = presentation.Screen

                                failtestf
                                    "Oversized paste did not show rejection; rendered tail: %s"
                                    (output.Substring(max 0 (output.Length - 1800)))

                            presentation.Push("\r")
                            let mutable preservedCommand = None

                            while preservedCommand.IsNone do
                                let request =
                                    readRequest reader cancellation.Token
                                    |> fun work -> work.GetAwaiter().GetResult()

                                match request with
                                | Request.Message value when value.context_only ->
                                    let command =
                                        value.capture
                                        |> Option.map (ClientJson.text "command")
                                        |> Option.defaultValue ""

                                    if command = "keep" then
                                        preservedCommand <- Some value
                                    elif command <> "printf shell-marker" then
                                        failtestf "Unexpected shared shell command after paste: %s" command

                                    send
                                        writer
                                        (Notification.Accepted(value.id, "session-id", "shell-" + value.id, 4L))
                                        cancellation.Token
                                    |> fun work -> work.GetAwaiter().GetResult()
                                | Request.Message value ->
                                    failtestf "Shell text was sent as an agent message: %s" value.text
                                | HistoryRequest(id, _) ->
                                    use empty = System.Text.Json.JsonDocument.Parse "{\"entries\":[],\"cursor\":null}"

                                    send
                                        writer
                                        (HistoryResponseFixtures.notification (id, empty.RootElement))
                                        cancellation.Token
                                    |> fun work -> work.GetAwaiter().GetResult()
                                | _ -> ()

                            Expect.isTrue
                                (preservedCommand.Value.text.StartsWith("User shell: keep\n", StringComparison.Ordinal))
                                "oversized paste was discarded and the prior draft executed unchanged"

                            presentation.WaitFor("Shell · local", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b[A")
                            waitDraft "keep"

                            Expect.equal
                                presentation.FocusedEditor
                                (Some("keep", 4))
                                "recalled shell command leaves the caret at the end"

                            presentation.Push("x")

                            try
                                presentation
                                    .WaitFor("! keepx", cancellation.Token)
                                    .WaitAsync(TimeSpan.FromSeconds 2.)
                                    .GetAwaiter()
                                    .GetResult()
                            with :? TimeoutException ->
                                failtestf
                                    "Recalled Shell edit did not appear. Focus=%A editor=%A screen=%s"
                                    presentation.FocusedRegion
                                    presentation.FocusedEditor
                                    presentation.Screen

                            presentation.Push("\u001b[A")
                            Task.Delay(50, cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (presentation.ScreenContains "! keepx")
                                "editing a recalled shell command restores ordinary arrow movement"

                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Shell · local", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("@attachment\r")
                            let mutable referenceSearch = None

                            while referenceSearch.IsNone do
                                let request =
                                    try
                                        readRequest reader cancellation.Token
                                        |> fun work -> work.GetAwaiter().GetResult()
                                    with :? OperationCanceledException ->
                                        let rendered = presentation.Rendered

                                        failtestf
                                            "@ completion did not search. Screen: %s; rendered tail: %s"
                                            presentation.Screen
                                            (rendered.Substring(max 0 (rendered.Length - 1000)))

                                match request with
                                | WorkspaceRequest(id, body) when ClientJson.text "operation" body = "search" ->
                                    referenceSearch <- Some(id, body)
                                | HistoryRequest(id, _) ->
                                    use empty = System.Text.Json.JsonDocument.Parse "{\"entries\":[],\"cursor\":null}"

                                    send
                                        writer
                                        (HistoryResponseFixtures.notification (id, empty.RootElement))
                                        cancellation.Token
                                    |> fun work -> work.GetAwaiter().GetResult()
                                | Request.Message value when not value.context_only ->
                                    failtestf "Single-chunk @ query was sent as an agent message: %s" value.text
                                | _ -> ()

                            Expect.equal
                                (ClientJson.text "query" (snd referenceSearch.Value))
                                "attachment"
                                "single-chunk @ query routes to file search"

                            use found = System.Text.Json.JsonDocument.Parse "{\"entries\":[],\"cursor\":null}"

                            send
                                writer
                                (WorkspaceResponseFixtures.forRequest
                                    (fst referenceSearch.Value)
                                    None
                                    (found.RootElement))
                                cancellation.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                            presentation.WaitFor("No matching references", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (presentation.ScreenContains "@attachment")
                                "reference search keeps the literal token in the composer"

                            presentation.Push("\u001b")

                            presentation
                                .WaitForAbsent("No matching references", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push(" plus\r")

                            let restored =
                                readRequest reader cancellation.Token
                                |> fun work -> work.GetAwaiter().GetResult()

                            match restored with
                            | Request.Message value ->
                                Expect.equal value.text "@attachment plus" "Esc retains literal @query in composer"

                                send
                                    writer
                                    (Notification.Accepted(value.id, "session-id", "restored-input", 5L))
                                    cancellation.Token
                                |> fun work -> work.GetAwaiter().GetResult()
                            | other -> failtestf "Expected explicit send after Esc, got %A" other

                            use probe = new CancellationTokenSource(TimeSpan.FromMilliseconds 300.)
                            let mutable agentMessage = false

                            while not probe.IsCancellationRequested do
                                try
                                    let request =
                                        readRequest reader probe.Token |> fun task -> task.GetAwaiter().GetResult()

                                    match request with
                                    | Request.Message value when not value.context_only -> agentMessage <- true
                                    | _ -> ()
                                with :? OperationCanceledException ->
                                    ()

                            Expect.isFalse agentMessage "single-chunk shortcuts did not send text to the agent"

                            presentation.Push("clear this draft")
                            presentation.WaitFor("clear this draft", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0003")
                            presentation.WaitForAbsent("clear this draft", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001f")
                            presentation.WaitFor("clear this draft", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0003")
                            presentation.WaitForAbsent("clear this draft", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0003")

                            try
                                running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                            with :? TimeoutException ->
                                cancellation.Cancel()
                                failtestf "Ctrl+C did not exit an idle empty composer. Screen: %s" presentation.Screen
                        finally
                            cancellation.Cancel()
                testCaseOnDedicatedThread "keyboard workflow configures and inspects a conversation"
                <| fun _ ->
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
                                    (Path.GetTempPath())
                                    "main"
                                    peer.Connection
                                    cancellation.Token

                            let initial =
                                expectRequest reader writer presentation cancellation.Token "initial settings" (function
                                    | SettingsRequest _ -> true
                                    | _ -> false)

                            sendQuery writer "settings" (Request.id initial) testSettings cancellation.Token

                            presentation.WaitFor("Message Galatea", cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("/clear\r")
                            Task.Delay(100, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("/model\r")

                            let modelRequest =
                                expectRequest reader writer presentation cancellation.Token "model settings" (function
                                    | SettingsRequest(_, body) when
                                        ClientJson.text "operation" body = "get"
                                        && (ClientJson.field "workdir" body |> Option.isNone)
                                        ->
                                        true
                                    | _ -> false)

                            sendQuery writer "settings" (Request.id modelRequest) testSettings cancellation.Token
                            presentation.WaitFor("Current model: echo", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (presentation.ScreenContains "New conversation · local choice until the first message")
                                "the short model form names its target"

                            let focusByKeyboard target key =
                                let mutable steps = 0

                                while (presentation.FocusedNode |> Option.map _.MetricName) <> Some target
                                      && steps < 30 do
                                    presentation.Push(key)
                                    Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()
                                    steps <- steps + 1

                                Expect.equal
                                    (presentation.FocusedNode |> Option.map _.MetricName)
                                    (Some target)
                                    (sprintf "keyboard can focus %s; bounds=%A" target presentation.FocusBounds)

                            focusByKeyboard "model:list:model-choices" "\t"
                            presentation.Push("\u001b[B")
                            Task.Delay(50, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")
                            presentation.WaitFor("Candidate: review-model", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (presentation.ScreenContains "Current model: echo")
                                "candidate is not effective yet"

                            focusByKeyboard "model:button:Use for this conversation" "\t"
                            presentation.Push("\r")

                            presentation
                                .WaitFor("Current model: review-model", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Current model:", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("/files\r")

                            let files =
                                expectRequest reader writer presentation cancellation.Token "draft files" (function
                                    | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "list" -> true
                                    | _ -> false)

                            sendQuery
                                writer
                                "workspace"
                                (Request.id files)
                                ((WorkspaceResponseFixtures.emptyDirectory (Path.GetTempPath())).GetRawText())
                                cancellation.Token

                            presentation.WaitFor("Options", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Use directory")
                                "directory binding starts hidden"

                            Expect.isFalse
                                (presentation.ScreenContains "Show ignored")
                                "ignored files option starts hidden"

                            Expect.isFalse
                                (presentation.ScreenContains "Create directory")
                                "directory creation starts hidden"

                            Expect.isFalse (presentation.ScreenContains "Diff:") "Files has no Git comparison control"
                            presentation.Push("\u001b[F")
                            Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u007f")
                            Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push(directory)

                            focusByKeyboard "files:button:Options" "\t"
                            presentation.Push("\r")
                            presentation.WaitFor("Use directory", cancellation.Token).GetAwaiter().GetResult()
                            focusByKeyboard "files:button:Use directory" "\t"
                            presentation.Push("\r")
                            presentation.WaitFor(directory, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Use directory", cancellation.Token).GetAwaiter().GetResult()
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("@note\r")

                            let search =
                                expectRequest reader writer presentation cancellation.Token "file search" (function
                                    | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "search" -> true
                                    | _ -> false)

                            let file = Path.Combine(Path.GetTempPath(), "review-note.txt")

                            let searchBody =
                                JsonSerializer.Serialize
                                    {| complete = true
                                       skipped_excluded = 0
                                       skipped_links = 0
                                       skipped_binary = 0
                                       skipped_oversized = 0
                                       hits =
                                        [| {| path = file
                                              preview = "reference text"
                                              kind = "File"
                                              line = (None: int option)
                                              column = (None: int option)
                                              preview_truncated = false |} |]
                                       continuation = "" |}

                            sendQuery writer "workspace" (Request.id search) searchBody cancellation.Token
                            presentation.WaitFor(file, cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (presentation.ScreenContains "@note")
                                "anchored candidates leave the query token in the composer"

                            presentation.Push("\u001b[B")
                            Task.Delay(50, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")

                            let captured =
                                expectRequest reader writer presentation cancellation.Token "file capture" (function
                                    | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "capture" ->
                                        true
                                    | _ -> false)

                            match captured with
                            | WorkspaceRequest(_, body) ->
                                Expect.equal (ClientJson.text "path" body) file "chosen file is captured"
                            | _ -> failtest "Expected capture."

                            let captureBody =
                                (WorkspaceResponseFixtures.captureFile "capture-1" file "reference text").GetRawText()

                            sendQuery writer "workspace" (Request.id captured) captureBody cancellation.Token
                            presentation.WaitFor("References (1)", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("summarize the note\r")

                            let submitted =
                                expectRequest reader writer presentation cancellation.Token "new message" (function
                                    | Request.Message value when not value.context_only -> true
                                    | _ -> false)

                            let message =
                                match submitted with
                                | Request.Message value -> value
                                | _ -> failtest "Expected message."

                            Expect.equal message.text "summarize the note" "composer sends the draft"
                            Expect.equal (Message.model message) (Some "review-model") "selected draft model is sent"
                            Expect.equal message.captures [ "capture-1" ] "captured file is sent by token"

                            Expect.equal
                                (Message.workdir message)
                                (Some directory)
                                "draft directory is sent with the first message"

                            Expect.notEqual
                                (Message.selector message)
                                (Some "main")
                                "New conversation uses a fresh selector"

                            send
                                writer
                                (Notification.Accepted(message.id, "session-id", "input-id", 1L))
                                cancellation.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                            let session =
                                { session = "session-id"
                                  selector = (Message.selector message).Value
                                  title = None
                                  preview = ""
                                  parent = None
                                  state = SessionRunState.Idle
                                  goal = None
                                  binding =
                                    { model = "review-model"
                                      reasoning_effort = None
                                      workdir = directory
                                      tools = [] }
                                  question = None
                                  budget_owner = "session-id"
                                  budget_limit = None
                                  balance = None
                                  instance = "fixture"
                                  revision = 0L
                                  history_position = 0L
                                  path_position = 0L
                                  active_calls = []
                                  tokens_charged = 0L
                                  blocked_calls = []
                                  running_calls = 0
                                  context =
                                    { estimated_tokens = None
                                      window_tokens = 10000L } }

                            send writer (Notification.Session session) cancellation.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                            send
                                writer
                                (Notification.Reply("session-id", "reply-call", 2L, "review answer", None))
                                cancellation.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                            presentation.WaitFor("review answer", cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("/search\r")
                            presentation.WaitFor("Find in conversation", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("review\r")

                            let searchHistory =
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

                            sendQuery
                                writer
                                "history"
                                (Request.id searchHistory)
                                """{"entries":[{"id":"call:reply-call","label":"Agent","text":"review answer"}],"cursor":null}"""
                                cancellation.Token

                            presentation.WaitFor("Agent · review answer", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")

                            presentation
                                .WaitForAbsent("Find in conversation", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push("/copy\r")

                            let copyRead =
                                expectRequest reader writer presentation cancellation.Token "copy exact reply" (function
                                    | HistoryRequest(_, body) when ClientJson.text "view" body = "record_text" -> true
                                    | _ -> false)

                            match copyRead with
                            | HistoryRequest(_, body) ->
                                Expect.equal
                                    (ClientJson.text "session_id" body)
                                    "session-id"
                                    "copy reads retained reply"

                                Expect.equal (ClientJson.text "field" body) "text" "copy requests exact text"
                            | _ -> failtest "Expected retained reply read."

                            sendQuery
                                writer
                                "history"
                                (Request.id copyRead)
                                """{"entry":"call:reply-call","field":"text","range_start":0,"range_end":13,"total_bytes":13,"complete":true,"text":"review answer"}"""
                                cancellation.Token

                            presentation
                                .WaitFor("No graphical clipboard session is available.", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push("/changes\r")

                            let changes =
                                expectRequest reader writer presentation cancellation.Token "git status" (function
                                    | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "git_status" ->
                                        true
                                    | _ -> false)

                            let changesBody =
                                JsonSerializer.Serialize
                                    {| repository = Path.GetTempPath()
                                       complete = true
                                       source_version = "status-v1"
                                       total_entries = 1
                                       entries =
                                        [| {| path = file
                                              index = " "
                                              worktree = "M"
                                              untracked = false
                                              conflicted = false
                                              renamed_from = (None: string option) |} |]
                                       cursor = "" |}

                            sendQuery writer "workspace" (Request.id changes) changesBody cancellation.Token
                            presentation.WaitFor("review-note.txt", cancellation.Token).GetAwaiter().GetResult()

                            let waitFullChanges columns lines =
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                let settled () =
                                    let rows = presentation.Screen.TrimEnd('\n').Split('\n')

                                    rows.Length = lines
                                    && rows[0].Length = columns
                                    && rows[0].StartsWith('╭')
                                    && rows[0].EndsWith('╮')
                                    && rows[lines - 1].StartsWith('╰')
                                    && rows[lines - 1].EndsWith('╯')

                                while not (settled ()) do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf
                                            "Changes did not fill %dx%d terminal. Screen:\n%s"
                                            columns
                                            lines
                                            presentation.Screen

                                    cancellation.Token.ThrowIfCancellationRequested()
                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                                Expect.isFalse
                                    (presentation.Screen.Split('\n') |> hasComposerBorder)
                                    "Changes hides the underlying composer"

                            waitFullChanges 80 24
                            presentation.Resize(60, 20)
                            waitFullChanges 60 20
                            presentation.Resize(80, 24)
                            waitFullChanges 80 24

                            focusByKeyboard "changes:list" "\t"
                            presentation.Push("\r")

                            let diff =
                                expectRequest reader writer presentation cancellation.Token "git diff" (function
                                    | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "git_diff" ->
                                        true
                                    | _ -> false)

                            match diff with
                            | WorkspaceRequest(_, body) ->
                                Expect.equal (ClientJson.text "path" body) file "selected changed file opens diff"
                            | _ -> failtest "Expected Git diff."

                            let diffText = "diff --git a/review-note.txt b/review-note.txt\n+diff marker\n"
                            let diffLength = Encoding.UTF8.GetByteCount diffText

                            let diffBody =
                                JsonSerializer.Serialize
                                    {| path = file
                                       repository = Path.GetTempPath()
                                       comparison = "index to working tree"
                                       diff = diffText
                                       range_start = 0
                                       range_end = diffLength
                                       total_bytes = diffLength
                                       source_version = "git-version-1"
                                       complete = true |}

                            sendQuery writer "workspace" (Request.id diff) diffBody cancellation.Token
                            presentation.WaitFor("diff marker", cancellation.Token).GetAwaiter().GetResult()

                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("diff marker", cancellation.Token).GetAwaiter().GetResult()

                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push("@note\r")

                            let secondSearch =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "second file search"
                                    (function
                                     | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "search" ->
                                         true
                                     | _ -> false)

                            sendQuery writer "workspace" (Request.id secondSearch) searchBody cancellation.Token
                            presentation.WaitFor(file, cancellation.Token).GetAwaiter().GetResult()

                            Expect.isTrue
                                (presentation.ScreenContains "@note")
                                "a second reference search keeps its literal token until capture"

                            presentation.Push("\u001b[B")
                            Task.Delay(50, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")

                            let secondCapture =
                                expectRequest
                                    reader
                                    writer
                                    presentation
                                    cancellation.Token
                                    "second file capture"
                                    (function
                                     | WorkspaceRequest(_, body) when ClientJson.text "operation" body = "capture" ->
                                         true
                                     | _ -> false)

                            let secondCaptureBody =
                                (WorkspaceResponseFixtures.captureFile "capture-2" file "reference text").GetRawText()

                            sendQuery writer "workspace" (Request.id secondCapture) secondCaptureBody cancellation.Token
                            presentation.WaitFor("References (1)", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u0004")

                            presentation
                                .WaitFor("Unsent references remain", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.WaitFor("References (1)", cancellation.Token).GetAwaiter().GetResult()
                            Expect.isFalse (running.IsCompleted) "Ctrl+D keeps an unsent reference draft open"
                            presentation.Push("\u0003")
                            Task.Delay(30, cancellation.Token).GetAwaiter().GetResult()
                            Expect.isFalse (running.IsCompleted) "Ctrl+C keeps an unsent reference draft open"
                            Expect.isTrue (presentation.ScreenContains "References (1)") "Ctrl+C retains the reference"
                            presentation.Push("\u001b[Z")
                            Task.Delay(50, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")
                            presentation.WaitFor("1 retained reference", cancellation.Token).GetAwaiter().GetResult()
                            focusByKeyboard "references:list" "\t"
                            presentation.Push("\r")
                            presentation.WaitFor("captured snapshot", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToMetric("reader:button:Actions", cancellation.Token)
                            presentation.Push("\r")

                            presentation.WaitFor("Remove reference", cancellation.Token).GetAwaiter().GetResult()

                            focusByKeyboard "reader-actions:button:Remove reference" "\t"
                            presentation.Push("\r")
                            presentation.WaitForAbsent("References (1)", cancellation.Token).GetAwaiter().GetResult()

                            presentation.TabToRegion("composer", cancellation.Token)

                            presentation.Push("/model\r")

                            let reopenedModel =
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

                            sendQuery writer "settings" (Request.id reopenedModel) testSettings cancellation.Token

                            presentation
                                .WaitFor("Current model: review-model", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Current model:", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("!")
                            presentation.WaitFor("Shell · local", cancellation.Token).GetAwaiter().GetResult()

                            let waitLocalText expected =
                                let deadline = DateTime.UtcNow.AddSeconds 3.

                                while presentation.FocusedEditor |> Option.map fst <> Some expected do
                                    if DateTime.UtcNow >= deadline then
                                        failtestf
                                            "Expected local command %A, got %A. Screen: %s"
                                            expected
                                            presentation.FocusedEditor
                                            presentation.Screen

                                    cancellation.Token.ThrowIfCancellationRequested()
                                    Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()

                            // The model field stays separate from a new local command.
                            waitLocalText ""

                            presentation.Push("pending-local-command")
                            waitLocalText "pending-local-command"
                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Shell · local", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("!")
                            presentation.WaitFor("Shell · local", cancellation.Token).GetAwaiter().GetResult()
                            waitLocalText "pending-local-command"
                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Shell · local", cancellation.Token).GetAwaiter().GetResult()

                            let child =
                                { session with
                                    session = "child-id"
                                    selector = "child"
                                    title = Some "Child analysis"
                                    parent = Some "session-id" }

                            send writer (Notification.Session child) cancellation.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                            presentation.Push("/sessions\r")

                            let sessionList =
                                expectRequest reader writer presentation cancellation.Token "session list" (function
                                    | Request.Sessions _ -> true
                                    | _ -> false)

                            match sessionList with
                            | Request.Sessions(_, body) ->
                                Expect.equal body.query (Some "") "Sessions starts unfiltered after conversation search"
                            | _ -> failtest "Expected Sessions query."

                            let sessionsBody =
                                JsonSerializer.Serialize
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

                            sendQuery writer "sessions" (Request.id sessionList) sessionsBody cancellation.Token
                            presentation.WaitFor("Search:", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Search: review")
                                "conversation search does not filter the Sessions list"

                            presentation.WaitFor("Show children", cancellation.Token).GetAwaiter().GetResult()
                            focusByKeyboard "sessions:button:Show children" "\t"
                            presentation.Push("\r")
                            presentation.WaitFor("Child analysis · Idle", cancellation.Token).GetAwaiter().GetResult()

                            focusByKeyboard "sessions:list" "\t"
                            presentation.Push("\u001b[B")
                            Task.Delay(20, cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\r")

                            let childHistory =
                                expectRequest reader writer presentation cancellation.Token "child history" (function
                                    | HistoryRequest(_, body) when ClientJson.text "session_id" body = "child-id" ->
                                        true
                                    | _ -> false)

                            sendQuery
                                writer
                                "history"
                                (Request.id childHistory)
                                """{"entries":[],"cursor":null}"""
                                cancellation.Token

                            // Wait for the conversation frame, not the title still visible in the Sessions picker.
                            // The compact footer can abbreviate the title, but retains the Session ID.
                            presentation.WaitFor("#chil", cancellation.Token).GetAwaiter().GetResult()
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "Describe what you want to do.")
                                "an existing empty Session does not display new-conversation guidance"

                            presentation.Push("/status\r")

                            presentation
                                .WaitFor("Conversation: Child analysis", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.WaitFor("Session: child-id", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")
                            presentation.WaitForAbsent("Copy full status", cancellation.Token).GetAwaiter().GetResult()
                            presentation.WaitForFocusedRegion("composer", cancellation.Token).GetAwaiter().GetResult()

                            let call =
                                { session = "child-id"
                                  call = "tool-call"
                                  target = (CallTargetView.Tool "demo.inspect")
                                  state = CallRunState.Running
                                  sequence = 4L

                                  arguments = Some "inspection argument marker"
                                  result = None
                                  approval = None
                                  problem = None }

                            send writer (Notification.Call call) cancellation.Token
                            |> fun work -> work.GetAwaiter().GetResult()

                            presentation.WaitFor("demo.inspect", cancellation.Token).GetAwaiter().GetResult()
                            presentation.TabToRegion("conversation", cancellation.Token)
                            presentation.Push("\r")

                            let toolDetail =
                                expectRequest reader writer presentation cancellation.Token "tool detail" (function
                                    | HistoryRequest(_, body) when ClientJson.text "record" body = "tool-call" -> true
                                    | _ -> false)

                            sendQuery
                                writer
                                "history"
                                (Request.id toolDetail)
                                """{"entries":[{"id":"call:tool-call","kind":"tool","label":"demo.inspect","text":"inspection argument marker","state":"running","call":"tool-call","sequence":4,"record":"call:tool-call","arguments":"inspection argument marker"}],"cursor":null}"""
                                cancellation.Token

                            presentation
                                .WaitFor("No output is available yet.", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            Expect.isFalse
                                (presentation.ScreenContains "inspection argument marker")
                                "ordinary tool expansion prioritizes the outcome"

                            let clickTextButton button (label: string) =
                                let rows = presentation.Screen.Split('\n')

                                let row =
                                    rows
                                    |> Array.tryFindIndex (fun line -> line.Contains(label, StringComparison.Ordinal))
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

                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push("/message actions\r")

                            presentation.WaitFor("Copy displayed output", cancellation.Token).GetAwaiter().GetResult()

                            clickTextButton 0 "Details"
                            presentation.WaitFor("Copy exact arguments", cancellation.Token).GetAwaiter().GetResult()

                            presentation
                                .WaitFor("inspection argument marker", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.Push("\u001b")

                            presentation
                                .WaitForAbsent("Copy exact arguments", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.WaitFor("Expand or collapse", cancellation.Token).GetAwaiter().GetResult()
                            presentation.Push("\u001b")

                            presentation
                                .WaitForAbsent("Expand or collapse", cancellation.Token)
                                .GetAwaiter()
                                .GetResult()

                            presentation.TabToRegion("composer", cancellation.Token)
                            presentation.Push("\u0004")

                            try
                                running.WaitAsync(TimeSpan.FromSeconds 3.).GetAwaiter().GetResult()
                            with :? TimeoutException ->
                                cancellation.Cancel()
                                failtestf "Ctrl+D did not exit the empty child composer. Screen: %s" presentation.Screen
                        finally

                            cancellation.Cancel()

                            if Directory.Exists directory then
                                Directory.Delete directory ] ]
