module Galatea.App.MultiClientInteractionTests

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.TestSupport
open Galatea.App.TerminalInteractionTests
open Galatea.Protocol
open Galatea.Tui

let private readRequest (reader: ClientConnectionFixture) cancellation =
    task { return! reader.ReadRequest(cancellation) }

let private send (writer: ClientConnectionFixture) notification cancellation =
    task { return! writer.Notify(notification, cancellation) }

let private query writer kind id (json: string) cancellation =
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
        """{"version":"v1","effective":{"kind":"stub","model":"echo"},"saved":{"kind":"stub","model":"echo"}}"""

let private readMessage reader writer cancellation =
    task {
        let rec next () =
            task {
                let! awaited4 = readRequest reader cancellation

                match awaited4 with
                | Request.Message message when not message.context_only -> return message
                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                    do! query writer "settings" id settings cancellation
                    return! next ()
                | HistoryRequest(id, _) ->
                    do! query writer "history" id """{"entries":[]}""" cancellation
                    return! next ()
                | request -> return failtestf "Expected a message, got %A" request
            }

        return! next ()
    }

let private occurrenceCount (needle: string) (value: string) =
    let mutable count = 0
    let mutable start = 0

    while start < value.Length do
        let found = value.IndexOf(needle, start, StringComparison.Ordinal)

        if found < 0 then
            start <- value.Length
        else
            count <- count + 1
            start <- found + needle.Length

    count

let private expectNoAutomaticMessage (connection: ClientConnectionFixture) reader writer cancellation =
    task {
        let until = DateTime.UtcNow.AddMilliseconds 600.

        while DateTime.UtcNow < until do
            if connection.PendingRequests > 0 then
                let! awaited10 = readRequest reader cancellation

                match awaited10 with
                | SettingsRequest(id, body) when ClientJson.text "operation" body = "get" ->
                    do! query writer "settings" id settings cancellation
                | HistoryRequest(id, _) -> do! query writer "history" id """{"entries":[]}""" cancellation
                | Request.Message message -> failtestf "Message %s was replayed without user action." message.id
                | request -> failtestf "Unexpected reconnect request: %A" request
            else
                do! Task.Delay(20, cancellation)

        return ()
    }

let private waitFor (presentation: TestPresentation) (expected: string) (cancellation: CancellationToken) =
    task {
        let mutable lastScreen = presentation.Screen

        while not (presentation.ScreenContains expected) do
            let current = presentation.Screen

            if not (String.IsNullOrWhiteSpace current) then
                lastScreen <- current

            if cancellation.IsCancellationRequested then
                failtestf "Timed out waiting for '%s'. Last active screen: %s" expected lastScreen

            do! Task.Delay(20)

        return ()
    }

