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

let private withClientPreferences (preferences: ClientPreferences option) check =
    task {
        if not (OperatingSystem.IsWindows()) then
            use peer = new ClientConnectionFixture()
            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

            let prefRoot =
                preferences
                |> Option.map (fun value ->
                    let dir =
                        Path.Combine(Path.GetTempPath(), "galatea-ux-prefs-" + Guid.NewGuid().ToString("N"))

                    Directory.CreateDirectory dir |> ignore
                    let path = Path.Combine(dir, "tui.json")

                    match ClientPreferences.save path value with
                    | Ok() -> dir, path
                    | Error err -> failtestf "Failed to write test preferences: %s" err)

            try
                let reader = peer
                let writer = peer
                let connection = peer.Connection
                let presentation = TestPresentation(width = 110, height = 36)
                let copies = ConcurrentQueue<string>()

                let running =
                    TerminalClient.runWithPreferences
                        presentation.Device
                        presentation.Attach
                        (fun text ->
                            copies.Enqueue text
                            Ok())
                        (prefRoot |> Option.map snd)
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

                prefRoot
                |> Option.iter (fun (dir, _) ->
                    if Directory.Exists dir then
                        Directory.Delete(dir, true))
    }

let private withClient check = withClientPreferences None check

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
                                    do! presentation.WaitForFocusedRegion("composer", cancellation) |> waitUnit
                                    do! presentation.WaitFor("/ commands", cancellation) |> waitUnit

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
                                    let! _ = presentation.WaitForBounds("composer.horizon", cancellation)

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

                testCaseTask "unknown terminal background colors status fields while keeping native background"
                <| fun () ->
                    task {
                        do!
                            withClientPreferences
                                (Some ClientPreferences.defaults)
                                (fun presentation _ _ _ _ cancellation ->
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
                                            eventually
                                                presentation
                                                cancellation
                                                "model appears in the horizon"
                                                (fun () ->
                                                    let line, _ = horizon ()
                                                    line.Contains("echo", StringComparison.Ordinal))

                                        let ribbonLine, ribbonY = ribbon ()
                                        let horizonLine, horizonY = horizon ()

                                        Expect.stringContains
                                            ribbonLine
                                            "New conversation"
                                            "draft identity remains visible"

                                        Expect.isFalse
                                            (ribbonLine.Contains "Idle")
                                            "idle state is omitted from top ribbon"

                                        Expect.stringContains horizonLine "echo" "configured model remains visible"
                                        let title = cellIn (ribbonLine, ribbonY) "New conversation"
                                        let directory = cellIn (ribbonLine, ribbonY) (Path.GetTempPath())
                                        let model = cellIn (horizonLine, horizonY) "echo"
                                        let divider = cellIn (horizonLine, horizonY) "─"

                                        Expect.isFalse
                                            title.Foreground.HasValue
                                            "identity keeps the ordinary foreground"

                                        Expect.isFalse
                                            (title.Attributes.HasFlag TextAttributes.Bold)
                                            "identity does not use bold"

                                        Expect.isTrue model.Foreground.HasValue "model uses an accent color"

                                        Expect.notEqual
                                            title.Foreground
                                            model.Foreground
                                            "model is distinct from session identity"

                                        Expect.isTrue
                                            directory.Foreground.HasValue
                                            "directory uses semantic muted color instead of plain white"

                                        Expect.notEqual
                                            directory.Foreground
                                            model.Foreground
                                            "directory muted color differs from model accent"

                                        Expect.isTrue
                                            divider.Foreground.HasValue
                                            "divider uses semantic hairline color instead of plain white"

                                        for line, y in [ ribbonLine, ribbonY; horizonLine, horizonY ] do
                                            for x = 0 to line.Length - 1 do
                                                Expect.isFalse
                                                    ((presentation.Cell(x, y) |> Option.get).Attributes.HasFlag
                                                        TextAttributes.Bold)
                                                    "status fields use color without bold"

                                                Expect.isFalse
                                                    ((presentation.Cell(x, y) |> Option.get).Background.HasValue)
                                                    "native terminal background stays untouched"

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

                                    do!
                                        eventually presentation cancellation "status connected row" (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun r ->
                                                r.Contains "Connection" && r.Contains "connected"))

                                    Expect.isTrue
                                        (presentation.Screen.Split('\n')
                                         |> Array.exists (fun r ->
                                             r.Contains "Conversation" && r.Contains "New conversation"))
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

                                    do!
                                        eventually presentation cancellation "status connected" (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun r ->
                                                r.Contains "Connection" && r.Contains "connected"))

                                    peer.Disconnect()

                                    do!
                                        eventually presentation cancellation "status disconnected" (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun r ->
                                                r.Contains "Connection" && r.Contains "disconnected"))

                                    do! presentation.WaitFor("Last known execution", cancellation) |> waitUnit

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
                                        [ "", "▍ New session", "  Preferences"
                                          "", "  Settings", "  Connection setup"
                                          "tools", "▍ Tools", "/new"
                                          "status", "▍ Status", "Connection and status"
                                          "notice", "▍ Warnings", "Notice details"
                                          "message", "▍ Search", "▍ Message"
                                          "reconnect", "No matching commands", "▍ Reconnect" ] do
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

                                    do!
                                        eventually presentation cancellation "status disconnected" (fun () ->
                                            presentation.Screen.Split('\n')
                                            |> Array.exists (fun r ->
                                                r.Contains "Connection" && r.Contains "disconnected"))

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
                                              reasoning_effort = Some "high"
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

                    }
                testCaseTask
                    "user-mode approval rejects bare digits and confirms via Down+Enter while ordinary questions support single-hand choice"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    let approvalCall: CallSnapshot =
                                        { session = "sess-gate"
                                          call = "call-approve"
                                          target = CallTargetView.Tool "shell"
                                          state = CallRunState.Blocked
                                          sequence = 1L
                                          arguments = None
                                          result = None
                                          problem = None
                                          summary = None
                                          approval =
                                            Some
                                                { reviewer = "user"
                                                  status = "awaiting_user"
                                                  rationale = "Outside sandbox" } }

                                    let baseSession =
                                        { session = "sess-gate"
                                          selector = "main"
                                          title = Some "Gate check"
                                          preview = ""
                                          parent = None
                                          state = SessionRunState.Waiting
                                          goal = None
                                          binding =
                                            { model = "echo"
                                              reasoning_effort = Some "high"
                                              workdir = Path.GetTempPath()
                                              tools = [] }
                                          question =
                                            Some
                                                { id = "call-approve"
                                                  text = "Execute external command?"
                                                  options = [ "Deny"; "Approve once" ] }
                                          budget_owner = "sess-gate"
                                          budget_limit = None
                                          balance = None
                                          instance = "fixture"
                                          revision = 1L
                                          history_position = 0L
                                          path_position = 0L
                                          active_calls = [ approvalCall ]
                                          tokens_charged = 0L
                                          blocked_calls = [ "call-approve" ]
                                          running_calls = 0
                                          context =
                                            { estimated_tokens = None
                                              window_tokens = 10000L } }

                                    do! send writer (Notification.Call approvalCall) cancellation
                                    do! send writer (Notification.Session baseSession) cancellation
                                    do! presentation.WaitFor("Approval required", cancellation) |> waitUnit
                                    presentation.Push("\u001b")
                                    do! presentation.WaitForFocusedRegion("composer", cancellation)
                                    presentation.Push("/Answer question\r")

                                    do! presentation.WaitFor("Approval required", cancellation) |> waitUnit
                                    do! presentation.WaitForFocusedMetric("question:list", cancellation)

                                    // Bare digit must NOT auto-approve a user-mode approval interlock.
                                    presentation.Push("2")
                                    do! expectNoUserRequest reader writer cancellation

                                    // Down + Enter selects and submits Approve once without modifier chords.
                                    presentation.Push("\u001b[B\r")
                                    let! approvedReq = nextUserRequest reader writer cancellation

                                    match approvedReq with
                                    | Request.Answer(reqId, "sess-gate", "call-approve", "Approve once") ->
                                        do!
                                            send
                                                writer
                                                (Notification.Accepted(reqId, "sess-gate", "ans-1", 1L))
                                                cancellation
                                    | other -> failtestf "Expected Approve once answer request, got %A" other

                                    // Ordinary structured question supports Down + Enter choice without Alt chords.
                                    let ordinarySession =
                                        { baseSession with
                                            revision = 2L
                                            active_calls = []
                                            blocked_calls = []
                                            question =
                                                Some
                                                    { id = "q-ordinary"
                                                      text = "Pick target?"
                                                      options = [ "Alpha"; "Beta" ] } }

                                    do! send writer (Notification.Session ordinarySession) cancellation

                                    do!
                                        eventually
                                            presentation
                                            cancellation
                                            "ordinary question or Next question button shown"
                                            (fun () ->
                                                presentation.Screen.Contains("Pick target?", StringComparison.Ordinal)
                                                || presentation.Screen.Contains(
                                                    "Next question",
                                                    StringComparison.Ordinal
                                                ))

                                    if
                                        not (presentation.Screen.Contains("Pick target?", StringComparison.Ordinal))
                                    then
                                        clickText presentation "Next question"

                                    do! presentation.WaitFor("Pick target?", cancellation) |> waitUnit
                                    do! presentation.WaitForFocusedMetric("question:list", cancellation)

                                    presentation.Push("\u001b[B\r")

                                    let mutable ordinaryReq = None

                                    while ordinaryReq.IsNone do
                                        let! req = nextUserRequest reader writer cancellation

                                        match req with
                                        | Request.Sessions(sid, _) ->
                                            do! respond writer "sessions" sid """{"entries":[]}""" cancellation
                                        | other -> ordinaryReq <- Some other

                                    match ordinaryReq.Value with
                                    | Request.Answer(_, "sess-gate", "q-ordinary", "Beta") -> ()
                                    | other -> failtestf "Expected Beta answer from Down+Enter, got %A" other
                                })
                    }
                testCaseTask "leading slash command menu switches sessions and Up/Down+Left/Right switches menu scopes"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation _ writer _ _ cancellation ->
                                task {
                                    let rootSession =
                                        { session = "sess-root"
                                          selector = "main"
                                          title = Some "Root session"
                                          preview = ""
                                          parent = None
                                          state = SessionRunState.Working
                                          goal = None
                                          binding =
                                            { model = "echo"
                                              reasoning_effort = Some "high"
                                              workdir = Path.GetTempPath()
                                              tools = [] }
                                          question = None
                                          budget_owner = "sess-root"
                                          budget_limit = None
                                          balance = None
                                          instance = "fixture"
                                          revision = 1L
                                          history_position = 0L
                                          path_position = 0L
                                          active_calls = []
                                          tokens_charged = 0L
                                          blocked_calls = []
                                          running_calls = 1
                                          context =
                                            { estimated_tokens = Some 5000L
                                              window_tokens = 10000L } }

                                    let childSession =
                                        { rootSession with
                                            session = "sess-child"
                                            selector = "child-1"
                                            title = Some "Verifier worker"
                                            parent = Some "sess-root" }

                                    do! send writer (Notification.Session rootSession) cancellation
                                    do! send writer (Notification.Session childSession) cancellation
                                    do! presentation.WaitFor("Root session", cancellation) |> waitUnit
                                    do! presentation.WaitFor("subagent", cancellation) |> waitUnit

                                    // Leading '/' in composer opens dual-pane command menu without leaving composer focus.
                                    presentation.Push("/Session:")
                                    let! _ = presentation.WaitForBounds("omni.preview", cancellation)
                                    do! presentation.WaitFor("Session: Verifier worker", cancellation) |> waitUnit
                                    Expect.equal presentation.FocusedRegion (Some "composer") "composer retains focus"

                                    // Enter runs the highlighted Session: target and clears the '/...' command text.
                                    presentation.Push("\r")

                                    do!
                                        presentation.WaitFor("Root session › Verifier worker", cancellation)
                                        |> waitUnit

                                    presentation.Push("/Session: Root\r")

                                    do!
                                        eventually presentation cancellation "returned to root session" (fun () ->
                                            presentation.ScreenContains "◇ Root session"
                                            && not (presentation.ScreenContains "Root session › Verifier worker"))

                                    // Open Config via '/config': test live Filter, 1-level Esc/Ctrl+C step-back, and orthogonal Left/Right + Enter tabs.
                                    presentation.Push("/config\r")

                                    do!
                                        presentation.WaitForFocusedMetric(
                                            "settings:list:settings-fields",
                                            cancellation
                                        )

                                    // Up once from Row 0 (Scope) reaches Filter input; typing filters live.
                                    presentation.Push("\u001b[A")
                                    do! presentation.WaitForFocusedMetric("settings:entry:Filter", cancellation)
                                    presentation.Push("effort")

                                    do!
                                        eventually
                                            presentation
                                            cancellation
                                            "Config filter narrows setting rows"
                                            (fun () ->
                                                presentation.ScreenContains "Reasoning effort"
                                                && not (presentation.ScreenContains "Working directory"))

                                    // Esc clears non-empty Filter first (1-level step-back) without closing Config.
                                    presentation.Push("\u001b")

                                    do!
                                        eventually
                                            presentation
                                            cancellation
                                            "Esc clears Config filter first"
                                            (fun () ->
                                                presentation.ScreenContains "Working directory"
                                                && presentation.FocusedRegion = Some "panel")

                                    // Down once returns to Row 0 (Session · Model) on the flat Scope-free list; contextual description explains the focused option, and Enter opens inline Edit · Model dock without extra Apply/Save buttons.
                                    presentation.Push("\u001b[B")

                                    do! presentation.WaitFor("takes effect on the next turn", cancellation) |> waitUnit

                                    Expect.isFalse
                                        (presentation.ScreenContains "Save defaults"
                                         || presentation.ScreenContains "Discard default edits")
                                        "Config omits redundant Save defaults and Discard default edits buttons"

                                    // Down + Right on Session · Reasoning effort directly sends ControlRequest.Bind and displays ✓ header feedback on confirmation!
                                    presentation.Push("\u001b[B\u001b[C")

                                    do!
                                        presentation.WaitFor("Thinking depth for this Session", cancellation)
                                        |> waitUnit

                                    do!
                                        send
                                            writer
                                            (Notification.Session
                                                { rootSession with
                                                    revision = rootSession.revision + 1L
                                                    binding =
                                                        { rootSession.binding with
                                                            reasoning_effort = None } })
                                            cancellation

                                    do! presentation.WaitFor("◂ default ▸", cancellation) |> waitUnit
                                    do! presentation.WaitFor("✓ Reasoning effort: default.", cancellation) |> waitUnit

                                    // Up returns to Session · Model; Enter opens boxed inline Edit · Model dock while keeping the table visible.
                                    presentation.Push("\u001b[A\r")
                                    do! presentation.WaitFor("╭─ Filter ─", cancellation) |> waitUnit
                                    do! presentation.WaitFor("╭─ Edit · Model · Session ─", cancellation) |> waitUnit
                                    do! presentation.WaitForFocusedMetric("settings:entry:model", cancellation)

                                    Expect.isTrue
                                        (presentation.ScreenContains "Global · Provider")
                                        "Session and Global settings stay on one flat screen without Scope submenu"

                                    // Ctrl+C inside inline Edit · Model cancels the inline strip and returns focus to the Config list.
                                    presentation.Push("\u0003")

                                    do!
                                        presentation.WaitForFocusedMetric(
                                            "settings:list:settings-fields",
                                            cancellation
                                        )

                                    Expect.equal
                                        presentation.FocusedRegion
                                        (Some "panel")
                                        "Ctrl+C stepped back 1 level to Config"

                                    // Up twice reaches active tab [◂Config▸]; Right immediately switches submenu to Tools without needing Enter!
                                    presentation.Push("\u001b[A\u001b[A")
                                    do! presentation.WaitForFocusedMetric("settings:button:Config", cancellation)
                                    presentation.Push("\u001b[C")
                                    do! presentation.WaitForFocusedMetric("tools:button:Tools", cancellation)

                                    Expect.isTrue
                                        (presentation.ScreenContains "╭─ Allowed tools ─"
                                         && presentation.ScreenContains "╭─ Search capabilities ─")
                                        "Right arrow on submenu tab switches directly to Tools with in-place Allowed tools box"

                                    // Left twice switches directly to Status; clicking Copy full status shows ✓ Copied. inside Status!
                                    presentation.Push("\u001b[D\u001b[D")
                                    do! presentation.WaitForFocusedMetric("status:button:Status", cancellation)
                                    clickText presentation "Copy full status"
                                    do! presentation.WaitFor("✓ Copied.", cancellation) |> waitUnit

                                    // Top-level Status: Ctrl+C closes back to composer.
                                    presentation.Push("\u0003")
                                    do! presentation.WaitForFocusedRegion("composer", cancellation)

                                    Expect.isNone
                                        (presentation.Bounds "status:button:Status")
                                        "Top-level Status closed to composer"
                                })
                    }
                testCaseTask "in-place rewind keeps timeline visible and Down+Enter forks before the selected prompt"
                <| fun () ->
                    task {
                        do!
                            withClient (fun presentation reader writer _ _ cancellation ->
                                task {
                                    let session =
                                        { session = "sess-rewind"
                                          selector = "main"
                                          title = Some "Rewind check"
                                          preview = ""
                                          parent = None
                                          state = SessionRunState.Idle
                                          goal = None
                                          binding =
                                            { model = "echo"
                                              reasoning_effort = Some "high"
                                              workdir = Path.GetTempPath()
                                              tools = [] }
                                          question = None
                                          budget_owner = "sess-rewind"
                                          budget_limit = None
                                          balance = None
                                          instance = "fixture"
                                          revision = 1L
                                          history_position = 2L
                                          path_position = 2L
                                          active_calls = []
                                          tokens_charged = 0L
                                          blocked_calls = []
                                          running_calls = 0
                                          context =
                                            { estimated_tokens = None
                                              window_tokens = 10000L } }

                                    let historyPage: HistoryPage =
                                        { snapshot = Some 2L
                                          entries =
                                            [ { id = "out-1"
                                                record = Some(RecordId.create "rec-2")
                                                session = "sess-rewind"
                                                sequence = 2L
                                                recorded_at_ms = 2L
                                                kind = ItemKind.Assistant
                                                label = "Assistant"
                                                tool = None
                                                text = Some "first answer"
                                                state = Some ItemState.Complete
                                                call = None
                                                turn = None
                                                source = Some "assistant"
                                                parts = []
                                                part_count = 0
                                                arguments = None
                                                summary = None
                                                metadata = None
                                                availability = ContentAvailability.Exact }
                                              { id = "in-1"
                                                record = Some(RecordId.create "rec-1")
                                                session = "sess-rewind"
                                                sequence = 1L
                                                recorded_at_ms = 1L
                                                kind = ItemKind.User
                                                label = "You"
                                                tool = None
                                                text = Some "first prompt"
                                                state = Some ItemState.Complete
                                                call = None
                                                turn = None
                                                source = Some "user"
                                                parts = []
                                                part_count = 0
                                                arguments = None
                                                summary = None
                                                metadata =
                                                  Some
                                                      { ItemMetadata.empty with
                                                          starts_turn = Some true }
                                                availability = ContentAvailability.Exact } ]
                                          cursor = None }

                                    do! send writer (Notification.Session session) cancellation
                                    let! histReq = read reader cancellation

                                    match histReq with
                                    | HistoryRequest(id, _) ->
                                        do!
                                            send
                                                writer
                                                (Notification.History(id, HistoryReply.Conversation historyPage))
                                                cancellation
                                    | other -> failtestf "Expected initial history read, got %A" other

                                    do! presentation.WaitFor("first answer", cancellation) |> waitUnit
                                    presentation.Push("/Edit previous prompt\r")

                                    do!
                                        presentation.WaitFor("workspace files are not reverted", cancellation)
                                        |> waitUnit

                                    do! presentation.WaitForFocusedMetric("rewind:list", cancellation)

                                    Expect.isTrue
                                        (presentation.ScreenContains "first answer")
                                        "in-place Rewind keeps conversation timeline visible"

                                    presentation.Push("\u001b[B\r")
                                    let! forkReq = read reader cancellation

                                    match forkReq with
                                    | Request.Control(_, ControlRequest.Fork("sess-rewind", _, Some "rec-1")) -> ()
                                    | other -> failtestf "Expected Fork before rec-1, got %A" other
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
