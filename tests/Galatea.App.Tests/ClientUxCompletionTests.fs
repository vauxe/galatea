module Galatea.App.ClientUxCompletionTests

open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.App.TerminalInteractionTests
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private waitUnit (work: Task) = work.GetAwaiter().GetResult()

let private eventually (presentation: TestPresentation) (cancellation: CancellationToken) description condition =
    let deadline = DateTime.UtcNow.AddSeconds 5.

    while not (condition ()) do
        if DateTime.UtcNow >= deadline then
            failtestf "Expected %s. Editor=%A. Screen:\n%s" description presentation.FocusedEditor presentation.Screen

        cancellation.ThrowIfCancellationRequested()
        waitUnit (Task.Delay(20, cancellation))

let private read (reader: ClientConnectionFixture) cancellation =
    reader.ReadRequest(cancellation).GetAwaiter().GetResult()

let private send (writer: ClientConnectionFixture) notification cancellation =
    waitUnit (writer.Notify(notification, cancellation))

let private respond (writer: ClientConnectionFixture) kind id (json: string) cancellation =
    use document = JsonDocument.Parse json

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

let private settings =
    SettingsFixtures.json
        """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo"],"reasoning_choices":[],"local":{"saved_enabled":true}}"""

let private sessionNotice id selector title state runningCalls =
    Notification.Session
        { session = id
          selector = selector
          title = title
          preview = ""
          parent = None
          state = state
          goal = None
          binding =
            { model = "echo"
              reasoning_effort = None
              workdir = Path.GetTempPath()
              tools = [] }
          question = None
          budget_owner = id
          budget_limit = None
          balance = None
          instance = "fixture"
          revision = 0L
          history_position = 0L
          path_position = 0L
          active_calls = []
          tokens_charged = 0L
          blocked_calls = []
          running_calls = runningCalls
          context =
            { estimated_tokens = None
              window_tokens = 10000L } }

let private nextUserRequest reader writer cancellation =
    let rec loop () =
        match read reader cancellation with
        | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
            respond writer "settings" id settings cancellation
            loop ()
        | HistoryRequest(id, _) ->
            respond writer "history" id """{"entries":[],"cursor":null}""" cancellation
            loop ()
        | request -> request

    loop ()

let private expectNoUserRequest reader writer (cancellation: CancellationToken) =
    use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
    deadline.CancelAfter(TimeSpan.FromMilliseconds 250.)

    try
        let request = nextUserRequest reader writer deadline.Token
        failtestf "Unexpected user request: %A" request
    with :? OperationCanceledException when deadline.IsCancellationRequested && not cancellation.IsCancellationRequested ->
        ()

let private clickText (presentation: TestPresentation) (label: string) =
    let rows = presentation.Screen.Split('\n')

    let row =
        rows
        |> Array.tryFindIndex (fun line -> line.Contains(label, StringComparison.Ordinal))
        |> Option.defaultWith (fun () -> failtestf "Cannot click %A. Screen:\n%s" label presentation.Screen)

    let column = rows[row].IndexOf(label, StringComparison.Ordinal) + 2
    let line = row + 1
    presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" column line column line)

let private withClient check =
    if not (OperatingSystem.IsWindows()) then
        use peer = new ClientConnectionFixture()
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

        try
            let reader = peer
            let writer = peer
            let connection = peer.Connection
            let presentation = TestPresentation(width = 110, height = 36)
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

            try
                // runClient always loads configuration before starting the UI.
                match read reader cancellation.Token with
                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                    respond writer "settings" id settings cancellation.Token
                | request -> failtestf "Expected startup settings query, got %A" request

                presentation.WaitFor("Message Galatea", cancellation.Token) |> waitUnit

                presentation.WaitForFocusedRegion("composer", cancellation.Token) |> waitUnit
                check presentation reader writer peer copies cancellation.Token
            finally
                cancellation.Cancel()
                peer.Disconnect()

                try
                    waitUnit running
                with
                | :? OperationCanceledException
                | :? IOException
                | :? AggregateException -> ()
        finally
            cancellation.Cancel()

