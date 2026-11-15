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

let private waitUnit (work: Task) = task { return! work }

let private eventually (presentation: TestPresentation) (cancellation: CancellationToken) description condition =
    task {
        let deadline = DateTime.UtcNow.AddSeconds 5.

        while not (condition ()) do
            if DateTime.UtcNow >= deadline then
                failtestf
                    "Expected %s. Editor=%A. Screen:\n%s"
                    description
                    presentation.FocusedEditor
                    presentation.Screen

            cancellation.ThrowIfCancellationRequested()
            do! waitUnit (Task.Delay(20, cancellation))

        return ()
    }

let private read (reader: ClientConnectionFixture) cancellation =
    task { return! reader.ReadRequest(cancellation) }

let private send (writer: ClientConnectionFixture) notification cancellation =
    task { return! writer.Notify(notification, cancellation) }

let private respond (writer: ClientConnectionFixture) kind id (json: string) cancellation =
    task {
        use document = JsonDocument.Parse json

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
        """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"},"model_choices":["echo"],"reasoning_choices":[],"local":{}}"""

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
        task {
            let! awaited7 = read reader cancellation

            match awaited7 with
            | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                do! respond writer "settings" id settings cancellation
                return! loop ()
            | HistoryRequest(id, _) ->
                do! respond writer "history" id """{"entries":[]}""" cancellation
                return! loop ()
            | request -> return request
        }

    loop ()

let private expectNoUserRequest reader writer (cancellation: CancellationToken) =
    task {
        use deadline = CancellationTokenSource.CreateLinkedTokenSource cancellation
        deadline.CancelAfter(TimeSpan.FromMilliseconds 250.)

        try
            let! request = nextUserRequest reader writer deadline.Token
            return failtestf "Unexpected user request: %A" request
        with :? OperationCanceledException when
            deadline.IsCancellationRequested && not cancellation.IsCancellationRequested ->
            return ()
    }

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
    task {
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

                return!
                    (Galatea.TestSupport.withAsyncCleanup
                        (fun () ->
                            task {
                                let! awaited14 = read reader cancellation.Token

                                match awaited14 with
                                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                                    do! respond writer "settings" id settings cancellation.Token
                                | request -> failtestf "Expected startup settings query, got %A" request

                                do! presentation.WaitFor("Message Galatea", cancellation.Token) |> waitUnit

                                do! presentation.WaitForFocusedRegion("composer", cancellation.Token) |> waitUnit

                                return! check presentation reader writer peer copies cancellation.Token
                            })
                        (fun () ->
                            task {
                                cancellation.Cancel()
                                peer.Disconnect()

                                try
                                    return! waitUnit running
                                with
                                | :? OperationCanceledException
                                | :? IOException
                                | :? AggregateException -> return ()
                            }))
            finally
                cancellation.Cancel()
    }

let tests =
    testList
        "client UX completion"
        [ testList
              "integration"
              [ testCaseTask "offline footer offers reconnect instead of an unavailable Send action"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation _ _ peer _ cancellation ->
                                task {
                                    do! presentation.WaitFor("Demo echo", cancellation) |> waitUnit
                                    clickText presentation "Details"
                                    do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                    clickText presentation "Hide notice"
                                    clickText presentation "Back"
                                    do! presentation.WaitFor("Ctrl+P commands", cancellation) |> waitUnit

                                    let footerGeometry () =
                                        (presentation.Bounds "composer.horizon" |> Option.get).Y,
                                        (presentation.Bounds "composer" |> Option.get).Y,
                                        (presentation.Bounds "footer.supporting" |> Option.get).Y,
                                        (presentation.Bounds "footer.padding" |> Option.get).Y

                                    let idleGeometry = footerGeometry ()
                                    let idleRows = presentation.Screen.Split('\n')

                                    Expect.isTrue
                                        (String.IsNullOrWhiteSpace idleRows[idleRows.Length - 1])
                                        "idle outer row is blank"

                                    peer.Disconnect()
                                    do! presentation.WaitFor("Disconnected", cancellation) |> waitUnit

                                    Expect.equal
                                        (footerGeometry ())
                                        idleGeometry
                                        "offline notice reuses the idle footer geometry"

                                    let noticeRows = presentation.Screen.Split('\n')

                                    Expect.isTrue
                                        (String.IsNullOrWhiteSpace noticeRows[noticeRows.Length - 1])
                                        "notice keeps outer blank row"

                                    let offlineRows = presentation.Screen.Split('\n')
                                    let offlineY = (presentation.Bounds "header.ribbon" |> Option.get).Y

                                    let offlineX =
                                        offlineRows[offlineY].IndexOf("Disconnected", StringComparison.Ordinal)

                                    Expect.isTrue (offlineX >= 0) "disconnected state remains in the top ribbon"

                                    Expect.isTrue
                                        ((presentation.Cell(offlineX, offlineY) |> Option.get).Foreground.HasValue)
                                        "disconnected state has attention color when the background is unknown"

                                    clickText presentation "Details"
                                    do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                    clickText presentation "Hide notice"
                                    clickText presentation "Back"

                                    do! presentation.WaitForAbsent("Copy full notice", cancellation) |> waitUnit


                                    Expect.equal
                                        (footerGeometry ())
                                        idleGeometry
                                        "dismissing notice preserves footer geometry"

                                    do! presentation.TabToMetric("composer", cancellation)
                                    presentation.Push("offline draft")

                                    do!
                                        eventually presentation cancellation "offline draft entered" (fun () ->
                                            presentation.FocusedEditor = Some("offline draft", 13))

                                    do! presentation.WaitFor("Reconnect", cancellation) |> waitUnit

                                    Expect.isFalse
                                        (presentation.Screen.Contains "Enter Send")
                                        "hint omits unavailable backend action"

                                    Expect.stringContains
                                        presentation.Screen
                                        "Draft kept locally"
                                        "hint explains retained work"

                                    do! presentation.TabToMetric("footer.reconnect", cancellation)
                                    presentation.Push("\r")

                                    do! presentation.WaitFor("No reconnect was scripted.", cancellation) |> waitUnit

                                    clickText presentation "Details"
                                    do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                    clickText presentation "Hide notice"
                                    clickText presentation "Back"

                                    do! presentation.WaitForAbsent("Copy full notice", cancellation) |> waitUnit

                                    do! presentation.TabToMetric("composer", cancellation)

                                    Expect.equal
                                        presentation.FocusedEditor
                                        (Some("offline draft", 13))
                                        "recovery keeps the draft"

                                    presentation.Push("\r")

                                    do! presentation.WaitFor("reconnect before sending", cancellation) |> waitUnit


                                    return
                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("offline draft", 13))
                                            "refusal preserves editor"
                                })

                    }
                testCaseTask "blocked draft keeps its Status action through keyboard focus and activation"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation _ writer _ _ cancellation ->
                                task {
                                    presentation.Push("\u0010warnings\r")
                                    do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                    clickText presentation "Hide notice"
                                    presentation.Push("\u001b")

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                    do!
                                        send
                                            writer
                                            (sessionNotice
                                                "ended"
                                                "main"
                                                (Some "Finished work")
                                                SessionRunState.Ended
                                                0)
                                            cancellation

                                    presentation.Push("retained draft")
                                    do! presentation.WaitFor("Cannot send:", cancellation) |> waitUnit
                                    do! presentation.TabToMetric("footer.status", cancellation)
                                    presentation.Push("\r")
                                    do! presentation.WaitFor("Copy full status", cancellation) |> waitUnit
                                    presentation.Push("\u001b")

                                    do! presentation.WaitForAbsent("Copy full status", cancellation) |> waitUnit

                                    do! presentation.TabToMetric("composer", cancellation)

                                    return
                                        Expect.equal
                                            presentation.FocusedEditor
                                            (Some("retained draft", 14))
                                            "inspecting the blocker preserves the unsent draft"
                                })

                    }
                testCaseTask "narrow footer keeps attention actionable and explains active submission"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    presentation.Push("\u0010warnings\r")
                                    do! presentation.WaitFor("Hide notice", cancellation) |> waitUnit
                                    clickText presentation "Hide notice"
                                    presentation.Push("\u001b")

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                    do!
                                        send
                                            writer
                                            (sessionNotice
                                                "active"
                                                "main"
                                                (Some "Current work")
                                                SessionRunState.Running
                                                1)
                                            cancellation


                                    do!
                                        send
                                            writer
                                            (sessionNotice
                                                "waiting"
                                                "waiting"
                                                (Some "Needs attention")
                                                SessionRunState.Paused
                                                0)
                                            cancellation

                                    presentation.Push("keep this draft")

                                    do! presentation.WaitFor("Send to next request", cancellation) |> waitUnit

                                    presentation.Resize(40, 16)
                                    do! presentation.WaitFor("Send later", cancellation) |> waitUnit
                                    do! presentation.WaitFor("!1", cancellation) |> waitUnit

                                    Expect.stringContains
                                        presentation.Screen
                                        "Interrupt"
                                        "narrow footer still names interruption"

                                    clickText presentation "!1"
                                    let! awaited28 = nextUserRequest reader writer cancellation

                                    match awaited28 with
                                    | Request.Sessions(id, payload) ->
                                        Expect.equal payload.attention_only true "attention is a backend filter"
                                        do! respond writer "sessions" id "{\"entries\":[]}" cancellation
                                    | request -> failtestf "Expected attention Sessions query, got %A" request

                                    do! presentation.WaitFor("No matching Sessions.", cancellation) |> waitUnit

                                    presentation.Push("\u001b")
                                    do! presentation.WaitFor("keep this draft", cancellation) |> waitUnit

                                    do!
                                        eventually
                                            presentation
                                            cancellation
                                            "attention source focus restored"
                                            (fun () ->
                                                presentation.FocusedNode
                                                |> Option.exists (fun node -> node.MetricName = "status.attention"))

                                    do! presentation.TabToMetric("composer", cancellation)

                                    return!
                                        eventually
                                            presentation
                                            cancellation
                                            "draft restored after attention"
                                            (fun () -> presentation.FocusedEditor = Some("keep this draft", 15))

                                })

                    }
                testCaseTask "local commands stream without terminal handoff and cancellation keeps the draft"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            do!
                                withClient (fun presentation reader writer _ _ cancellation ->
                                    task {
                                        let device = presentation.Device :?> Galatea.Terminal.TestTerminalDevice
                                        let starts = device.Starts
                                        let outputStart = presentation.Output.Length
                                        presentation.Push("!printf '%s%s' LIVE _OUTPUT; sleep 30\r")
                                        do! presentation.WaitFor("LIVE_OUTPUT", cancellation) |> waitUnit

                                        do! presentation.WaitFor("running · User shell", cancellation) |> waitUnit

                                        presentation.Push("next command")

                                        do!
                                            eventually
                                                presentation
                                                cancellation
                                                "editable input while command runs"
                                                (fun () ->
                                                    presentation.FocusedEditor |> Option.map fst = Some "next command")

                                        presentation.Resize(90, 28)
                                        presentation.Push("\u0003")
                                        do! presentation.WaitFor("Interrupted", cancellation) |> waitUnit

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

                                        let! awaited35 = nextUserRequest reader writer cancellation

                                        match awaited35 with
                                        | Request.Message message ->
                                            Expect.isTrue message.context_only "result does not wake the model"
                                            Expect.stringContains message.text "LIVE_OUTPUT" "captured output shared"

                                            return!
                                                send
                                                    writer
                                                    (Notification.Accepted(message.id, "session-id", "shell-input", 1L))
                                                    cancellation

                                        | other -> return failtestf "Expected shared shell result, got %A" other
                                    })

                    }

                testCaseTask
                    "Shell exits through empty Backspace, Escape, and a visible Message control without losing drafts"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    let shellVisible () =
                                        presentation.Bounds "composer.message-mode" |> Option.isSome

                                    let draft expected =
                                        task {
                                            return!
                                                eventually presentation cancellation ("draft " + expected) (fun () ->
                                                    presentation.FocusedEditor |> Option.map fst = Some expected)

                                        }

                                    let enter () =
                                        task {
                                            presentation.Push("\u0001!")

                                            return! eventually presentation cancellation "Shell controls" shellVisible

                                        }

                                    let exited () =
                                        task {
                                            do!
                                                eventually presentation cancellation "message mode" (fun () ->
                                                    not (shellVisible ()))

                                            do! draft "message draft"

                                            return
                                                Expect.equal
                                                    presentation.FocusedRegion
                                                    (Some "composer")
                                                    "focus returns to input"
                                        }

                                    presentation.Push("message draft")
                                    do! draft "message draft"
                                    do! enter ()
                                    do! draft ""
                                    presentation.Push("\u007f")
                                    do! exited ()
                                    do! enter ()
                                    presentation.Push("ab")
                                    do! draft "ab"
                                    presentation.Push("\u007f")
                                    do! draft "a"
                                    Expect.isTrue (shellVisible ()) "Backspace edits a nonempty shell draft"
                                    presentation.Push("\u0001\u007f")
                                    do! draft "a"

                                    Expect.isTrue
                                        (shellVisible ())
                                        "Backspace at the start of existing text does not change mode"

                                    presentation.Push("\u001b")
                                    do! exited ()
                                    do! enter ()
                                    do! draft "a"
                                    presentation.Push("\u0005\u007f")
                                    do! draft ""
                                    Expect.isTrue (shellVisible ()) "deleting the final character keeps Shell mode"
                                    presentation.Push("\u007f")
                                    do! exited ()
                                    do! enter ()
                                    presentation.Push("kept command")
                                    do! draft "kept command"
                                    presentation.Resize(40, 16)

                                    do!
                                        eventually presentation cancellation "visible narrow exit control" (fun () ->
                                            match presentation.Bounds "composer.message-mode" with
                                            | Some bounds ->
                                                bounds.X >= 0 && bounds.X + bounds.Width <= 40 && bounds.Width > 0
                                            | None -> false)

                                    let bounds = presentation.Bounds "composer.message-mode" |> Option.get
                                    let x, y = bounds.X + 1, bounds.Y + 1
                                    presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
                                    do! exited ()
                                    do! enter ()
                                    do! draft "kept command"
                                    presentation.Push("\u001b")
                                    do! exited ()
                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }

                testCaseTask "appearance applies to the live client and returns to Auto without losing the draft"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    presentation.Push("draft")

                                    do!
                                        eventually presentation cancellation "draft entered" (fun () ->
                                            presentation.FocusedEditor = Some("draft", 5))

                                    presentation.Push("\u0001\u0010settings\r")
                                    let! awaited65 = read reader cancellation

                                    match awaited65 with
                                    | SettingsRequest(id, _) -> do! respond writer "settings" id settings cancellation
                                    | request -> failtestf "Expected Settings, got %A" request

                                    do! presentation.WaitFor("Interface", cancellation) |> waitUnit
                                    clickText presentation "Interface"

                                    do!
                                        presentation.WaitFor("Appearance: High contrast light", cancellation)
                                        |> waitUnit


                                    Expect.stringContains
                                        presentation.Screen
                                        "Selected text"
                                        "preview includes a selection sample"

                                    let statusPreview () =
                                        presentation.Screen.Split('\n')
                                        |> Array.find (fun line -> line.Contains("Horizon:", StringComparison.Ordinal))

                                    Expect.stringContains (statusPreview ()) "echo" "preview uses current model value"
                                    clickText presentation "Symbols: Unicode"
                                    do! presentation.WaitFor("> Running", cancellation) |> waitUnit
                                    clickText presentation "Discard changes"
                                    do! presentation.WaitFor("› Running", cancellation) |> waitUnit
                                    clickText presentation "Color: Auto"

                                    do!
                                        presentation.WaitFor("Color Off: appearance colors are inactive", cancellation)
                                        |> waitUnit

                                    clickText presentation "Color: Off"

                                    do!
                                        presentation.WaitForAbsent(
                                            "Color Off: appearance colors are inactive",
                                            cancellation
                                        )
                                        |> waitUnit

                                    clickText presentation "Appearance: High contrast light"

                                    do!
                                        eventually presentation cancellation "light appearance is previewed" (fun () ->
                                            presentation.Screen.Contains "Appearance: High contrast light · selected")


                                    Expect.stringContains
                                        presentation.Screen
                                        "Preview — unapplied preferences"
                                        "form labels preview"

                                    Expect.isTrue
                                        (presentation.Cell(0, 1)
                                         |> Option.exists (fun cell -> not cell.Background.HasValue))
                                        "preview leaves the effective terminal background unchanged"

                                    clickText presentation "Apply preferences"

                                    do!
                                        eventually presentation cancellation "explicit light background" (fun () ->
                                            presentation.Cell(0, 1)
                                            |> Option.exists (fun cell ->
                                                cell.Background.HasValue && cell.Background.Value.R = 255uy))

                                    clickText presentation "Appearance: Auto"

                                    do!
                                        eventually presentation cancellation "Auto is previewed" (fun () ->
                                            presentation.Screen.Contains "Appearance: Auto · selected")


                                    Expect.isTrue
                                        (presentation.Cell(0, 1)
                                         |> Option.exists (fun cell ->
                                             cell.Background.HasValue && cell.Background.Value.R = 255uy))
                                        "preview keeps the applied light background"

                                    clickText presentation "Discard changes"

                                    do!
                                        eventually
                                            presentation
                                            cancellation
                                            "discard restores the applied choice"
                                            (fun () ->
                                                presentation.Screen.Contains
                                                    "Appearance: High contrast light · selected")

                                    clickText presentation "Appearance: Auto"

                                    do!
                                        eventually presentation cancellation "Auto draft is ready to apply" (fun () ->
                                            presentation.Screen.Contains "Appearance: Auto · selected")

                                    clickText presentation "Apply preferences"

                                    do!
                                        eventually presentation cancellation "Auto background restored" (fun () ->
                                            presentation.Cell(0, 1)
                                            |> Option.exists (fun cell -> not cell.Background.HasValue))

                                    presentation.Push("\u001b")

                                    do! presentation.WaitFor("Current Session", cancellation) |> waitUnit

                                    presentation.Push("\u001b")

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                    Expect.equal
                                        presentation.FocusedEditor
                                        (Some("draft", 0))
                                        "appearance preserves draft and cursor"

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "Auto colors status fields on an unknown background and Color Off restores defaults"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    let ribbon () =
                                        let rows = presentation.Screen.Split('\n')
                                        let y = (presentation.Bounds "header.ribbon" |> Option.get).Y
                                        rows[y], y

                                    let horizon () =
                                        let rows = presentation.Screen.Split('\n')
                                        let y = (presentation.Bounds "composer.horizon" |> Option.get).Y
                                        rows[y], y

                                    let cellIn (line: string, y) (label: string) =
                                        let x = line.IndexOf(label, StringComparison.Ordinal)
                                        Expect.isTrue (x >= 0) (sprintf "row contains %s: %s" label line)
                                        presentation.Cell(x, y) |> Option.get

                                    do!
                                        eventually presentation cancellation "model appears in the horizon" (fun () ->
                                            let line, _ = horizon ()
                                            line.Contains("echo", StringComparison.Ordinal))

                                    let ribbonLine, ribbonY = ribbon ()
                                    let horizonLine, horizonY = horizon ()

                                    Expect.stringContains
                                        ribbonLine
                                        "New conversation"
                                        "draft identity remains visible"

                                    Expect.isFalse (ribbonLine.Contains "Idle") "idle state is omitted from top ribbon"
                                    Expect.stringContains horizonLine "echo" "configured model remains visible"
                                    let title = cellIn (ribbonLine, ribbonY) "New conversation"
                                    let directory = cellIn (ribbonLine, ribbonY) (Path.GetTempPath())
                                    let model = cellIn (horizonLine, horizonY) "echo"
                                    let divider = cellIn (horizonLine, horizonY) "─"
                                    Expect.isFalse title.Foreground.HasValue "identity keeps the ordinary foreground"

                                    Expect.isFalse
                                        (title.Attributes.HasFlag TextAttributes.Bold)
                                        "identity does not use bold"

                                    Expect.isTrue model.Foreground.HasValue "model uses an accent color"

                                    Expect.notEqual
                                        title.Foreground
                                        model.Foreground
                                        "model is distinct from session identity"

                                    Expect.isFalse
                                        directory.Foreground.HasValue
                                        "directory retains the terminal foreground"

                                    Expect.isFalse divider.Foreground.HasValue "divider remains muted"

                                    for line, y in [ ribbonLine, ribbonY; horizonLine, horizonY ] do
                                        for x = 0 to line.Length - 1 do
                                            Expect.isFalse
                                                ((presentation.Cell(x, y) |> Option.get).Attributes.HasFlag
                                                    TextAttributes.Bold)
                                                "status fields use color without bold"

                                            Expect.isFalse
                                                ((presentation.Cell(x, y) |> Option.get).Background.HasValue)
                                                "Auto leaves the unknown terminal background untouched"

                                    presentation.Push("\u0001\u0010settings\r")
                                    let! awaited76 = read reader cancellation

                                    match awaited76 with
                                    | SettingsRequest(id, _) -> do! respond writer "settings" id settings cancellation
                                    | request -> failtestf "Expected Settings, got %A" request

                                    do! presentation.WaitFor("Interface", cancellation) |> waitUnit
                                    clickText presentation "Interface"
                                    do! presentation.WaitFor("Color: Auto", cancellation) |> waitUnit
                                    clickText presentation "Color: Auto"

                                    do!
                                        presentation.WaitFor("Color Off: appearance colors are inactive", cancellation)
                                        |> waitUnit

                                    clickText presentation "Apply preferences"

                                    do! presentation.WaitFor("Applied for this client.", cancellation) |> waitUnit

                                    presentation.Push("\u001b")

                                    do! presentation.WaitFor("Current Session", cancellation) |> waitUnit

                                    presentation.Push("\u001b")

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                                    let ribbon () =
                                        let rows = presentation.Screen.Split('\n')
                                        let y = (presentation.Bounds "header.ribbon" |> Option.get).Y
                                        rows[y], y

                                    let offLine, offY = ribbon ()

                                    let horizonLine, horizonY =
                                        let rows = presentation.Screen.Split('\n')
                                        let y = (presentation.Bounds "composer.horizon" |> Option.get).Y
                                        rows[y], y

                                    Expect.stringContains offLine "New conversation" "Color Off retains ribbon text"
                                    let rows = presentation.Screen.Split('\n')
                                    let composerY = rows |> Array.findIndex (fun row -> row.StartsWith("┃ "))
                                    let rule = String.replicate rows[composerY].Length "─"

                                    Expect.isTrue
                                        (rows[composerY - 1].StartsWith("─"))
                                        "Color Off keeps the horizon boundary"

                                    Expect.equal rows[composerY + 1] rule "Color Off keeps the bottom input boundary"

                                    for x = 0 to offLine.Length - 1 do
                                        let cell = presentation.Cell(x, offY) |> Option.get

                                        Expect.isFalse
                                            cell.Foreground.HasValue
                                            "Color Off uses the terminal foreground"

                                        Expect.isFalse
                                            cell.Background.HasValue
                                            "Color Off uses the terminal background"

                                    for x = 0 to horizonLine.Length - 1 do
                                        let cell = presentation.Cell(x, horizonY) |> Option.get

                                        Expect.isFalse
                                            cell.Foreground.HasValue
                                            "Color Off horizon uses the terminal foreground"

                                        Expect.isFalse
                                            cell.Background.HasValue
                                            "Color Off horizon uses the terminal background"

                                    return ()
                                })

                    }
                testCaseTask "fullscreen file browsing exposes status details while preserving its query"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    presentation.Push("\u0010files\r")
                                    let! awaited79 = nextUserRequest reader writer cancellation

                                    match awaited79 with
                                    | WorkspaceRequest(id, _) ->
                                        do!
                                            respond
                                                writer
                                                "workspace"
                                                id
                                                ((WorkspaceResponseFixtures.emptyDirectory (Path.GetTempPath()))
                                                    .GetRawText())
                                                cancellation

                                    | request -> failtestf "Expected file browser query, got %A" request

                                    do! presentation.WaitFor("Path or name", cancellation) |> waitUnit

                                    Expect.stringContains
                                        presentation.Screen
                                        "New conversation"
                                        "fullscreen keeps the target"

                                    presentation.Push("\u0001\u000bneedle")

                                    do!
                                        eventually presentation cancellation "browser query entered" (fun () ->
                                            presentation.FocusedEditor = Some("needle", 6))

                                    presentation.Push("\u0010status\r")

                                    do! presentation.WaitFor("Connection: connected", cancellation) |> waitUnit


                                    Expect.stringContains
                                        presentation.Screen
                                        "Conversation: New conversation"
                                        "status explains the target"

                                    presentation.Push("\u001b")

                                    do!
                                        eventually presentation cancellation "browser query restored" (fun () ->
                                            presentation.FocusedNode
                                            |> Option.exists (fun node ->
                                                node.MetricName = "files:entry:Path or name")
                                            && presentation.FocusedEditor = Some("needle", 6))

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "open status details follow disconnection and copy the current state"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer peer copies cancellation ->
                                task {
                                    presentation.Push("\u0010files\r")
                                    let! awaited87 = nextUserRequest reader writer cancellation

                                    match awaited87 with
                                    | WorkspaceRequest(id, _) ->
                                        do!
                                            respond
                                                writer
                                                "workspace"
                                                id
                                                ((WorkspaceResponseFixtures.emptyDirectory (Path.GetTempPath()))
                                                    .GetRawText())
                                                cancellation

                                    | request -> failtestf "Expected file browser query, got %A" request

                                    do! presentation.WaitFor("Path or name", cancellation) |> waitUnit
                                    presentation.Push("\u0010status\r")

                                    do! presentation.WaitFor("Connection: connected", cancellation) |> waitUnit

                                    peer.Disconnect()

                                    do! presentation.WaitFor("Connection: disconnected", cancellation) |> waitUnit


                                    do! presentation.WaitFor("Last known execution:", cancellation) |> waitUnit

                                    clickText presentation "Copy full status"

                                    do!
                                        eventually presentation cancellation "updated status copied" (fun () ->
                                            copies.Count = 1)


                                    Expect.stringContains
                                        (copies.ToArray()[0])
                                        "Connection: disconnected"
                                        "copy reads current status"

                                    return
                                        Expect.isFalse
                                            ((copies.ToArray()[0]).Contains "Connection: connected")
                                            "no stale connection claim"
                                })

                    }
                testCaseTask "notice details copy the complete text and Escape restores the draft"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ copies cancellation ->
                                task {
                                    presentation.Push("draft survives")

                                    do!
                                        eventually presentation cancellation "draft entered" (fun () ->
                                            presentation.FocusedEditor = Some("draft survives", 14))


                                    let original =
                                        "First line explains the problem.\n"
                                        + String.replicate 110 "detail "
                                        + "\nLast line is kept exactly: END-OF-NOTICE."

                                    do!
                                        send
                                            writer
                                            (Notification.Problem
                                                { id = None
                                                  session = None
                                                  text = original })
                                            cancellation


                                    do!
                                        presentation.WaitFor("First line explains the problem.", cancellation)
                                        |> waitUnit

                                    clickText presentation "Details"
                                    do! presentation.WaitFor("Copy full notice", cancellation) |> waitUnit

                                    do!
                                        presentation.WaitFor("First line explains the problem.", cancellation)
                                        |> waitUnit

                                    clickText presentation "Copy full notice"

                                    do!
                                        eventually presentation cancellation "exact full notice copied" (fun () ->
                                            copies.Count = 1)

                                    Expect.equal (copies.ToArray()) [| original |] "copy uses the full original notice"
                                    presentation.Push("\u001b")

                                    do! presentation.WaitForAbsent("Copy full notice", cancellation) |> waitUnit


                                    Expect.equal
                                        (presentation.FocusedNode |> Option.map _.MetricName)
                                        (Some "footer.details")
                                        "closing notice restores its invoking control"

                                    do! presentation.TabToRegion("composer", cancellation)

                                    Expect.equal
                                        presentation.FocusedEditor
                                        (Some("draft survives", 14))
                                        "dismissing notice details restores the draft"

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "unavailable command in omni-palette explains why and Enter keeps the composer draft"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    presentation.Push("unsent draft")

                                    do!
                                        eventually presentation cancellation "composer draft entered" (fun () ->
                                            presentation.FocusedEditor = Some("unsent draft", 12))

                                    presentation.Push("\u0010copy")

                                    do!
                                        presentation.WaitFor(
                                            "Copy reply — Unavailable: There is no completed reply to copy.",
                                            cancellation
                                        )
                                        |> waitUnit

                                    presentation.Push("\r")

                                    do!
                                        presentation.WaitFor("There is no completed reply to copy.", cancellation)
                                        |> waitUnit

                                    do!
                                        eventually presentation cancellation "composer keeps unsent draft" (fun () ->
                                            presentation.FocusedEditor = Some("unsent draft", 12))

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "command suggestions omit duplicates and connected reconnect actions"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    presentation.Push("\u0010")

                                    do!
                                        eventually presentation cancellation "omni-palette focused" (fun () ->
                                            presentation.FocusedRegion = Some "omni")

                                    for query, expected, absent in
                                        [ "", "New session —", "/new"
                                          "status", "Status —", "Connection and status"
                                          "notice", "Warnings —", "Notice details"
                                          "message", "Search —", "Message —"
                                          "reconnect", "No matching commands", "Reconnect —" ] do
                                        if query <> "" then
                                            presentation.Push(query)

                                            do!
                                                eventually presentation cancellation "command query entered" (fun () ->
                                                    presentation.FocusedEditor = Some(query, query.Length))

                                        do! presentation.WaitFor(expected, cancellation) |> waitUnit

                                        Expect.isFalse
                                            (presentation.Screen.Contains absent)
                                            ("duplicate or inactive action: " + absent)

                                        if query <> "" then
                                            presentation.Push("\u0001\u000b")

                                            do!
                                                eventually presentation cancellation "query cleared" (fun () ->
                                                    presentation.FocusedEditor = Some("", 0))

                                    presentation.Push("\u001b")

                                    do!
                                        eventually presentation cancellation "omni-palette closed" (fun () ->
                                            presentation.FocusedRegion = Some "composer")


                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "clear starts a fresh conversation without ending the previous Session"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    do!
                                        send
                                            writer
                                            (sessionNotice
                                                "previous-session"
                                                "main"
                                                (Some "Previous task")
                                                SessionRunState.Running
                                                1)
                                            cancellation


                                    do!
                                        send
                                            writer
                                            (Notification.Reply(
                                                "previous-session",
                                                "previous-call",
                                                1L,
                                                "Earlier answer",
                                                None
                                            ))
                                            cancellation

                                    do! presentation.WaitFor("Earlier answer", cancellation) |> waitUnit
                                    presentation.Push("\u0010new session\r")
                                    do! presentation.WaitFor("New conversation", cancellation) |> waitUnit

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit


                                    Expect.isFalse
                                        (presentation.Screen.Contains "Earlier answer")
                                        "old transcript is no longer selected"

                                    do! expectNoUserRequest reader writer cancellation
                                    presentation.Push("next task\r")
                                    let! awaited106 = nextUserRequest reader writer cancellation

                                    match awaited106 with
                                    | Request.Message message ->
                                        Expect.equal message.text "next task" "the new conversation accepts input"

                                        return
                                            Expect.notEqual
                                                (Message.selector message)
                                                (Some "main")
                                                "input targets a fresh selector"
                                    | request ->
                                        return failtestf "Expected a message in the new conversation, got %A" request
                                })

                    }
                testCaseTask "status and warnings remain available after disconnection"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation _ _ peer _ cancellation ->
                                task {
                                    peer.Disconnect()
                                    do! presentation.WaitFor("Disconnected", cancellation) |> waitUnit
                                    presentation.Push("\u0010status\r")

                                    do! presentation.WaitFor("Connection: disconnected", cancellation) |> waitUnit

                                    do! presentation.WaitFor("Copy full status", cancellation) |> waitUnit
                                    presentation.Push("\u001b")

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                                    presentation.Push("\u0010warnings\r")
                                    do! presentation.WaitFor("Copy full notice", cancellation) |> waitUnit

                                    return
                                        Expect.stringContains
                                            presentation.Screen
                                            "Disconnected:"
                                            "notice shows the connection failure"
                                })

                    }
                testCaseTask "diff opens Changes and requests the workspace Git status"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    presentation.Push("\u0010diff\r")
                                    let! awaited109 = nextUserRequest reader writer cancellation

                                    match awaited109 with
                                    | WorkspaceRequest(id, body) ->
                                        Expect.equal
                                            (ClientJson.text "operation" body)
                                            "git_status"
                                            "diff queries Git status"

                                        do!
                                            respond
                                                writer
                                                "workspace"
                                                id
                                                """{"repository":"/tmp","entries":[{"path":"edited.fs","index":" ","worktree":"M","untracked":false,"conflicted":false}],"complete":true,"source_version":"v1","total_entries":1}"""
                                                cancellation

                                    | request -> failtestf "Expected a workspace Git status query, got %A" request

                                    do! presentation.WaitFor("edited.fs", cancellation) |> waitUnit

                                    Expect.stringContains
                                        presentation.Screen
                                        "Diff: index → working tree"
                                        "Changes is open"

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "compact executes directly while goal keeps its explicit editor"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    for command in [ "compact"; "goal" ] do
                                        presentation.Push("\u0010" + command)

                                        do!
                                            eventually presentation cancellation "omni command entered" (fun () ->
                                                presentation.FocusedRegion = Some "omni"
                                                && presentation.FocusedEditor = Some(command, command.Length))


                                        do!
                                            presentation.WaitFor(
                                                "Unavailable: Send the first message to create this Session.",
                                                cancellation
                                            )
                                            |> waitUnit

                                        presentation.Push("\r")

                                        do!
                                            presentation.WaitFor(
                                                "Send the first message to create this Session.",
                                                cancellation
                                            )
                                            |> waitUnit

                                        do!
                                            eventually presentation cancellation "composer restored empty" (fun () ->
                                                presentation.FocusedRegion = Some "composer"
                                                && presentation.FocusedEditor = Some("", 0))


                                    do!
                                        send
                                            writer
                                            (sessionNotice
                                                "created-session"
                                                "main"
                                                (Some "Created task")
                                                SessionRunState.Idle
                                                0)
                                            cancellation

                                    do! presentation.WaitFor("Created task", cancellation) |> waitUnit
                                    presentation.Push("\u0010compact\r")
                                    let! awaited116 = nextUserRequest reader writer cancellation

                                    match awaited116 with
                                    | Request.Control(_, ControlRequest.Compact target) ->
                                        Expect.equal
                                            target
                                            "created-session"
                                            "compact targets the current Session directly"
                                    | other -> failtestf "Expected compact, got %A" other

                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit

                                    presentation.Push("\u0010goal\r")
                                    do! presentation.WaitFor("Set goal", cancellation) |> waitUnit

                                    Expect.stringContains
                                        presentation.Screen
                                        "No goal is recorded"
                                        "goal opens in read mode"

                                    clickText presentation "Set goal"
                                    do! presentation.WaitFor("Objective", cancellation) |> waitUnit

                                    Expect.stringContains
                                        presentation.Screen
                                        "Objective"
                                        "explicit edit exposes the complete definition"

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    }
                testCaseTask "clicking a local reply link sends only workspace preview"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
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

                                    do! send writer (Notification.Session session) cancellation

                                    do!
                                        send
                                            writer
                                            (Notification.Reply(
                                                "session-id",
                                                "call",
                                                1L,
                                                "[open file](src/A.fs:42)",
                                                None
                                            ))
                                            cancellation

                                    do! presentation.WaitFor("open file", cancellation) |> waitUnit
                                    clickText presentation "open file"
                                    let! awaited121 = nextUserRequest reader writer cancellation

                                    match awaited121 with
                                    | WorkspaceRequest(_, body) ->
                                        Expect.equal
                                            (ClientJson.text "operation" body)
                                            "preview"
                                            "link requests preview"

                                        Expect.equal
                                            (ClientJson.text "path" body)
                                            "src/A.fs"
                                            "link passes the relative path"

                                        Expect.equal
                                            (body.GetProperty("line").GetInt64())
                                            42L
                                            "link passes the source line"
                                    | request -> failtestf "Expected one workspace preview, got %A" request

                                    return! expectNoUserRequest reader writer cancellation
                                })

                    } ]
          testList
              "unit"
              [ testCase "an exact command outranks an action whose description contains the query"
                <| fun _ ->
                    let choice name description =
                        { name = name
                          description = description
                          disabledReason = None
                          run = ignore }

                    let completion =
                        CommandCompletion()
                            .UpdateQuery(
                                "copy",
                                [ choice "notice details" "Read or copy the complete notice"
                                  choice "copy" "Copy the latest reply" ]
                            )

                    Expect.equal (completion.Selected |> Option.map _.name) (Some "copy") "Enter selects exact copy"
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