let tests =
    testList
        "multi-client terminal interaction"
        [ testList
              "integration"
              [ testCaseTask "two clients keep separate drafts and one exit leaves the other usable"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 30.)

                            try
                                use firstPeer = new ClientConnectionFixture()
                                let firstReader = firstPeer
                                let firstWriter = firstPeer
                                let firstConnection = firstPeer.Connection
                                use secondPeer = new ClientConnectionFixture()
                                let secondReader = secondPeer
                                let secondWriter = secondPeer
                                let secondConnection = secondPeer.Connection
                                let first = TestPresentation()
                                let second = TestPresentation()

                                let firstRunning =
                                    TerminalClient.runWith
                                        first.Device
                                        first.Attach
                                        (fun _ -> Ok())
                                        (Path.GetTempPath())
                                        "shared"
                                        firstConnection
                                        cancellation.Token

                                let secondRunning =
                                    TerminalClient.runWith
                                        second.Device
                                        second.Attach
                                        (fun _ -> Ok())
                                        (Path.GetTempPath())
                                        "shared"
                                        secondConnection
                                        cancellation.Token

                                do! first.WaitFor("Message Galatea", cancellation.Token)
                                do! second.WaitFor("Message Galatea", cancellation.Token)
                                first.Push("alpha-private-draft")
                                second.Push("beta-private-draft")
                                do! first.WaitFor("alpha-private-draft", cancellation.Token)
                                do! second.WaitFor("beta-private-draft", cancellation.Token)

                                Expect.isFalse
                                    (first.ScreenContains "beta-private-draft")
                                    "first composer keeps its own draft"

                                Expect.isFalse
                                    (second.ScreenContains "alpha-private-draft")
                                    "second composer keeps its own draft"

                                first.Push("\r")
                                let! firstMessage = readMessage firstReader firstWriter cancellation.Token

                                Expect.equal
                                    firstMessage.text
                                    "alpha-private-draft"
                                    "first client submits only its own draft"

                                Expect.equal
                                    (Message.selector firstMessage)
                                    (Some "shared")
                                    "the clients use the same selector"

                                Expect.isTrue
                                    (second.ScreenContains "beta-private-draft")
                                    "other draft survives first submission"

                                do!
                                    send
                                        firstWriter
                                        (Notification.Accepted(firstMessage.id, "shared-session", "first-input", 1L))
                                        cancellation.Token


                                let snapshot =
                                    { session = "shared-session"
                                      selector = "shared"
                                      title = None
                                      preview = "shared"
                                      parent = None
                                      state = SessionRunState.Running
                                      goal = None
                                      binding =
                                        { model = "echo"
                                          reasoning_effort = None
                                          workdir = Path.GetTempPath()
                                          tools = [] }
                                      question = None
                                      budget_owner = "shared-session"
                                      budget_limit = None
                                      balance = None
                                      instance = "fixture"
                                      revision = 0L
                                      history_position = 0L
                                      path_position = 0L
                                      active_calls = []
                                      tokens_charged = 0L
                                      blocked_calls = []
                                      running_calls = 1
                                      context =
                                        { estimated_tokens = None
                                          window_tokens = 10000L } }

                                for writer in [ firstWriter; secondWriter ] do
                                    do! send writer (Notification.Session snapshot) cancellation.Token

                                    do!
                                        send
                                            writer
                                            (Notification.Delta("shared-session", "turn-1", false, "shared stream"))
                                            cancellation.Token


                                do! first.WaitFor("shared stream", cancellation.Token)
                                do! second.WaitFor("shared stream", cancellation.Token)

                                Expect.isTrue
                                    (second.ScreenContains "beta-private-draft")
                                    "streaming preserves other client's draft"

                                for writer in [ firstWriter; secondWriter ] do
                                    let reply =
                                        Notification.Reply(
                                            "shared-session",
                                            "reply-call",
                                            2L,
                                            "confirmed reply",
                                            Some "turn-1"
                                        )

                                    do! send writer reply cancellation.Token
                                    do! send writer reply cancellation.Token

                                do! first.WaitFor("confirmed reply", cancellation.Token)
                                do! second.WaitFor("confirmed reply", cancellation.Token)

                                Expect.equal
                                    (occurrenceCount "confirmed reply" first.Screen)
                                    1
                                    "first screen has one confirmed reply"

                                Expect.equal
                                    (occurrenceCount "confirmed reply" second.Screen)
                                    1
                                    "second screen has one confirmed reply"

                                Expect.isFalse
                                    (first.ScreenContains "shared stream")
                                    "confirmed text replaces first provisional stream"

                                Expect.isFalse
                                    (second.ScreenContains "shared stream")
                                    "confirmed text replaces second provisional stream"

                                first.Push("\u0004")
                                do! firstRunning.WaitAsync(TimeSpan.FromSeconds 3.)
                                Expect.isFalse secondRunning.IsCompleted "second terminal remains open"

                                Expect.isTrue
                                    (second.ScreenContains "beta-private-draft")
                                    "second draft survives peer exit"

                                second.Push("\r")
                                let! secondMessage = readMessage secondReader secondWriter cancellation.Token

                                Expect.equal
                                    secondMessage.text
                                    "beta-private-draft"
                                    "remaining client can send its draft"

                                Expect.equal
                                    (Message.sessionId secondMessage)
                                    (Some "shared-session")
                                    "remaining client targets existing Session"

                                do!
                                    send
                                        secondWriter
                                        (Notification.Accepted(secondMessage.id, "shared-session", "second-input", 3L))
                                        cancellation.Token

                                second.Push("\u0004")
                                do! secondRunning.WaitAsync(TimeSpan.FromSeconds 3.)
                            finally
                                cancellation.Cancel()
                    }
                testCaseTask "unconfirmed admission keeps its draft and requires an explicit retry after reconnect"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 20.)

                            try
                                use secondPeer = new ClientConnectionFixture()

                                use firstPeer =
                                    new ClientConnectionFixture(
                                        reconnect = fun _ -> Task.FromResult secondPeer.Connection
                                    )

                                let firstReader = firstPeer
                                let firstWriter = firstPeer
                                let presentation = TestPresentation()

                                let running =
                                    TerminalClient.runWith
                                        presentation.Device
                                        presentation.Attach
                                        (fun _ -> Ok())
                                        (Path.GetTempPath())
                                        "reconnect"
                                        firstPeer.Connection
                                        cancellation.Token

                                do!
                                    (Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                do! waitFor presentation "Message Galatea" cancellation.Token

                                                presentation.Push("uncertain-payload\r")
                                                let! original = readMessage firstReader firstWriter cancellation.Token

                                                Expect.equal
                                                    original.text
                                                    "uncertain-payload"
                                                    "first peer receives the submitted text"

                                                firstPeer.Disconnect()
                                                do! waitFor presentation "Disconnected" cancellation.Token

                                                do! presentation.TabToMetric("footer.details", cancellation.Token)

                                                presentation.Push("\r")

                                                do!
                                                    waitFor
                                                        presentation
                                                        "Pending admission is unknown"
                                                        cancellation.Token

                                                presentation.Push("\u001b")

                                                do! presentation.WaitForAbsent("Copy full notice", cancellation.Token)


                                                Expect.equal
                                                    (presentation.FocusedNode |> Option.map _.MetricName)
                                                    (Some "footer.details")
                                                    "closing notice returns to its invoking control"

                                                while occurrenceCount "uncertain-payload" presentation.Screen < 2 do
                                                    cancellation.Token.ThrowIfCancellationRequested()
                                                    do! Task.Delay(20, cancellation.Token)

                                                Expect.isFalse
                                                    running.IsCompleted
                                                    "terminal stays active after backend disconnect"

                                                do! presentation.TabToRegion("composer", cancellation.Token)

                                                presentation.Push("\u001b[H")

                                                do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                                presentation.Push("/")

                                                do! presentation.WaitForEditorCursor(1, cancellation.Token)


                                                Expect.equal
                                                    presentation.FocusedRegion
                                                    (Some "composer")
                                                    "completion stays in the editor"

                                                presentation.Push("reconnect")
                                                do! waitFor presentation "/reconnect —" cancellation.Token
                                                presentation.Push("\r")
                                                let secondReader = secondPeer
                                                let secondWriter = secondPeer

                                                do!
                                                    expectNoAutomaticMessage
                                                        secondPeer
                                                        secondReader
                                                        secondWriter
                                                        cancellation.Token


                                                Expect.isTrue
                                                    (presentation.ScreenContains "uncertain-payload")
                                                    "reconnect retains the pending text"

                                                do! presentation.TabToMetric("composer", cancellation.Token)

                                                presentation.Push("\u001b[H")

                                                do! presentation.WaitForEditorCursor(0, cancellation.Token)

                                                presentation.Push("/retry admission")

                                                do!
                                                    waitFor
                                                        presentation
                                                        "/retry admission · uncertain-payload"
                                                        cancellation.Token

                                                presentation.Push("\r")

                                                let! retried = readMessage secondReader secondWriter cancellation.Token


                                                Expect.equal
                                                    retried.id
                                                    original.id
                                                    "explicit retry reuses the request identity"

                                                Expect.equal
                                                    retried.text
                                                    original.text
                                                    "explicit retry preserves the original text"

                                                do! presentation.WaitForEditorCursor(0, cancellation.Token)


                                                return
                                                    Expect.equal
                                                        presentation.FocusedEditor
                                                        (Some("uncertain-payload", 0))
                                                        "retry command leaves the original pending draft intact"
                                            })
                                        (fun () ->
                                            task {
                                                cancellation.Cancel()

                                                try
                                                    return! running
                                                with :? OperationCanceledException ->
                                                    return ()
                                            }))
                            finally
                                cancellation.Cancel()
                    } ] ]