let tests =
    testList
        "client UX completion"
        [ testList
              "integration"
              [ testCaseOnDedicatedThread "offline footer offers reconnect instead of an unavailable Send action"
                <| fun _ ->
                    withClient (fun presentation _ _ peer _ cancellation ->
                        presentation.WaitFor("Demo echo", cancellation) |> waitUnit
                        clickText presentation "Details"
                        presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                        clickText presentation "Hide notice"
                        clickText presentation "Back"
                        presentation.WaitFor("/ commands", cancellation) |> waitUnit

                        let footerGeometry () =
                            (presentation.Bounds "composer" |> Option.get).Y,
                            (presentation.Bounds "status" |> Option.get).Y,
                            (presentation.Bounds "footer.supporting" |> Option.get).Y,
                            (presentation.Bounds "footer.padding" |> Option.get).Y

                        let idleGeometry = footerGeometry ()
                        let idleRows = presentation.Screen.Split('\n')

                        Expect.isTrue
                            (String.IsNullOrWhiteSpace idleRows[idleRows.Length - 1])
                            "idle outer row is blank"

                        peer.Disconnect()
                        presentation.WaitFor("Disconnected", cancellation) |> waitUnit
                        Expect.equal (footerGeometry ()) idleGeometry "offline notice reuses the idle footer geometry"

                        let noticeRows = presentation.Screen.Split('\n')

                        Expect.isTrue
                            (String.IsNullOrWhiteSpace noticeRows[noticeRows.Length - 1])
                            "notice keeps outer blank row"

                        let offlineRows = presentation.Screen.Split('\n')
                        let offlineY = (presentation.Bounds "status" |> Option.get).Y

                        let offlineX =
                            offlineRows[offlineY].IndexOf("Disconnected", StringComparison.Ordinal)

                        Expect.isTrue (offlineX >= 0) "disconnected state remains in the footer"

                        Expect.isTrue
                            ((presentation.Cell(offlineX, offlineY) |> Option.get).Foreground.HasValue)
                            "disconnected state has attention color when the background is unknown"

                        clickText presentation "Details"
                        presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                        clickText presentation "Hide notice"
                        clickText presentation "Back"
                        presentation.WaitForAbsent("Copy full notice", cancellation) |> waitUnit
                        Expect.equal (footerGeometry ()) idleGeometry "dismissing notice preserves footer geometry"
                        presentation.TabToMetric("composer", cancellation)
                        presentation.Push("offline draft")

                        eventually presentation cancellation "offline draft entered" (fun () ->
                            presentation.FocusedEditor = Some("offline draft", 13))

                        presentation.WaitFor("Reconnect", cancellation) |> waitUnit

                        Expect.isFalse
                            (presentation.Screen.Contains "Enter Send")
                            "hint omits unavailable backend action"

                        Expect.stringContains presentation.Screen "Draft kept locally" "hint explains retained work"
                        presentation.TabToMetric("footer.reconnect", cancellation)
                        presentation.Push("\r")
                        presentation.WaitFor("No reconnect was scripted.", cancellation) |> waitUnit
                        clickText presentation "Details"
                        presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                        clickText presentation "Hide notice"
                        clickText presentation "Back"
                        presentation.WaitForAbsent("Copy full notice", cancellation) |> waitUnit
                        presentation.TabToMetric("composer", cancellation)
                        Expect.equal presentation.FocusedEditor (Some("offline draft", 13)) "recovery keeps the draft"
                        presentation.Push("\r")
                        presentation.WaitFor("reconnect before sending", cancellation) |> waitUnit
                        Expect.equal presentation.FocusedEditor (Some("offline draft", 13)) "refusal preserves editor")
                testCaseOnDedicatedThread "blocked draft keeps its Status action through keyboard focus and activation"
                <| fun _ ->
                    withClient (fun presentation _ writer _ _ cancellation ->
                        presentation.Push("/warnings\r")
                        presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                        clickText presentation "Hide notice"
                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                        send
                            writer
                            (sessionNotice "ended" "main" (Some "Finished work") SessionRunState.Ended 0)
                            cancellation

                        presentation.Push("retained draft")
                        presentation.WaitFor("Cannot send:", cancellation) |> waitUnit
                        presentation.TabToMetric("footer.status", cancellation)
                        presentation.Push("\r")
                        presentation.WaitFor("Copy full status", cancellation) |> waitUnit
                        presentation.Push("\u001b")
                        presentation.WaitForAbsent("Copy full status", cancellation) |> waitUnit
                        presentation.TabToMetric("composer", cancellation)

                        Expect.equal
                            presentation.FocusedEditor
                            (Some("retained draft", 14))
                            "inspecting the blocker preserves the unsent draft")
                testCaseOnDedicatedThread "narrow footer keeps attention actionable and explains active submission"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        presentation.Push("/warnings\r")
                        presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                        clickText presentation "Hide notice"
                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                        send
                            writer
                            (sessionNotice "active" "main" (Some "Current work") SessionRunState.Running 1)
                            cancellation

                        send
                            writer
                            (sessionNotice "waiting" "waiting" (Some "Needs attention") SessionRunState.Paused 0)
                            cancellation

                        presentation.Push("keep this draft")
                        presentation.WaitFor("Send to next request", cancellation) |> waitUnit
                        presentation.Resize(40, 16)
                        presentation.WaitFor("Send later", cancellation) |> waitUnit
                        presentation.WaitFor("!1", cancellation) |> waitUnit
                        Expect.stringContains presentation.Screen "Interrupt" "narrow footer still names interruption"
                        clickText presentation "!1"

                        match nextUserRequest reader writer cancellation with
                        | Request.Sessions(id, payload) ->
                            Expect.equal payload.attention_only true "attention is a backend filter"

                            respond writer "sessions" id "{\"entries\":[],\"cursor\":null}" cancellation
                        | request -> failtestf "Expected attention Sessions query, got %A" request

                        presentation.WaitFor("No matching Sessions.", cancellation) |> waitUnit
                        presentation.Push("\u001b")
                        presentation.WaitFor("keep this draft", cancellation) |> waitUnit

                        eventually presentation cancellation "attention source focus restored" (fun () ->
                            presentation.FocusedNode
                            |> Option.exists (fun node -> node.MetricName = "status.attention"))

                        presentation.TabToMetric("composer", cancellation)

                        eventually presentation cancellation "draft restored after attention" (fun () ->
                            presentation.FocusedEditor = Some("keep this draft", 15)))
                testCaseOnDedicatedThread
                    "local commands stream without terminal handoff and cancellation keeps the draft"
                <| fun _ ->
                    if OperatingSystem.IsLinux() then
                        withClient (fun presentation reader writer _ _ cancellation ->
                            let device = presentation.Device :?> Galatea.Terminal.TestTerminalDevice
                            let starts = device.Starts
                            let outputStart = presentation.Output.Length
                            presentation.Push("!printf '%s%s' LIVE _OUTPUT; sleep 30\r")
                            presentation.WaitFor("LIVE_OUTPUT", cancellation) |> waitUnit
                            presentation.WaitFor("running · User shell", cancellation) |> waitUnit
                            presentation.Push("next command")

                            eventually presentation cancellation "editable input while command runs" (fun () ->
                                presentation.FocusedEditor |> Option.map fst = Some "next command")

                            presentation.Resize(90, 28)
                            presentation.Push("\u0003")
                            presentation.WaitFor("Interrupted", cancellation) |> waitUnit

                            Expect.isFalse
                                (presentation.Screen.Contains("Command:", StringComparison.Ordinal))
                                "shell entry omits the routine command metadata preamble"

                            Expect.isFalse
                                (presentation.Screen.Contains("Output:", StringComparison.Ordinal))
                                "shell entry displays output without a wrapper"

                            Expect.equal device.Starts starts "command never restarts the UI terminal"
                            let rendered = presentation.Output.Substring outputStart

                            Expect.isFalse
                                (rendered.Contains "\u001b[?1049l")
                                "command never leaves the alternate screen"

                            Expect.equal
                                (presentation.FocusedEditor |> Option.map fst)
                                (Some "next command")
                                "interrupt preserves newer draft"

                            match nextUserRequest reader writer cancellation with
                            | Request.Message message ->
                                Expect.isTrue message.context_only "result does not wake the model"
                                Expect.stringContains message.text "LIVE_OUTPUT" "captured output shared"

                                send
                                    writer
                                    (Notification.Accepted(message.id, "session-id", "shell-input", 1L))
                                    cancellation
                            | other -> failtestf "Expected shared shell result, got %A" other)

                testCaseOnDedicatedThread
                    "Shell exits through empty Backspace, Escape, and a visible Message control without losing drafts"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        let shellVisible () =
                            presentation.Bounds "composer.message-mode" |> Option.isSome

                        let draft expected =
                            eventually presentation cancellation ("draft " + expected) (fun () ->
                                presentation.FocusedEditor |> Option.map fst = Some expected)

                        let enter () =
                            presentation.Push("\u0001!")
                            eventually presentation cancellation "Shell controls" shellVisible

                        let exited () =
                            eventually presentation cancellation "message mode" (fun () -> not (shellVisible ()))
                            draft "message draft"
                            Expect.equal presentation.FocusedRegion (Some "composer") "focus returns to input"

                        presentation.Push("message draft")
                        draft "message draft"
                        enter ()
                        draft ""
                        presentation.Push("\u007f")
                        exited ()

                        enter ()
                        presentation.Push("ab")
                        draft "ab"
                        presentation.Push("\u007f")
                        draft "a"
                        Expect.isTrue (shellVisible ()) "Backspace edits a nonempty shell draft"
                        presentation.Push("\u0001\u007f")
                        draft "a"
                        Expect.isTrue (shellVisible ()) "Backspace at the start of existing text does not change mode"
                        presentation.Push("\u001b")
                        exited ()

                        enter ()
                        draft "a"
                        presentation.Push("\u0005\u007f")
                        draft ""
                        Expect.isTrue (shellVisible ()) "deleting the final character keeps Shell mode"
                        presentation.Push("\u007f")
                        exited ()

                        enter ()
                        presentation.Push("kept command")
                        draft "kept command"
                        presentation.Resize(40, 16)

                        eventually presentation cancellation "visible narrow exit control" (fun () ->
                            match presentation.Bounds "composer.message-mode" with
                            | Some bounds -> bounds.X >= 0 && bounds.X + bounds.Width <= 40 && bounds.Width > 0
                            | None -> false)

                        let bounds = presentation.Bounds "composer.message-mode" |> Option.get
                        let x, y = bounds.X + 1, bounds.Y + 1
                        presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                        exited ()
                        enter ()
                        draft "kept command"
                        presentation.Push("\u001b")
                        exited ()
                        expectNoUserRequest reader writer cancellation)

                testCaseOnDedicatedThread
                    "appearance applies to the live client and returns to Auto without losing the draft"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        presentation.Push("draft")

                        eventually presentation cancellation "draft entered" (fun () ->
                            presentation.FocusedEditor = Some("draft", 5))

                        presentation.Push("\u0001/settings\r")

                        match read reader cancellation with
                        | SettingsRequest(id, _) -> respond writer "settings" id settings cancellation
                        | request -> failtestf "Expected Settings, got %A" request

                        presentation.WaitFor("Interface", cancellation) |> waitUnit
                        clickText presentation "Interface"

                        presentation.WaitFor("Appearance: High contrast light", cancellation)
                        |> waitUnit

                        Expect.stringContains presentation.Screen "Selected text" "preview includes a selection sample"

                        Expect.stringContains
                            presentation.Screen
                            "Optional field order: model, reasoning, context"
                            "preview names proposed field order"

                        let statusPreview () =
                            presentation.Screen.Split('\n')
                            |> Array.find (fun line ->
                                line.TrimStart().StartsWith("Status:", StringComparison.Ordinal))

                        Expect.stringContains (statusPreview ()) "echo" "preview uses current model value"
                        clickText presentation "model · shown"

                        presentation.WaitFor("Optional field order: reasoning, context", cancellation)
                        |> waitUnit

                        Expect.isFalse
                            ((statusPreview ()).Contains "echo")
                            "hidden field disappears from preview before Apply"

                        clickText presentation "Discard changes"

                        presentation.WaitFor("Optional field order: model, reasoning, context", cancellation)
                        |> waitUnit

                        clickText presentation "Color: Auto"

                        presentation.WaitFor("Color Off: appearance colors are inactive", cancellation)
                        |> waitUnit

                        clickText presentation "Color: Off"

                        presentation.WaitForAbsent("Color Off: appearance colors are inactive", cancellation)
                        |> waitUnit

                        clickText presentation "Appearance: High contrast light"

                        eventually presentation cancellation "light appearance is previewed" (fun () ->
                            presentation.Screen.Contains "Appearance: High contrast light · selected")

                        Expect.stringContains
                            presentation.Screen
                            "Preview — unapplied preferences"
                            "form labels preview"

                        Expect.isTrue
                            (presentation.Cell(0, 0)
                             |> Option.exists (fun cell -> not cell.Background.HasValue))
                            "preview leaves the effective terminal background unchanged"

                        clickText presentation "Apply preferences"

                        eventually presentation cancellation "explicit light background" (fun () ->
                            presentation.Cell(0, 0)
                            |> Option.exists (fun cell -> cell.Background.HasValue && cell.Background.Value.R = 255uy))

                        clickText presentation "Appearance: Auto"

                        eventually presentation cancellation "Auto is previewed" (fun () ->
                            presentation.Screen.Contains "Appearance: Auto · selected")

                        Expect.isTrue
                            (presentation.Cell(0, 0)
                             |> Option.exists (fun cell -> cell.Background.HasValue && cell.Background.Value.R = 255uy))
                            "preview keeps the applied light background"

                        clickText presentation "Discard changes"

                        eventually presentation cancellation "discard restores the applied choice" (fun () ->
                            presentation.Screen.Contains "Appearance: High contrast light · selected")

                        clickText presentation "Appearance: Auto"

                        eventually presentation cancellation "Auto draft is ready to apply" (fun () ->
                            presentation.Screen.Contains "Appearance: Auto · selected")

                        clickText presentation "Apply preferences"

                        eventually presentation cancellation "Auto background restored" (fun () ->
                            presentation.Cell(0, 0)
                            |> Option.exists (fun cell -> not cell.Background.HasValue))

                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("settings", cancellation) |> waitUnit
                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                        Expect.equal
                            presentation.FocusedEditor
                            (Some("draft", 0))
                            "appearance preserves draft and cursor"

                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread
                    "Auto colors status fields on an unknown background and Color Off restores defaults"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        let status () =
                            let rows = presentation.Screen.Split('\n')
                            let y = (presentation.Bounds "status" |> Option.get).Y
                            rows[y], y

                        let cellAt (label: string) =
                            let line, y = status ()
                            let x = line.IndexOf(label, StringComparison.Ordinal)
                            Expect.isTrue (x >= 0) (sprintf "footer contains %s" label)
                            presentation.Cell(x, y) |> Option.get

                        eventually presentation cancellation "model appears in the footer" (fun () ->
                            let line, _ = status ()
                            line.Contains("echo", StringComparison.Ordinal))

                        let line, y = status ()
                        Expect.stringContains line "New conversation" "draft identity remains visible"
                        Expect.isFalse (line.Contains "Idle") "idle state is omitted from ordinary status"
                        Expect.stringContains line "echo" "configured model remains visible"

                        let title = cellAt "New conversation"
                        let directory = cellAt (Path.GetTempPath())
                        let model = cellAt "echo"
                        let separator = cellAt " · "

                        Expect.isFalse title.Foreground.HasValue "identity keeps the ordinary foreground"
                        Expect.isFalse (title.Attributes.HasFlag TextAttributes.Bold) "identity does not use bold"
                        Expect.isTrue model.Foreground.HasValue "model uses an accent color"
                        Expect.notEqual title.Foreground model.Foreground "model is distinct from session identity"
                        Expect.isFalse directory.Foreground.HasValue "directory retains the terminal foreground"
                        Expect.isFalse separator.Foreground.HasValue "separator remains muted"

                        for x = 0 to line.Length - 1 do
                            Expect.isFalse
                                ((presentation.Cell(x, y) |> Option.get).Attributes.HasFlag TextAttributes.Bold)
                                "status fields use color without bold"

                            Expect.isFalse
                                ((presentation.Cell(x, y) |> Option.get).Background.HasValue)
                                "Auto leaves the unknown terminal background untouched"

                        presentation.Push("/settings\r")

                        match read reader cancellation with
                        | SettingsRequest(id, _) -> respond writer "settings" id settings cancellation
                        | request -> failtestf "Expected Settings, got %A" request

                        presentation.WaitFor("Interface", cancellation) |> waitUnit
                        clickText presentation "Interface"
                        presentation.WaitFor("Color: Auto", cancellation) |> waitUnit
                        clickText presentation "Color: Auto"

                        presentation.WaitFor("Color Off: appearance colors are inactive", cancellation)
                        |> waitUnit

                        clickText presentation "Apply preferences"
                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("settings", cancellation) |> waitUnit
                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                        let offLine, offY = status ()
                        Expect.stringContains offLine "New conversation" "Color Off retains status text"

                        let rows = presentation.Screen.Split('\n')
                        let composerY = rows |> Array.findIndex (fun row -> row.StartsWith("> "))
                        let rule = String.replicate rows[composerY].Length "─"
                        Expect.equal rows[composerY - 1] rule "Color Off keeps the top input boundary"
                        Expect.equal rows[composerY + 1] rule "Color Off keeps the bottom input boundary"

                        for x = 0 to offLine.Length - 1 do
                            let cell = presentation.Cell(x, offY) |> Option.get
                            Expect.isFalse cell.Foreground.HasValue "Color Off uses the terminal foreground"
                            Expect.isFalse cell.Background.HasValue "Color Off uses the terminal background")
                testCaseOnDedicatedThread "fullscreen file browsing exposes status details while preserving its query"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        presentation.Push("/files\r")

                        match nextUserRequest reader writer cancellation with
                        | WorkspaceRequest(id, _) ->
                            respond
                                writer
                                "workspace"
                                id
                                ((WorkspaceResponseFixtures.emptyDirectory (Path.GetTempPath())).GetRawText())
                                cancellation
                        | request -> failtestf "Expected file browser query, got %A" request

                        presentation.WaitFor("Status", cancellation) |> waitUnit
                        Expect.stringContains presentation.Screen "New conversation" "fullscreen keeps the target"
                        presentation.Push("\u0001\u000bneedle")

                        eventually presentation cancellation "browser query entered" (fun () ->
                            presentation.FocusedEditor = Some("needle", 6))

                        clickText presentation "Status"
                        presentation.WaitFor("Connection: connected", cancellation) |> waitUnit

                        Expect.stringContains
                            presentation.Screen
                            "Conversation: New conversation"
                            "status explains the target"

                        presentation.Push("\u001b")

                        eventually presentation cancellation "browser action focus restored" (fun () ->
                            presentation.FocusedNode
                            |> Option.exists (fun node -> node.MetricName = "browser.status"))

                        presentation.TabToMetric("files:entry:Path or name", cancellation)

                        eventually presentation cancellation "browser query restored" (fun () ->
                            presentation.FocusedEditor = Some("needle", 6))

                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread "open status details follow disconnection and copy the current state"
                <| fun _ ->
                    withClient (fun presentation reader writer peer copies cancellation ->
                        presentation.Push("/files\r")

                        match nextUserRequest reader writer cancellation with
                        | WorkspaceRequest(id, _) ->
                            respond
                                writer
                                "workspace"
                                id
                                ((WorkspaceResponseFixtures.emptyDirectory (Path.GetTempPath())).GetRawText())
                                cancellation
                        | request -> failtestf "Expected file browser query, got %A" request

                        presentation.WaitFor("Status", cancellation) |> waitUnit
                        clickText presentation "Status"
                        presentation.WaitFor("Connection: connected", cancellation) |> waitUnit
                        peer.Disconnect()
                        presentation.WaitFor("Connection: disconnected", cancellation) |> waitUnit
                        presentation.WaitFor("Last known execution:", cancellation) |> waitUnit
                        clickText presentation "Copy full status"
                        eventually presentation cancellation "updated status copied" (fun () -> copies.Count = 1)

                        Expect.stringContains
                            (copies.ToArray()[0])
                            "Connection: disconnected"
                            "copy reads current status"

                        Expect.isFalse
                            ((copies.ToArray()[0]).Contains "Connection: connected")
                            "no stale connection claim")
                testCaseOnDedicatedThread "notice details copy the complete text and Escape restores the draft"
                <| fun _ ->
                    withClient (fun presentation reader writer _ copies cancellation ->
                        presentation.Push("draft survives")

                        eventually presentation cancellation "draft entered" (fun () ->
                            presentation.FocusedEditor = Some("draft survives", 14))

                        let original =
                            "First line explains the problem.\n"
                            + String.replicate 110 "detail "
                            + "\nLast line is kept exactly: END-OF-NOTICE."

                        send
                            writer
                            (Notification.Problem
                                { id = None
                                  session = None
                                  text = original })
                            cancellation

                        presentation.WaitFor("First line explains the problem.", cancellation)
                        |> waitUnit

                        clickText presentation "Details"
                        presentation.WaitFor("Copy full notice", cancellation) |> waitUnit

                        presentation.WaitFor("First line explains the problem.", cancellation)
                        |> waitUnit

                        clickText presentation "Copy full notice"
                        eventually presentation cancellation "exact full notice copied" (fun () -> copies.Count = 1)
                        Expect.equal (copies.ToArray()) [| original |] "copy uses the full original notice"
                        presentation.Push("\u001b")
                        presentation.WaitForAbsent("Copy full notice", cancellation) |> waitUnit

                        Expect.equal
                            (presentation.FocusedNode |> Option.map _.MetricName)
                            (Some "footer.details")
                            "closing notice restores its invoking control"

                        presentation.TabToRegion("composer", cancellation)

                        Expect.equal
                            presentation.FocusedEditor
                            (Some("draft survives", 14))
                            "dismissing notice details restores the draft"

                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread "unavailable slash command explains why and Enter preserves the draft"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        presentation.Push("/copy")

                        presentation.WaitFor("Unavailable: There is no completed reply to copy.", cancellation)
                        |> waitUnit

                        Expect.equal presentation.FocusedEditor (Some("/copy", 5)) "command remains editable"
                        presentation.Push("\r")

                        presentation.WaitFor("There is no completed reply to copy.", cancellation)
                        |> waitUnit

                        Expect.equal presentation.FocusedEditor (Some("/copy", 5)) "Enter keeps the command draft"
                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread "command suggestions omit duplicates and connected reconnect actions"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        for query, expected, absent in
                            [ "/", "/clear", "/new"
                              "/status", "/status", "/connection and status"
                              "/notice", "/warnings", "/notice details"
                              "/message", "/search", "/message —"
                              "/reconnect", "No matching commands", "/reconnect —" ] do
                            presentation.Push(query)

                            eventually presentation cancellation "command query entered" (fun () ->
                                presentation.FocusedEditor = Some(query, query.Length))

                            presentation.WaitFor(expected, cancellation) |> waitUnit

                            Expect.isFalse
                                (presentation.Screen.Contains absent)
                                ("duplicate or inactive action: " + absent)

                            presentation.Push("\u0001\u000b")

                            eventually presentation cancellation "query cleared" (fun () ->
                                presentation.FocusedEditor = Some("", 0))

                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread "clear starts a fresh conversation without ending the previous Session"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        send
                            writer
                            (sessionNotice "previous-session" "main" (Some "Previous task") SessionRunState.Running 1)
                            cancellation

                        send
                            writer
                            (Notification.Reply("previous-session", "previous-call", 1L, "Earlier answer", None))
                            cancellation

                        presentation.WaitFor("Earlier answer", cancellation) |> waitUnit
                        presentation.Push("/clear\r")
                        presentation.WaitFor("New conversation", cancellation) |> waitUnit
                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                        Expect.isFalse
                            (presentation.Screen.Contains "Earlier answer")
                            "old transcript is no longer selected"

                        expectNoUserRequest reader writer cancellation

                        presentation.Push("next task\r")

                        match nextUserRequest reader writer cancellation with
                        | Request.Message message ->
                            Expect.equal message.text "next task" "the new conversation accepts input"
                            Expect.notEqual (Message.selector message) (Some "main") "input targets a fresh selector"
                        | request -> failtestf "Expected a message in the new conversation, got %A" request)
                testCaseOnDedicatedThread "status and warnings remain available after disconnection"
                <| fun _ ->
                    withClient (fun presentation _ _ peer _ cancellation ->
                        peer.Disconnect()
                        presentation.WaitFor("Disconnected", cancellation) |> waitUnit
                        presentation.Push("/status\r")
                        presentation.WaitFor("Connection: disconnected", cancellation) |> waitUnit
                        presentation.WaitFor("Copy full status", cancellation) |> waitUnit
                        presentation.Push("\u001b")
                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit
                        presentation.Push("/warnings\r")
                        presentation.WaitFor("Copy full notice", cancellation) |> waitUnit
                        Expect.stringContains presentation.Screen "Disconnected:" "notice shows the connection failure")
                testCaseOnDedicatedThread "diff opens Changes and requests the workspace Git status"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        presentation.Push("/diff\r")

                        match nextUserRequest reader writer cancellation with
                        | WorkspaceRequest(id, body) ->
                            Expect.equal (ClientJson.text "operation" body) "git_status" "diff queries Git status"

                            respond
                                writer
                                "workspace"
                                id
                                """{"repository":"/tmp","entries":[{"path":"edited.fs","index":" ","worktree":"M","untracked":false,"conflicted":false,"renamed_from":null}],"cursor":null,"complete":true,"source_version":"v1","total_entries":1}"""
                                cancellation
                        | request -> failtestf "Expected a workspace Git status query, got %A" request

                        presentation.WaitFor("edited.fs", cancellation) |> waitUnit
                        Expect.stringContains presentation.Screen "Diff: index → working tree" "Changes is open"
                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread "compact executes directly while goal keeps its explicit editor"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
                        for command in [ "/compact"; "/goal" ] do
                            presentation.Push(command)

                            eventually presentation cancellation "new command entered" (fun () ->
                                presentation.FocusedEditor = Some(command, command.Length))

                            presentation.WaitFor(
                                "Unavailable: Send the first message to create this Session.",
                                cancellation
                            )
                            |> waitUnit

                            presentation.Push("\r")

                            presentation.WaitFor("Send the first message to create this Session.", cancellation)
                            |> waitUnit

                            Expect.equal
                                presentation.FocusedEditor
                                (Some(command, command.Length))
                                "unavailable command remains editable"

                            presentation.Push("\u0001\u000b")

                            eventually presentation cancellation "command input cleared" (fun () ->
                                presentation.FocusedEditor = Some("", 0))

                        send
                            writer
                            (sessionNotice "created-session" "main" (Some "Created task") SessionRunState.Idle 0)
                            cancellation

                        presentation.WaitFor("Created task", cancellation) |> waitUnit
                        presentation.Push("/compact\r")

                        match nextUserRequest reader writer cancellation with
                        | Request.Control(_, ControlRequest.Compact target) ->
                            Expect.equal target "created-session" "compact targets the current Session directly"
                        | other -> failtestf "Expected compact, got %A" other

                        presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit
                        presentation.Push("/goal\r")
                        presentation.WaitFor("Set goal", cancellation) |> waitUnit
                        Expect.stringContains presentation.Screen "No goal is recorded" "goal opens in read mode"
                        clickText presentation "Set goal"
                        presentation.WaitFor("Objective", cancellation) |> waitUnit

                        Expect.stringContains
                            presentation.Screen
                            "Objective"
                            "explicit edit exposes the complete definition"

                        expectNoUserRequest reader writer cancellation)
                testCaseOnDedicatedThread "clicking a local reply link sends only workspace preview"
                <| fun _ ->
                    withClient (fun presentation reader writer _ _ cancellation ->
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
                              history_position = 0L
                              path_position = 0L
                              active_calls = []
                              tokens_charged = 0L
                              blocked_calls = []
                              running_calls = 0
                              context =
                                { estimated_tokens = None
                                  window_tokens = 10000L } }

                        send writer (Notification.Session session) cancellation

                        send
                            writer
                            (Notification.Reply("session-id", "call", 1L, "[open file](src/A.fs:42)", None))
                            cancellation

                        presentation.WaitFor("open file", cancellation) |> waitUnit
                        clickText presentation "open file"

                        match nextUserRequest reader writer cancellation with
                        | WorkspaceRequest(_, body) ->
                            Expect.equal (ClientJson.text "operation" body) "preview" "link requests preview"
                            Expect.equal (ClientJson.text "path" body) "src/A.fs" "link passes the relative path"
                            Expect.equal (body.GetProperty("line").GetInt64()) 42L "link passes the source line"
                        | request -> failtestf "Expected one workspace preview, got %A" request

                        expectNoUserRequest reader writer cancellation) ]
          testList
              "unit"
              [ testCase "an exact slash command outranks an action whose description contains the query"
                <| fun _ ->
                    let choice command description =
                        { command = command
                          name = command
                          description = description
                          disabledReason = None
                          run = ignore }

                    let completion =
                        CommandCompletion()
                            .Update(
                                "/copy",
                                5,
                                [ choice "notice details" "Read or copy the complete notice"
                                  choice "copy" "Copy the latest reply" ]
                            )

                    Expect.equal (completion.Selected |> Option.map _.command) (Some "copy") "Enter selects exact copy"
                    Expect.equal (completion.Exact |> Option.map _.command) (Some "copy") "exact lookup remains copy"
                testCase "link parsing keeps paths and line numbers, accepts web URLs, rejects other schemes"
                <| fun _ ->
                    Expect.equal
                        (ConversationLinks.parse "src/A.fs:42")
                        (Some(ConversationLink.File("src/A.fs", 42)))
                        "colon line suffix"

                    Expect.equal
                        (ConversationLinks.parse "src/A.fs#L7")
                        (Some(ConversationLink.File("src/A.fs", 7)))
                        "fragment line suffix"

                    Expect.equal
                        (ConversationLinks.parse "src/A.fs:2147483647")
                        (Some(ConversationLink.File("src/A.fs", System.Int32.MaxValue)))
                        "the largest supported preview line remains exact"

                    for link in [ "src/A.fs:2147483648"; "src/A.fs#L9223372036854775808" ] do
                        Expect.isNone
                            (ConversationLinks.parse link)
                            "out-of-range lines cannot wrap or fall back to line one"

                    match ConversationLinks.parse "https://example.test/a" with
                    | Some(ConversationLink.Web uri) ->
                        Expect.equal uri.AbsoluteUri "https://example.test/a" "HTTP target"
                    | other -> failtestf "Expected web target, got %A" other

                    for rejected in [ "javascript:alert(1)"; "file:///tmp/private"; "mailto:a@example.test"; "#L4" ] do
                        Expect.equal (ConversationLinks.parse rejected) None ("Reject " + rejected) ] ]
