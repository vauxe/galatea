module Galatea.App.TuiTests

open System
open System.IO
open System.Diagnostics
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Tui

let private ok =
    function
    | Ok value -> value
    | Error error -> failtestf "%A" error

let private exchange (connection: IClientConnection) maximumBytes json (cancellation: CancellationToken) =
    task {
        match Protocol.decode maximumBytes json with
        | Error problem -> return Ok(Protocol.encode (Notification.Problem problem))
        | Ok request ->
            use stop = CancellationTokenSource.CreateLinkedTokenSource cancellation
            let sending = connection.Send(request, cancellation)

            let receiving =
                task {
                    let mutable answer = None

                    while answer.IsNone do
                        let! notification = connection.Read stop.Token

                        match notification with
                        | None -> answer <- Some(Error "Disconnected before response.")
                        | Some(Error detail) -> answer <- Some(Error detail)
                        | Some(Ok notification) ->
                            let id =
                                match notification with
                                | Notification.Accepted(id, _, _, _)
                                | Notification.Sessions(id, _)
                                | Notification.Capabilities(id, _)
                                | Notification.Renamed(id, _)
                                | Notification.History(id, _) -> Some id
                                | Notification.Problem problem -> problem.id
                                | _ -> None

                            if id = Some(Request.id request) then
                                answer <- Some(Ok(Protocol.encode notification))

                    return answer.Value
                }

            try
                let! sent = sending

                match sent with
                | Error problem -> return Ok(Protocol.encode (Notification.Problem problem))
                | Ok() -> return! receiving
            finally
                stop.Cancel()
    }

let private session =
    { session = "s"
      selector = "main"
      title = None
      preview = ""
      parent = None
      state = SessionRunState.Idle
      binding =
        { model = "echo"
          reasoning_effort = Some "high"
          workdir = "/tmp"
          tools = []
          permission_mode = SessionPermissionMode.Default }
      question = None
      budget_owner = "s"
      budget_limit = Some 100L
      balance = Some 100L
      instance = "fixture"
      revision = 0L
      history_position = 0L
      path_position = 0L
      active_calls = []
      tokens_charged = 3L
      blocked_calls = []
      running_calls = 1
      owner_host = None
      context =
        { estimated_tokens = Some 20L
          window_tokens = 1000L } }

let private call state _observation sequence =
    { session = "s"
      call = "turn"
      target = CallTargetView.Model
      state = state
      sequence = sequence

      arguments = None
      result = None
      summary = None
      approval = None
      problem = None }

let private act action state =
    (ClientTransition.update 120 40) (ClientEvent.Act action) state

let private sentMessage effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(Request.Message message) -> Some message
        | _ -> None)

let private sentHistoryRead effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(HistoryRequest(_, body)) -> Some body
        | _ -> None)

let private sentSettings effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(SettingsRequest(id, body)) -> Some(id, body)
        | _ -> None)

let private projectDefaults workdir model effort =
    JsonFixture.objectValue
        [ "effective",
          JsonFixture.objectValue
              [ "kind", JsonFixture.value "openai-responses"
                "model", JsonFixture.value "global"
                "reasoning_effort", JsonFixture.value "low" ]
          "saved", JsonFixture.objectValue [ "model", JsonFixture.value "saved-global" ]
          "project",
          JsonFixture.objectValue
              [ "workdir", JsonFixture.value workdir
                "model", JsonFixture.value model
                "reasoning_effort", JsonFixture.value effort ] ]

let tests =
    testList
        "terminal client"
        [ testList
              "unit"
              [ testCase "Call categories distinguish models from identically named tools"
                <| fun () ->
                    for target, visible in
                        [ CallTargetView.Model, false
                          CallTargetView.Compaction, false
                          CallTargetView.Tool "model", true
                          CallTargetView.Tool "compact", true
                          CallTargetView.Tool "reply", true ] do
                        let initial = ClientState.create "/tmp" "main"

                        let bound, _ =
                            ClientTransition.update 120 40 (ClientEvent.Received(Notification.Session session)) initial

                        let snapshot =
                            { call CallRunState.Running None 2L with
                                target = target }

                        let updated, _ =
                            ClientTransition.update 120 40 (ClientEvent.Received(Notification.Call snapshot)) bound

                        Expect.equal
                            (updated.conversations["main"].items.ContainsKey("call:" + snapshot.call))
                            visible
                            "only explicit model categories are omitted from tool rows"
                testCase "rename uses the selected Session ID and preserves Unicode title"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "random-selector"

                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        selector = "random-selector" }
                            ))
                            initial

                    let pending, effects =
                        (ClientTransition.update 120 40) (ClientEvent.Act(ClientAction.RenameSession "中文标题 🌟")) bound

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Rename(id, body)) -> Some(id, body)
                            | _ -> None)

                    let id, body = request
                    Expect.equal body.session_id "s" "route by ID"
                    Expect.equal body.title "中文标题 🌟" "preserve Unicode"

                    let renameEntry =
                        ClientCommands.registry
                        |> List.find (fun entry -> entry.action = ClientAction.OpenPanel PanelKind.Rename)

                    Expect.equal renameEntry.name "Rename session" "registry advertises rename panel"

                    let wire = ClientProtocol.encode (Request.Rename(id, body))

                    match Protocol.decode 4096 wire with
                    | Ok(Request.Rename(decodedId, decodedBody)) ->
                        Expect.equal decodedId id "request ID survives wire"
                        Expect.equal decodedBody.title "中文标题 🌟" "wire keeps Unicode"
                    | other -> failtestf "Unexpected decoded request: %A" other

                    let confirmed, receiptEffects =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Renamed(id, "s"))) pending

                    Expect.isFalse (confirmed.pending.ContainsKey id) "receipt clears pending request"
                    Expect.equal confirmed.notice (Some "Session renamed.") "receipt is visible"

                    Expect.isEmpty receiptEffects "rename receipt performs no I/O effect"

                    Expect.equal
                        (SessionDisplay.snapshot confirmed.sessions["s"])
                        "New session"
                        "title waits for Session update"

                    let refreshed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Session
                                    { session with
                                        selector = "random-selector"
                                        title = Some "中文标题 🌟" }
                            ))
                            confirmed

                    Expect.equal
                        (SessionDisplay.snapshot refreshed.sessions["s"])
                        "中文标题 🌟"
                        "notification updates title"

                testCase "rename refusal keeps the title and reports the error"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session { session with title = Some "Before" }))
                            initial

                    let pending, effects = act (ClientAction.RenameSession "After") bound

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send request -> Some(Request.id request)
                            | _ -> None)

                    let refused, retry =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some id
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "rename refused" }
                            ))
                            pending

                    Expect.isEmpty retry "rename is never automatically retried"
                    Expect.equal refused.notice (Some "rename refused") "error is visible"

                    Expect.equal
                        (SessionDisplay.snapshot refused.sessions["s"])
                        "Before"
                        "failed rename does not change title"

                testCase "session display falls back to preview then generic label"
                <| fun _ ->
                    Expect.equal
                        (SessionDisplay.snapshot
                            { session with
                                title = Some " 题目 "
                                preview = "Other" })
                        "题目"
                        "title wins"

                    Expect.equal
                        (SessionDisplay.snapshot
                            { session with
                                title = None
                                preview = "Brief excerpt" })
                        "Brief excerpt"
                        "preview follows"

                    Expect.equal
                        (SessionDisplay.snapshot
                            { session with
                                title = Some " "
                                preview = "" })
                        "New session"
                        "empty values are generic"

                    let listed =
                        HostJson.serializeToElement
                            {| title = "日程"
                               preview = "Other"
                               selector = "random" |}

                    Expect.equal
                        (SessionDisplay.listed (QueryResponseFixtures.entry listed))
                        "日程"
                        "list uses same display rule"

                testCase "new Session queues later messages until the first admission"
                <| fun _ ->
                    let initial = ClientState.create "/tmp/chosen" "main"
                    let first, effects = act (ClientAction.SendMessage("one", "first")) initial
                    Expect.isNone (Message.sessionId (sentMessage effects)) "first admission creates the Session"

                    Expect.equal
                        first.conversations["main"].items["pending:one"].state
                        ItemState.Sending
                        "message is visibly pending"

                    let second, effects = act (ClientAction.SendMessage("two", "second")) first
                    Expect.isEmpty effects "dependent message waits"
                    Expect.equal second.queued["main"].Length 1 "queued content retained"

                    let admitted, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("one", "s", "input", 1L)))
                            second

                    let sent = sentMessage effects
                    Expect.equal sent.id "two" "same message identity"
                    Expect.equal (Message.sessionId sent) (Some "s") "explicit Session identity after admission"
                    Expect.isNone (Message.workdir sent) "creation-only workdir is omitted"
                    Expect.isEmpty admitted.queued "queue drained once"

                    Expect.isFalse
                        (admitted.conversations["main"].items.ContainsKey "pending:one")
                        "accepted indicator is removed"

                    Expect.equal
                        admitted.conversations["main"].items["input:input"].label
                        "You"
                        "accepted message has no permanent sending label"

                    Expect.equal
                        admitted.conversations["main"].items["input:input"].state
                        ItemState.Complete
                        "accepted message is settled"
                testCase "rejected first admission restores dependent drafts without later delivery"
                <| fun _ ->
                    let initial = ClientState.create "/tmp/chosen" "main"

                    let reference = WorkspaceResponseFixtures.captured "capture" "attached.txt" ""

                    let view = ClientState.conversation initial

                    let initial =
                        { initial with
                            conversations = initial.conversations.Add("main", { view with references = [ reference ] }) }

                    let first, effects = act (ClientAction.SendMessage("one", "first")) initial
                    Expect.equal (sentMessage effects).captures [ "capture" ] "admission carries the draft reference"
                    let waiting, _ = act (ClientAction.SendMessage("two", "second")) first

                    let refused, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some "one"
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "refused" }
                            ))
                            waiting

                    Expect.isEmpty effects "draft recovery is a state transition"

                    Expect.equal
                        refused.recoveredDrafts["one"].text
                        "first"
                        "first request retains its own recovered text"

                    Expect.equal
                        refused.recoveredDrafts["two"].text
                        "second"
                        "dependent request retains its own recovered text"

                    Expect.isEmpty refused.queued "dependent request cannot send later"

                    Expect.equal
                        refused.recoveredDrafts["one"].references
                        [ reference ]
                        "rejection retains reference with its original message"

                    Expect.isFalse
                        ((ClientState.conversation refused).items.ContainsKey "pending:one")
                        "rejected pending row is removed"

                    let _, late =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("one", "s", "i", 1L)))
                            refused

                    Expect.isEmpty late "stale receipt has no effect"
                testCase "disconnect restores once and retry uses the original request identity"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"
                    let pending, _ = act (ClientAction.SendMessage("one", "first")) initial

                    let disconnected, firstEffects =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") pending

                    Expect.isEmpty firstEffects "draft recovery is a state transition"

                    Expect.equal
                        disconnected.recoveredDrafts["one"].text
                        "first"
                        "uncertain message is separately recoverable"

                    Expect.isTrue (disconnected.pending.ContainsKey "one") "uncertain request retained"

                    let repeated, secondEffects =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "again") disconnected

                    Expect.isEmpty secondEffects "no repeated draft restoration"

                    let reconnected, effects =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected repeated

                    Expect.isEmpty effects "reconnect never resends an unconfirmed message"
                    let _, retry = act (ClientAction.RetryPending "one") reconnected
                    Expect.equal (sentMessage retry).id "one" "explicit retry reuses deduplication identity"
                testCase "message sends during active execution without interrupting it"
                <| fun _ ->
                    let running =
                        { session with
                            state = SessionRunState.Running
                            running_calls = 1 }

                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session running))
                            (ClientState.create "/tmp" "main")

                    let pending, effects =
                        act (ClientAction.SendMessage("while-running", "next request")) bound

                    Expect.equal effects.Length 1 "send emits one effect"

                    let message = sentMessage effects
                    Expect.equal (Message.sessionId message) (Some "s") "new message targets the active Session"
                    Expect.equal message.text "next request" "message remains available to the next model request"

                    Expect.equal
                        pending.conversations["main"].items["pending:while-running"].state
                        ItemState.Sending
                        "message stays pending until admission"

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted("while-running", "s", "next-input", 2L)))
                            pending

                    Expect.isFalse
                        (accepted.conversations["main"].items.ContainsKey "pending:while-running")
                        "admission removes the pending indicator"

                    Expect.equal
                        accepted.conversations["main"].items["input:next-input"].text
                        "next request"
                        "accepted content remains visible"

                    Expect.equal
                        accepted.sessions["s"].running_calls
                        1
                        "accepting a message does not interrupt the active Call"
                testCase "shared shell output does not capture or consume a message reference"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let reference = WorkspaceResponseFixtures.captured "capture" "file" ""

                    let view = ClientState.conversation initial

                    let initial =
                        { initial with
                            conversations = initial.conversations.Add("main", { view with references = [ reference ] }) }

                    let result =
                        { command = "pwd"
                          directory = "/tmp"
                          stdout = "/tmp"
                          stderr = ""
                          exitCode = Some 0
                          interrupted = false
                          truncated = false
                          captured = true
                          screenOmitted = false
                          partial = false
                          problem = None }

                    let sharing, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.ShellFinished("main", "run", true, result))
                            initial

                    let sent = sentMessage effects
                    Expect.isTrue sent.context_only "shell record is context-only"
                    Expect.isEmpty sent.captures "user's message reference is excluded"

                    let admitted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted(sent.id, "s", "i", 1L)))
                            sharing

                    Expect.equal
                        (ClientState.conversation admitted).references
                        [ reference ]
                        "reference remains for composer"
                testCase "one shell action owns a noninteractive effect and shares capture completeness once"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"
                    let running, effects = act (ClientAction.RunShell("run", "printf done")) initial

                    match effects with
                    | [ ClientEffect.RunShell(target, id, directory, command, share) ] ->
                        Expect.equal
                            (target, id, directory, command, share)
                            ("main", "run", "/tmp", "printf done", true)
                            "one noninteractive shell effect"
                    | other -> failtestf "Expected one shell effect, got %A" other

                    Expect.equal (ClientState.conversation running).shellRunning (Some "run") "command is active"

                    let result =
                        { command = "printf done"
                          directory = "/tmp"
                          stdout = "done"
                          stderr = ""
                          exitCode = Some 0
                          interrupted = false
                          truncated = true
                          captured = true
                          screenOmitted = true
                          partial = true
                          problem = None }

                    let finished, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.ShellFinished("main", "run", true, result))
                            running

                    let sent = sentMessage effects
                    Expect.isTrue sent.context_only "a shell result does not wake the model"
                    Expect.stringContains sent.text "Directory: /tmp" "shared body retains the execution directory"
                    Expect.stringContains sent.text "done" "ordinary output remains shareable"

                    for marker in
                        [ "[Screen-control output omitted]"
                          "[Command output capture partial]"
                          "[Output capture limit reached]" ] do
                        Expect.equal
                            (sent.text.Split(marker, StringSplitOptions.None).Length)
                            2
                            (marker + " appears once")

                    let metadata = sent.capture.Value
                    Expect.equal metadata.output_kind (Some "stdio") "pipe output is identified"
                    Expect.equal metadata.screen_omitted (Some true) "screen omission is metadata"
                    Expect.equal metadata.partial (Some true) "partial capture is metadata"

                    Expect.stringContains
                        (finished.conversations["main"].items["shell:run"].text)
                        "done"
                        "local result remains readable"
                testCase "history refresh retains the older page cursor"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let request, effects = act (ClientAction.LoadHistory(None, None)) bound
                    let payload = sentHistoryRead effects
                    Expect.equal (ClientJson.text "session_id" payload) "s" "recall targets explicit Session"
                    Expect.isNone (ClientJson.field "session" payload) "recall does not send selector field"
                    use page = JsonDocument.Parse "{\"entries\":[],\"cursor\":\"older\"}"

                    let firstId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (firstId, page.RootElement)))
                            request

                    let refresh, effects = act (ClientAction.LoadHistory(None, None)) loaded

                    let refreshId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use newest = JsonDocument.Parse "{\"entries\":[]}"

                    let refreshed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (refreshId, newest.RootElement)))
                            refresh

                    Expect.equal
                        (ClientState.conversation refreshed).cursor
                        (Some "older")
                        "refresh keeps paging cursor"

                    let paging, effects = act (ClientAction.LoadHistory(Some "older", None)) refreshed

                    let pageId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    let exhausted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (pageId, newest.RootElement)))
                            paging

                    Expect.isNone (ClientState.conversation exhausted).cursor "explicit page load may exhaust cursor"
                testCase "workdir binding changes preserve reasoning effort"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"
                    let chosen, _ = act (ClientAction.SetBinding(None, None, Some "high")) initial
                    let changed, _ = act (ClientAction.SetBinding(Some "/project", None, None)) chosen
                    Expect.equal (ClientState.conversation changed).effort (Some "high") "local choice remains"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) changed

                    let _, effects = act (ClientAction.SetBinding(Some "/other", None, None)) bound

                    let payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(ControlRequest(_, body)) -> Some body
                            | _ -> None)

                    Expect.isNone (ClientJson.field "reasoning_effort" payload) "omitted override stays omitted"
                    Expect.equal (ClientJson.text "workdir" payload) "/other" "directory updated"
                testCase "workspace and detail queries use session_id while settings are untargeted"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let workspace = WorkspaceResponseFixtures.query WorkspaceOperation.List [] bound

                    let _, effects = act workspace bound

                    let payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(WorkspaceRequest(_, body)) -> Some body
                            | _ -> None)

                    Expect.equal (ClientJson.text "session_id" payload) "s" "workspace uses ID"

                    let settings = ClientAction.QuerySettings(SettingsRequest.Get None)

                    let _, effects = act settings bound

                    let payload =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(_, body)) -> Some body
                            | _ -> None)

                    Expect.isNone (ClientJson.field "session_id" payload) "settings query has no Session target"

                    let detail =
                        ClientState.queryHistory
                            { ConversationQuery.empty with
                                record = Some(RecordId.create "c") }
                            bound

                    let _, effects = act detail bound
                    Expect.equal (ClientJson.text "session_id" (sentHistoryRead effects)) "s" "detail uses ID"
                testCase "reply parts merge by sequence and deduplicate by Call"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let receive packet state =
                        (ClientTransition.update 120 40) (ClientEvent.Received packet) state |> fst

                    let first = bound |> receive (Notification.Reply("s", "r2", 2L, "B", Some "turn"))

                    let merged = first |> receive (Notification.Reply("s", "r1", 1L, "A", Some "turn"))

                    let duplicate =
                        merged |> receive (Notification.Reply("s", "r1", 1L, "A", Some "turn"))

                    Expect.equal duplicate.conversations["main"].items["stream:turn"].text "AB" "ordered once"
                    let _, copyEffects = act ClientAction.CopyLatest duplicate
                    let copyBody = sentHistoryRead copyEffects

                    Expect.equal
                        (ClientJson.text "record" copyBody)
                        "turn"
                        "live reply copying resolves the model CallObservation"

                    Expect.equal
                        (ClientJson.text "view" copyBody)
                        "record_text"
                        "notification previews are not treated as source"

                    let loading, effects = act (ClientAction.LoadHistory(None, None)) duplicate

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use page =
                        JsonDocument.Parse
                            "{\"entries\":[{\"id\":\"stream:turn\",\"kind\":\"assistant\",\"label\":\"Agent\",\"text\":\"confirmed\",\"sequence\":3,\"state\":\"complete\"}]}"

                    let confirmed =
                        loading |> receive (HistoryResponseFixtures.notification (id, page.RootElement))

                    let late =
                        confirmed |> receive (Notification.Reply("s", "r3", 4L, "C", Some "turn"))

                    Expect.equal
                        late.conversations["main"].items["stream:turn"].text
                        "confirmed"
                        "retained history wins"
                testCase "completion previews preserve live text until exact source confirms it"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let live, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", "turn", false, "A long streamed answer")))
                            bound

                    let confirming, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Reply("s", "reply", 3L, "A long…", Some "turn")))
                            live

                    let entry = confirming.conversations["main"].items["stream:turn"]
                    Expect.equal entry.text "A long streamed answer" "preview does not replace received body"

                    Expect.equal
                        entry.availability
                        (Some ContentAvailability.Provisional)
                        "live text is not claimed as the retained record"

                    let requestId, body =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal
                        (ClientJson.text "record" body)
                        "turn"
                        "automatic completion reads the retained identity"

                    Expect.equal (ClientJson.text "entry" body) "stream:turn" "display selection stays independent"

                    let copying, duplicate =
                        act (ClientAction.CopyItem(entry.id, CopyContent.Record RecordField.Text)) confirming

                    Expect.isEmpty duplicate "copy shares the in-flight source read"
                    let source = "A corrected final answer"
                    let bytes = int64 (Encoding.UTF8.GetByteCount source)

                    let response =
                        HostJson.serializeToElement
                            {| entry = entry.id
                               field = "text"
                               range_start = 0L
                               range_end = bytes
                               total_bytes = bytes
                               complete = true
                               text = source |}

                    let confirmed, copied =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (requestId, response)))
                            copying

                    Expect.equal confirmed.conversations["main"].items.Count 1 "same display item"
                    Expect.equal confirmed.conversations["main"].items[entry.id].text source "retained source wins"

                    Expect.equal
                        confirmed.conversations["main"].items[entry.id].availability
                        (Some ContentAvailability.Exact)
                        "content confirmed"

                    Expect.equal copied [ ClientEffect.Copy source ] "copy uses confirmed text, not the live candidate"

                testCase "exact history replaces a same-sequence completion preview"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let preview, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Reply("s", "reply", 3L, "preview", Some "turn")))
                            bound

                    let loading, effects = act (ClientAction.LoadHistory(None, None)) preview

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use page =
                        JsonDocument.Parse
                            """{"entries":[{"id":"stream:turn","kind":"assistant","text":"exact retained answer","sequence":3,"state":"complete","availability":"exact"}]}"""

                    let exact, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (request, page.RootElement)))
                            loading

                    Expect.equal
                        exact.conversations["main"].items["stream:turn"].text
                        "exact retained answer"
                        "confirmation improves completeness without a new sequence or identity"

                testCase "permission mode cycles default, accept edits, plan, auto without reaching bypass"
                <| fun () ->
                    for current, expected in
                        [ SessionPermissionMode.Default, SessionPermissionMode.AcceptEdits
                          SessionPermissionMode.AcceptEdits, SessionPermissionMode.Plan
                          SessionPermissionMode.Plan, SessionPermissionMode.Auto
                          SessionPermissionMode.Auto, SessionPermissionMode.Default
                          SessionPermissionMode.Bypass, SessionPermissionMode.Default ] do
                        let snapshot =
                            { session with
                                binding =
                                    { session.binding with
                                        permission_mode = current } }

                        let bound, _ =
                            (ClientTransition.update 120 40)
                                (ClientEvent.Received(Notification.Session snapshot))
                                (ClientState.create "/tmp" "main")

                        let _, effects = act ClientAction.CyclePermissionMode bound

                        match
                            effects
                            |> List.tryPick (function
                                | ClientEffect.Send request -> Some request
                                | _ -> None)
                        with
                        | Some(Request.Control(_, ControlRequest.Bind(owner, change))) ->
                            Expect.equal owner "s" "the selected Session is bound"
                            Expect.equal change.permission_mode (Some expected) "next mode"
                            Expect.isNone change.model "only the mode changes"
                        | other -> failtestf "expected a bind control, got %A" other

                testCase "typed binding controls preserve omitted set and cleared effort"
                <| fun () ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    for action, model, effort in
                        [ ClientAction.SetBinding(None, Some "next", None), Some "next", None
                          ClientAction.SetBinding(None, None, Some "high"), None, Some(Some "high")
                          ClientAction.ClearEffort, None, Some None ] do
                        let _, effects = act action bound

                        let request =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send request -> Some request
                                | _ -> None)

                        match request with
                        | Request.Control(_, ControlRequest.Bind(owner, change)) ->
                            Expect.equal owner "s" "control uses the established Session identity"
                            Expect.equal change.model model "unrelated model choice is omitted"
                            Expect.equal change.reasoning_effort effort "clear remains distinct from omission"

                            Expect.equal
                                (request
                                 |> ClientProtocol.encode
                                 |> Protocol.decode ClientLimits.maxObjectUtf8Bytes)
                                (Ok request)
                                "wire encoding preserves the typed control"
                        | _ -> failtest "Expected a typed binding control."

                testCase "accepted panel control clears loading while keeping later state authoritative"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let opened, _ = act (ClientAction.OpenPanel PanelKind.Settings) bound

                    let requesting, effects =
                        act
                            (ClientState.control
                                (fun session ->
                                    ControlRequest.Bind(
                                        session,
                                        { BindingRequest.empty with
                                            tools = Some [ "open" ] }
                                    ))
                                opened)
                            opened

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send request -> Some(Request.id request)
                            | _ -> None)

                    Expect.equal requesting.panel.Value.request (Some id) "settings shows pending admission"

                    let accepted, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted(id, "s", "control-input", 9L)))
                            requesting

                    Expect.isNone accepted.panel.Value.request "admission clears the pending indicator"

                    Expect.equal
                        accepted.sessions["s"].binding
                        session.binding
                        "receipt does not invent a resulting binding"
                testCase
                    "background updates preserve selection and late query responses do not reopen a dismissed panel"
                <| fun _ ->
                    let initial = ClientState.create (TestPaths.absolutePath "/tmp") "main"
                    let opened, effects = act (ClientAction.OpenPanel PanelKind.Files) initial

                    let requestId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(WorkspaceRequest(id, _) as request) ->
                                Expect.equal
                                    (request |> ClientProtocol.encode |> Protocol.decode 65536)
                                    (Ok request)
                                    "emitted workspace request satisfies the wire contract"

                                Some id
                            | _ -> None)

                    let dismissed, _ = act ClientAction.ClosePanel opened

                    let background =
                        { session with
                            session = "background-session"
                            selector = "background" }

                    let withSession, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session background))
                            dismissed

                    Expect.equal withSession.selected "main" "background Session notification does not switch views"
                    Expect.isNone withSession.panel "background notification does not open a panel"

                    let withReply, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Reply(
                                    "background-session",
                                    "background-call",
                                    1L,
                                    "background reply",
                                    None
                                )
                            ))
                            withSession

                    Expect.equal withReply.selected "main" "background reply does not switch views"
                    Expect.isNone withReply.panel "background reply leaves panels closed"

                    Expect.equal
                        withReply.conversations["background-session"].items["call:background-call"].text
                        "background reply"
                        "background reply is stored with its source Session"

                    use data = JsonDocument.Parse "{\"entries\":[]}"

                    let afterLateResponse, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.forRequest (requestId) None (data.RootElement)
                            ))
                            withReply

                    Expect.equal afterLateResponse.selected "main" "late response preserves the user's selection"
                    Expect.isNone afterLateResponse.panel "late response cannot reopen the dismissed panel"

                    Expect.isFalse
                        (afterLateResponse.pending.ContainsKey requestId)
                        "late response retires its own request"
                testCase "effective settings seed only unbound choices"
                <| fun _ ->
                    let state = ClientState.create "/tmp" "main"
                    let chosen, _ = act (ClientAction.SetBinding(None, Some "personal", None)) state
                    let query = ClientAction.QueryConfiguration
                    let awaiting, effects = act query chosen

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(SettingsRequest(id, _)) -> Some id
                            | _ -> None)

                    use response =
                        JsonDocument.Parse
                            "{\"effective\":{\"kind\":\"openai-responses\",\"model\":\"default\",\"reasoning_effort\":\"high\"},\"saved\":{\"model\":\"later\"}}"

                    let learned, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(id, SettingsFixtures.snapshot response.RootElement)
                            ))
                            awaiting

                    Expect.equal (ClientState.conversation learned).model (Some "personal") "user choice remains"
                    Expect.equal (ClientState.conversation learned).effort (Some "high") "missing choice uses effective"
                    let fresh, _ = act (ClientAction.NewSession "another") learned
                    Expect.equal (ClientState.conversation fresh).model (Some "default") "new draft uses effective"
                    Expect.equal (ClientState.conversation fresh).effort (Some "high") "new effort uses effective"
                testCase "project defaults are displayed without becoming explicit first-message overrides"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let loading, effects = act (ClientAction.QueryConfiguration) initial
                    let id, request = sentSettings effects
                    Expect.equal (ClientJson.text "workdir" request) "/project" "query names this draft directory"

                    let _, effects = act (ClientAction.SendMessage("before-defaults", "hello")) loading
                    let before = sentMessage effects
                    Expect.isNone (Message.model before) "first message need not wait for model defaults"
                    Expect.isNone (Message.reasoningEffort before) "first message need not wait for effort defaults"

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/project" "project-model" "high")
                                )
                            ))
                            loading

                    Expect.equal (ClientState.conversation loaded).model (Some "project-model") "project model is shown"
                    Expect.equal (ClientState.conversation loaded).effort (Some "high") "project effort is shown"

                    Expect.equal
                        loaded.conversationDefaults.Value.effective.model
                        "global"
                        "effective remains the backend configuration"

                    let _, effects = act (ClientAction.SendMessage("after-defaults", "hello")) loaded
                    let after = sentMessage effects
                    Expect.isNone (Message.model after) "automatic model is resolved by the backend at admission"

                    Expect.isNone
                        (Message.reasoningEffort after)
                        "automatic effort is resolved by the backend at admission"
                testCase "directory changes refresh automatic defaults and preserve explicit choices"
                <| fun _ ->
                    let initial = ClientState.create "/first" "main"
                    let loading, effects = act (ClientAction.QueryConfiguration) initial
                    let id, _ = sentSettings effects

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/first" "first-model" "medium")
                                )
                            ))
                            loading

                    let chosen, _ =
                        act (ClientAction.SetBinding(None, Some "personal-model", None)) loaded

                    let moved, effects =
                        act (ClientAction.SetBinding(Some "/second", None, None)) chosen

                    let id, request = sentSettings effects
                    Expect.equal (ClientJson.text "workdir" request) "/second" "new directory receives its own query"

                    Expect.equal
                        (ClientState.conversation moved).model
                        (Some "personal-model")
                        "explicit model survives directory change"

                    Expect.isNone
                        (ClientState.conversation moved).effort
                        "old automatic effort is cleared while loading"

                    let refreshed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/second" "second-model" "high")
                                )
                            ))
                            moved

                    Expect.equal
                        (ClientState.conversation refreshed).model
                        (Some "personal-model")
                        "query preserves explicit model"

                    Expect.equal
                        (ClientState.conversation refreshed).effort
                        (Some "high")
                        "query refreshes automatic effort"

                    let explicit, _ = act (ClientAction.SetBinding(None, None, Some "max")) refreshed
                    let _, effects = act (ClientAction.SendMessage("explicit", "hello")) explicit
                    let message = sentMessage effects
                    Expect.equal (Message.model message) (Some "personal-model") "first message carries explicit model"
                    Expect.equal (Message.reasoningEffort message) (Some "max") "first message carries explicit effort"

                    let cleared, effects = act ClientAction.ClearEffort explicit
                    let id, _ = sentSettings effects

                    let reset, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/second" "second-model" "high")
                                )
                            ))
                            cleared

                    Expect.equal
                        (ClientState.conversation reset).effort
                        (Some "high")
                        "clearing restores project default"

                    let _, effects = act (ClientAction.SendMessage("reset", "hello")) reset

                    Expect.isNone
                        (Message.reasoningEffort (sentMessage effects))
                        "cleared selection inherits at admission"
                testCase "late defaults stay with their originating draft and latest directory query"
                <| fun _ ->
                    let initial = ClientState.create "/first" "main"
                    let loading, effects = act (ClientAction.QueryConfiguration) initial
                    let firstId, _ = sentSettings effects
                    let second, _ = act (ClientAction.SetBinding(Some "/second", None, None)) loading
                    let back, effects = act (ClientAction.SetBinding(Some "/first", None, None)) second
                    let latestId, _ = sentSettings effects

                    let latest, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    latestId,
                                    SettingsFixtures.snapshot (projectDefaults "/first" "latest-model" "high")
                                )
                            ))
                            back

                    let stale, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    firstId,
                                    SettingsFixtures.snapshot (projectDefaults "/first" "old-model" "low")
                                )
                            ))
                            latest

                    Expect.equal
                        (ClientState.conversation stale).model
                        (Some "latest-model")
                        "old response from the same directory cannot replace a newer query"

                    let loading, effects = act (ClientAction.QueryConfiguration) stale
                    let id, _ = sentSettings effects
                    let other, _ = act (ClientAction.NewSession "other") loading
                    let other, _ = act (ClientAction.SetBinding(Some "/third", None, None)) other

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/first" "main-model" "medium")
                                )
                            ))
                            other

                    Expect.equal received.selected "other" "reply does not change selected draft"

                    Expect.equal
                        received.conversations["main"].model
                        (Some "main-model")
                        "reply updates its source draft"

                    Expect.isNone received.conversations["other"].model "reply does not seed another directory"
                testCase "defaults replies cannot rebind an admitted Session"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"
                    let loading, effects = act (ClientAction.QueryConfiguration) initial
                    let id, _ = sentSettings effects

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) loading

                    let after, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/tmp" "project-model" "low")
                                )
                            ))
                            bound

                    Expect.equal
                        (ClientState.conversation after).model
                        (Some session.binding.model)
                        "saved binding remains authoritative"

                    Expect.equal
                        (ClientState.conversation after).effort
                        session.binding.reasoning_effort
                        "saved effort remains authoritative"
                testCase "failed project defaults clear automatic display values and keep explicit choices"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let loading, effects = act (ClientAction.QueryConfiguration) initial
                    let id, _ = sentSettings effects

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(
                                    id,
                                    SettingsFixtures.snapshot (projectDefaults "/project" "project-model" "high")
                                )
                            ))
                            loading

                    let chosen, _ =
                        act (ClientAction.SetBinding(None, Some "personal-model", None)) loaded

                    let loading, effects = act (ClientAction.QueryConfiguration) chosen
                    let id, _ = sentSettings effects

                    let failed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some id
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "Invalid project configuration." }
                            ))
                            loading

                    Expect.equal
                        (ClientState.conversation failed).model
                        (Some "personal-model")
                        "explicit model remains available"

                    Expect.isNone (ClientState.conversation failed).effort "failed automatic effort is unavailable"
                    Expect.equal failed.notice (Some "Invalid project configuration.") "configuration error is visible"
                testCase "global configuration with a null project loads without rebinding a Session"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let loading, effects = act (ClientAction.QueryConfiguration) bound
                    let id, request = sentSettings effects
                    Expect.isNone (ClientJson.field "workdir" request) "existing Session queries global configuration"

                    use response =
                        JsonDocument.Parse
                            """{"effective":{"kind":"openai-responses","model":"global"},"saved":{"model":"saved-global"},"project":null}"""

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Settings(id, SettingsFixtures.snapshot response.RootElement)
                            ))
                            loading

                    Expect.isSome loaded.conversationDefaults "global response is retained"
                    let configuration = loaded.conversationDefaults.Value

                    Expect.equal configuration.effective.model "global" "global model is available"

                    Expect.equal
                        (ClientState.conversation loaded).model
                        (Some session.binding.model)
                        "existing binding is preserved"
                testCase "history around target remains until revealed"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let loading, effects =
                        act
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                            bound

                    Expect.isNonEmpty effects "around request sent"

                    Expect.equal
                        (ClientState.conversation loading).reveal
                        (Some(HistoryTarget.recordOnly (RecordId.create "record")))
                        "target retained"

                    let cleared, _ =
                        act (ClientAction.ClearReveal(HistoryTarget.recordOnly (RecordId.create "record"))) loading

                    Expect.isNone (ClientState.conversation cleared).reveal "reveal consumed"
                testCase "successful model Call waits for the retained reply"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let streamed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", "turn", false, "partial")))
                            bound

                    let settled, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Call(call CallRunState.Settled "a" 2L)))
                            streamed

                    Expect.equal
                        settled.conversations["main"].items["stream:turn"].state
                        ItemState.Streaming
                        "successful completion is not an interruption"
                testCase "one host command card separates approval from execution through updates and resizing"
                <| fun _ ->
                    let update notification state =
                        ClientTransition.update 120 40 (ClientEvent.Received notification) state |> fst

                    let review status =
                        Some
                            { reviewer = "model"
                              status = status
                              rationale = "Within scope." }

                    let request =
                        { call CallRunState.Running "" 1L with
                            call = "host-command"
                            target = CallTargetView.Tool "shell"
                            approval = review "reviewing"
                            summary =
                                Some
                                    { action = "Run on host"
                                      subject = Some "printf 'approved task'"
                                      outcome = None
                                      detail =
                                        Some
                                            "Backend host · unrestricted account access · outside Docker.\nDirectory: `/tmp/中文`\nRequest reason: `Complete the requested task.`\nCommand:\n```text\nprintf 'approved task'\n```" } }

                    let initial =
                        ClientState.create "/tmp" "main" |> update (Notification.Session session)

                    let reviewing = initial |> update (Notification.Call request)

                    let entry width height snapshot =
                        let projected = ClientPresentationFixture.initialize width height snapshot

                        let entries =
                            projected.interaction.readers[ReaderKey.Conversation "main"].Entries
                            |> List.filter (fun value -> value.id = "call:host-command")

                        entries |> List.exactlyOne

                    let pending = entry 120 40 reviewing
                    Expect.stringContains pending.summary.text "Reviewing" "explicit review state"
                    Expect.stringContains pending.text "printf 'approved task'" "command shown before decision"
                    Expect.stringContains pending.text "unrestricted account access" "scope shown before decision"
                    Expect.stringContains pending.text "/tmp/中文" "directory shown before decision"

                    let approved =
                        { request with
                            sequence = 2L
                            approval = review "approved" }

                    let running = reviewing |> update (Notification.Call approved)

                    let finished =
                        running
                        |> update (
                            Notification.Call
                                { approved with
                                    state = CallRunState.Settled
                                    sequence = 3L
                                    result =
                                        Some
                                            """{"status":"ok","execution_target":"host","command_state":"exited","exit_code":0}"""
                                    summary =
                                        approved.summary
                                        |> Option.map (fun summary -> { summary with outcome = Some "exit 0" }) }
                        )

                    for width, height in [ 120, 40; 80, 24; 60, 40; 160, 16; 40, 12 ] do
                        let executed = entry width height finished
                        Expect.stringContains executed.summary.text "Approved" "review retained"
                        Expect.stringContains executed.summary.text "Run on host" "target explicit"
                        Expect.stringContains executed.summary.text "exit 0" "execution outcome separate"
                        Expect.stringContains executed.text "Within scope." "rationale shown"
                        Expect.stringContains executed.text "printf 'approved task'" "same command retained"
                        Expect.stringContains executed.text "Execution target: `host`" "result is readable"
                        Expect.stringContains executed.text "unrestricted account access" "scope retained"

                    let retained = entry 80 24 { finished with calls = Map.empty }
                    Expect.stringContains retained.summary.text "Approved" "no dependency on live call map"
                    Expect.stringContains retained.text "printf 'approved task'" "no cross-record lookup"
                    let stale = finished |> update (Notification.Call request) |> entry 80 24

                    Expect.stringContains stale.summary.text "Approved" "older review event cannot overwrite execution"

                    for status, label in
                        [ "denied", "Approval denied"
                          "failed", "Review failed"
                          "cancelled", "Review cancelled"
                          "awaiting_user", "Awaiting approval" ] do
                        let projected =
                            initial
                            |> update (
                                Notification.Call
                                    { request with
                                        approval = review status }
                            )
                            |> entry 40 12

                        Expect.stringContains projected.summary.text label "review outcomes stay distinct"

                    let launchFailed =
                        running
                        |> update (
                            Notification.Call
                                { approved with
                                    state = CallRunState.Settled
                                    sequence = 3L
                                    problem = Some "Launch failed" }
                        )
                        |> entry 80 24

                    Expect.stringContains launchFailed.summary.text "Approved" "approval is not launch success"
                    Expect.stringContains launchFailed.text "Launch failed" "execution failure retained"
                testCase "tool expansion shows latest outcome and diagnostic records remain loadable"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let tool =
                        { call CallRunState.Running "a" 1L with
                            target = (CallTargetView.Tool "shell")
                            arguments = Some "{\"command\":\"pwd\"}" }

                    let listed, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Call tool)) bound

                    let requested, effects = act (ClientAction.ToggleDetails "call:turn") listed

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use page =
                        JsonDocument.Parse
                            "{\"entries\":[{\"id\":\"call:turn\",\"kind\":\"tool\",\"label\":\"shell\",\"call\":\"turn\",\"arguments\":\"{\\\"command\\\":\\\"pwd\\\"}\",\"sequence\":1},{\"id\":\"observation:2\",\"kind\":\"observation\",\"call\":\"turn\",\"text\":\"second\",\"state\":\"returned\",\"sequence\":3},{\"id\":\"observation:1\",\"record\":\"1\",\"kind\":\"observation\",\"call\":\"turn\",\"text\":\"first\",\"state\":\"failed\",\"sequence\":2}]}"

                    let detailed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (id, page.RootElement)))
                            requested

                    let view = detailed.conversations["main"]

                    Expect.equal
                        view.items["call:turn"].text
                        listed.conversations["main"].items["call:turn"].text
                        "detail does not replace the Call preview"

                    Expect.equal
                        (view.toolDetails["turn"] |> List.map _.id)
                        [ "call:turn"; "observation:2"; "observation:1" ]
                        "raw detail records retain response order"

                    Expect.equal
                        (view.toolDetails["turn"] |> List.item 1 |> _.text)
                        "second"
                        "CallObservation text remains raw"

                    let projected = ClientPresentationFixture.initialize 100 40 detailed

                    let text =
                        projected.interaction.readers[(ReaderKey.Conversation "main")].Entries
                        |> List.find (fun entry -> entry.id = "call:turn")
                        |> _.text

                    Expect.isFalse (text.Contains "pwd") "arguments require explicit inspection"
                    Expect.isFalse (text.Contains "first") "older observations require explicit inspection"
                    Expect.isTrue (text.Contains "second") "latest outcome is readable immediately"

                    let diagnostics =
                        ToolPresentation.detailProjection view.items["call:turn"] view.toolDetails["turn"]

                    Expect.isTrue
                        (diagnostics.arguments |> Option.exists (fun value -> value.Contains "pwd"))
                        "arguments remain inspectable"

                    Expect.equal
                        (diagnostics.records |> List.map _.id)
                        [ "call:turn"; "observation:1"; "observation:2" ]
                        "diagnostics preserve ordered source identities"

                    Expect.isFalse (view.items.ContainsKey "observation:1") "CallObservation remains inside tool detail"

                    let loading, effects =
                        act (ClientAction.LoadRecordText("observation:1", RecordField.Text)) detailed

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use full =
                        JsonDocument.Parse
                            "{\"entry\":\"observation:1\",\"field\":\"text\",\"range_start\":0,\"range_end\":14,\"total_bytes\":14,\"complete\":true,\"text\":\"first retained\"}"

                    let loaded, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (request, full.RootElement)))
                            loading

                    Expect.equal
                        ((ClientConversations.tryItem "observation:1" (ClientState.conversation loaded)).Value.fullText[RecordField.Text])
                        "first retained"
                        "full diagnostic text is stored with its source record"

                    let _, effects =
                        act (ClientAction.CopyItem("observation:1", CopyContent.Record RecordField.Text)) loaded

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Copy "first retained" -> true
                             | _ -> false))
                        "copy uses exact loaded diagnostic text"

                testCase "tool detail renders result text through the generic formatter beside its reference"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let tool =
                        { call CallRunState.Running "a" 1L with
                            target = (CallTargetView.Tool "open")
                            summary =
                                Some
                                    { action = "Read"
                                      subject = Some "example.txt"
                                      outcome = None
                                      detail = None }
                            arguments = Some "{\"path\":\"example.txt\"}" }

                    let listed, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Call tool)) bound

                    let requested, effects = act (ClientAction.ToggleDetails "call:turn") listed

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    let metadata =
                        JsonSerializer.Serialize
                            {| text = "first\nsecond"
                               offset = 0
                               end_offset = 12
                               file_byte_length = 12
                               byte_length = 12
                               digest = String.replicate 64 "a"
                               available = true
                               text_truncated = false |}

                    let raw =
                        metadata
                        + "\n[content sha256:"
                        + String.replicate 64 "a"
                        + "; 12 bytes; text/plain]\n"

                    let page =
                        HostJson.serializeToElement
                            {| entries =
                                [| {| id = "observation:open"
                                      kind = "observation"
                                      call = "turn"
                                      sequence = 2L
                                      text = raw
                                      state = "returned"
                                      parts =
                                       [| {| kind = "text"
                                             text = metadata
                                             digest = ""
                                             media_type = ""
                                             byte_length = 0L |}
                                          {| kind = "reference"
                                             text = ""
                                             digest = String.replicate 64 "a"
                                             media_type = "text/plain"
                                             byte_length = 12L |} |] |} |] |}

                    let detailed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (id, page)))
                            requested

                    let observation =
                        detailed.conversations["main"].toolDetails["turn"]
                        |> List.find (fun item -> item.id = "observation:open")

                    Expect.equal observation.text raw "CallObservation retains exact open output"
                    Expect.equal observation.parts.Length 2 "inline text and content reference remain distinct"

                    let projected = ClientPresentationFixture.initialize 100 40 detailed

                    let text =
                        projected.interaction.readers[(ReaderKey.Conversation "main")].Entries
                        |> List.find (fun entry -> entry.id = "call:turn")
                        |> _.text

                    Expect.isTrue
                        (text.Contains "Text:\n```text\nfirst\nsecond\n```")
                        "multi-line text is a literal block with its real newline"

                    Expect.isFalse (text.Contains "first\\nsecond") "text is not escaped JSON"

                    Expect.isTrue
                        (text.Contains("Text attachment · View full content", StringComparison.Ordinal))
                        "the retained reference stays visible as its own part"

                    let entry =
                        projected.interaction.readers[(ReaderKey.Conversation "main")].Entries
                        |> List.find (fun entry -> entry.id = "call:turn")

                    Expect.equal entry.label "running · Read · example.txt" "the header keeps state and path only"
                testCase "a newer live tool Call invalidates cached detail"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let tool =
                        { call CallRunState.Running "a" 1L with
                            target = (CallTargetView.Tool "shell") }

                    let listed, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Call tool)) bound

                    let requested, effects = act (ClientAction.ToggleDetails "call:turn") listed

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use page =
                        JsonDocument.Parse
                            "{\"entries\":[{\"id\":\"call:turn\",\"kind\":\"tool\",\"call\":\"turn\",\"sequence\":1},{\"id\":\"observation:a\",\"kind\":\"observation\",\"call\":\"turn\",\"text\":\"old result\",\"sequence\":2}]}"

                    let detailed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (id, page.RootElement)))
                            requested

                    Expect.isTrue (detailed.conversations["main"].toolDetails.ContainsKey "turn") "detail was cached"

                    let duplicate, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Call tool)) detailed

                    Expect.isTrue
                        (duplicate.conversations["main"].toolDetails.ContainsKey "turn")
                        "duplicate Call keeps detail"

                    let newer, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Call
                                    { tool with
                                        sequence = 3L
                                        state = CallRunState.Settled }
                            ))
                            duplicate

                    Expect.isFalse
                        (newer.conversations["main"].toolDetails.ContainsKey "turn")
                        "newer Call drops stale detail"
                testCase "expanding visible reasoning never inserts raw model-call detail into the conversation"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let streamed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Delta("s", "turn", true, "Visible summary")))
                            bound

                    let expanded, effects =
                        act (ClientAction.ToggleDetails "stream:turn:reasoning") streamed

                    Expect.isEmpty effects "reasoning text is already present; tool detail query is inappropriate"

                    Expect.isTrue
                        (expanded.conversations["main"].expanded.Contains "stream:turn:reasoning")
                        "reasoning expands locally"

                    Expect.equal expanded.conversations["main"].items.Count 1 "no model or reply Call rows appear"
                testCase "shared shell result keeps one display entry through admission and history"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let result =
                        { command = "pwd"
                          directory = "/tmp"
                          stdout = "/tmp"
                          stderr = ""
                          exitCode = Some 0
                          interrupted = false
                          truncated = false
                          captured = true
                          screenOmitted = false
                          partial = false
                          problem = None }

                    let sharing, effects =
                        (ClientTransition.update 120 40) (ClientEvent.ShellFinished("main", "run", true, result)) bound

                    let message = sentMessage effects
                    Expect.equal message.id "shell-run" "share request tracks local command"
                    Expect.equal sharing.conversations["main"].items.Count 1 "single sharing row"

                    let projected = ClientPresentationFixture.initialize 80 24 sharing

                    let shell =
                        projected.interaction.readers[(ReaderKey.Conversation "main")].Entries
                        |> List.find (fun entry -> entry.id = "shell:run")

                    Expect.isTrue
                        shell.complete
                        "sharing admission does not turn finished command output into a live tail"

                    let pending = sharing.pending[message.id]

                    let renamed =
                        { message with
                            id = "opaque/request · 1" }

                    let sharing =
                        { sharing with
                            pending =
                                sharing.pending
                                    .Remove(message.id)
                                    .Add(
                                        renamed.id,
                                        { pending with
                                            request = Request.Message renamed }
                                    ) }

                    let admitted, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Accepted(renamed.id, "s", "input-id", 2L)))
                            sharing

                    Expect.equal admitted.conversations["main"].items.Count 1 "admission updates same row"

                    Expect.equal
                        admitted.conversations["main"].items["shell:run"].state
                        ItemState.Shared
                        "explicit origin survives an opaque request id"

                    Expect.isTrue (admitted.conversations["main"].items.ContainsKey "shell:run") "stable local identity"

                    let recallId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use page =
                        JsonDocument.Parse
                            "{\"entries\":[{\"id\":\"input:input-id\",\"kind\":\"context\",\"text\":\"retained copy\",\"sequence\":2,\"state\":\"complete\"}]}"

                    let retained, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (recallId, page.RootElement)))
                            admitted

                    Expect.equal retained.conversations["main"].items.Count 1 "history merges into the same row"

                    Expect.equal
                        retained.conversations["main"].items["shell:run"].text
                        "/tmp"
                        "display body is captured output, without execution metadata"

                    let metadata =
                        retained.conversations["main"].items["shell:run"].metadata.Value.shell.Value

                    Expect.equal metadata.command (Some "pwd") "command remains inspectable"
                    Expect.equal metadata.directory (Some "/tmp") "directory remains inspectable"
                    Expect.equal metadata.captured (Some true) "capture state retained"
                testCase "reopened shell copies output separately from the shared model record"
                <| fun _ ->
                    let bound, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Session session))
                            (ClientState.create "/tmp" "main")

                    let result =
                        { command = "printf 中文"
                          directory = "/tmp/工作"
                          stdout = "中文🙂\nUser shell: literal output"
                          stderr = "warning"
                          exitCode = Some 0
                          interrupted = false
                          truncated = false
                          captured = true
                          screenOmitted = false
                          partial = false
                          problem = None }

                    let local, effects =
                        (ClientTransition.update 120 40) (ClientEvent.ShellFinished("main", "run", true, result)) bound

                    let message = sentMessage effects
                    let localItem = local.conversations["main"].items["shell:run"]
                    let retainedText = message.text

                    let reopenedItem =
                        { localItem with
                            id = "input:retained"
                            kind = ItemKind.Context
                            textContent = ClientText.ofString retainedText
                            availability = Some ContentAvailability.Exact }

                    let view = bound.conversations["main"]

                    let reopened =
                        { bound with
                            conversations =
                                bound.conversations.Add(
                                    "main",
                                    { view with
                                        items = Map.ofList [ reopenedItem.id, reopenedItem ] }
                                ) }

                    let _, outputEffects =
                        act (ClientAction.CopyItem(reopenedItem.id, CopyContent.ShellOutput)) reopened

                    let _, sourceEffects =
                        act (ClientAction.CopyItem(reopenedItem.id, CopyContent.Record RecordField.Text)) reopened

                    Expect.equal
                        outputEffects
                        [ ClientEffect.Copy result.output ]
                        "copy excludes model record prefix and preserves Unicode and channel labels"

                    Expect.equal
                        sourceEffects
                        [ ClientEffect.Copy retainedText ]
                        "source copy preserves the exact shared record"

                    Expect.isTrue
                        (retainedText.Contains "Directory: /tmp/工作")
                        "model context keeps execution information"

                    let _, localEffects =
                        act (ClientAction.CopyItem(localItem.id, CopyContent.ShellOutput)) local

                    Expect.equal localEffects outputEffects "live and reopened output copying agree"

                testCase "uncaptured local shell result retains execution details without inventing output"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let result =
                        { command = "top"
                          directory = "/work"
                          stdout = ""
                          stderr = ""
                          exitCode = Some 0
                          interrupted = false
                          truncated = false
                          captured = false
                          screenOmitted = false
                          partial = false
                          problem = None }

                    let finished, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.ShellFinished("main", "terminal", false, result))
                            initial

                    Expect.isEmpty effects "local shell does not create a host message"

                    let item = finished.conversations["main"].items["shell:terminal"]
                    Expect.equal item.state ItemState.LocalOnly "local result is marked unshared"
                    Expect.equal item.text "" "no invented output or metadata preamble"
                    let metadata = item.metadata.Value.shell.Value
                    Expect.equal metadata.command (Some "top") "command persists"
                    Expect.equal metadata.directory (Some "/work") "directory persists"
                    Expect.equal metadata.captured (Some false) "capture state remains explicit"
                testCase "copy reply loads exact UTF-8 ranges once and cancels clipboard delivery when the user leaves"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let loading, effects = act (ClientAction.LoadHistory(None, None)) bound

                    let historyId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    use page =
                        JsonDocument.Parse
                            "{\"entries\":[{\"id\":\"stream:turn\",\"record\":\"observation-raw\",\"kind\":\"assistant\",\"label\":\"Assistant\",\"text\":\"preview\",\"sequence\":5,\"state\":\"complete\",\"availability\":\"chunked\",\"part_count\":1}]}"

                    let listed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (historyId, page.RootElement)))
                            loading

                    let reference =
                        JsonFixture.objectValue
                            [ "kind", JsonFixture.value "reference"
                              "digest", JsonFixture.value (String.replicate 64 "a") ]

                    let view = listed.conversations["main"]

                    let referenced =
                        { listed with
                            conversations =
                                listed.conversations.Add(
                                    "main",
                                    { view with
                                        items =
                                            view.items.Add(
                                                "stream:turn",
                                                { view.items["stream:turn"] with
                                                    availability = Some ContentAvailability.Exact
                                                    parts = [ reference.Deserialize<HistoryPart>() |> nonNull ] }
                                            ) }
                                ) }

                    let _, referenceEffects = act ClientAction.CopyLatest referenced

                    Expect.equal
                        (ClientJson.text "view" (sentHistoryRead referenceEffects))
                        "record_text"
                        "an exact record containing references still requires source loading"

                    let requesting, effects = act ClientAction.CopyLatest listed

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Copy _ -> true
                             | _ -> false))
                        "preview is never copied"

                    let _, repeated = act ClientAction.CopyLatest requesting
                    Expect.isEmpty repeated "repeated copy reuses the in-flight read"

                    let firstId, firstBody =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.text "record" firstBody) "observation-raw" "query uses raw record"
                    Expect.equal (ClientJson.text "entry" firstBody) "stream:turn" "entry keeps display identity"
                    Expect.equal (ClientJson.number "maximum_bytes" firstBody) 16384L "backend chunk bound"

                    use chunk1 =
                        JsonDocument.Parse
                            "{\"entry\":\"stream:turn\",\"field\":\"text\",\"range_start\":0,\"range_end\":3,\"total_bytes\":8,\"complete\":false,\"text\":\"界\"}"

                    let partial, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (firstId, chunk1.RootElement)))
                            requesting

                    let secondId, secondBody =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.number "offset" secondBody) 3L "next chunk starts at byte boundary"

                    Expect.equal
                        partial.conversations["main"].items["stream:turn"].text
                        "preview"
                        "preview remains until complete"

                    use chunk2 =
                        JsonDocument.Parse
                            "{\"entry\":\"stream:turn\",\"field\":\"text\",\"range_start\":3,\"range_end\":8,\"total_bytes\":8,\"complete\":true,\"text\":\" done\"}"

                    let loaded, copied =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (secondId, chunk2.RootElement)))
                            partial

                    let item = loaded.conversations["main"].items["stream:turn"]
                    Expect.equal item.text "界 done" "complete text replaces preview"
                    Expect.equal item.availability (Some ContentAvailability.Exact) "copy can distinguish completeness"

                    Expect.equal
                        copied
                        [ ClientEffect.Copy "界 done" ]
                        "the original copy action completes without another click"

                    let _, duplicate =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (secondId, chunk2.RootElement)))
                            loaded

                    Expect.isEmpty duplicate "duplicate response cannot overwrite the clipboard twice"

                    let switched, _ = act (ClientAction.NewSession "elsewhere") partial
                    let back, _ = act (ClientAction.SelectSession "s") switched

                    let _, stale =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (secondId, chunk2.RootElement)))
                            back

                    Expect.isEmpty stale "switching away and back cancels the old copy intent"

                    let failed, failedEffects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some secondId
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "Content is unavailable." }
                            ))
                            partial

                    Expect.isEmpty failedEffects "read failure never copies a preview"
                    Expect.isNone failed.pendingCopy "failure retires the copy intent"
                    Expect.equal failed.notice (Some "Content is unavailable.") "failure is visible"

                    let invalid =
                        JsonFixture.objectValue
                            [ "entry", JsonFixture.value "stream:turn"
                              "field", JsonFixture.value "text"
                              "range_start", JsonFixture.integer 3L
                              "range_end", JsonFixture.integer 8L
                              "total_bytes", JsonFixture.integer 8L
                              "complete", JsonFixture.boolean true
                              "text", JsonFixture.value "x" ]

                    let rejected, rejectedEffects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (secondId, invalid)))
                            partial

                    Expect.isEmpty rejectedEffects "incorrect byte counts cannot produce a copied result"
                    Expect.isNone rejected.pendingCopy "malformed result cancels copy"

                    let disconnected, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "closed") partial

                    let _, late =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (secondId, chunk2.RootElement)))
                            disconnected

                    Expect.isEmpty late "disconnected queries cannot copy late results"

                    let replaced, immediate = act (ClientAction.Copy "selected text") partial
                    Expect.equal immediate [ ClientEffect.Copy "selected text" ] "new explicit copy wins"

                    let _, lateCopy =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (secondId, chunk2.RootElement)))
                            replaced

                    Expect.isEmpty lateCopy "the old background load cannot overwrite the newer selection"
                testCase "digest part reads bounded exact bytes and advances on explicit More"
                <| fun _ ->
                    let initial = ClientState.create "/tmp" "main"

                    let bound, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Received(Notification.Session session)) initial

                    let loading, effects = act (ClientAction.LoadHistory(None, None)) bound

                    let historyId =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    let digest = String.replicate 64 "a"

                    use page =
                        JsonDocument.Parse(
                            "{\"entries\":[{\"id\":\"input:1\",\"kind\":\"user\",\"text\":\"preview\",\"sequence\":1,\"parts\":[{\"kind\":\"reference\",\"digest\":\""
                            + digest
                            + "\",\"byte_length\":5,\"media_type\":\"text/plain\"}]}]}"
                        )

                    let listed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (historyId, page.RootElement)))
                            loading

                    let requesting, effects = act (ClientAction.LoadContentPart("input:1", 0)) listed

                    let firstId, firstBody =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.text "view" firstBody) "content_bytes" "authorized content endpoint"
                    Expect.equal (ClientJson.text "session_id" firstBody) "s" "read scoped to Session"
                    Expect.equal (ClientJson.text "digest" firstBody) digest "retained part identity"
                    Expect.equal (ClientJson.number "maximum_bytes" firstBody) 16384L "bounded chunk"

                    let _, duplicate = act (ClientAction.LoadContentPart("input:1", 0)) requesting
                    Expect.isEmpty duplicate "one pending read per content part"

                    let failed, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some firstId
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "Read failed." }
                            ))
                            requesting

                    let _, retry = act (ClientAction.LoadContentPart("input:1", 0)) failed
                    Expect.hasLength retry 1 "a rejected read releases its pending content position"

                    let disconnected, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "closed") requesting

                    let late, lateEffects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(HistoryResponseFixtures.notification (firstId, JsonFixture.empty)))
                            disconnected

                    Expect.isEmpty lateEffects "a disconnected request cannot produce effects"
                    Expect.isEmpty late.conversations["main"].items["input:1"].contentSlices "late data stays unapplied"

                    use firstChunk =
                        JsonDocument.Parse(
                            "{\"digest\":\""
                            + digest
                            + "\",\"media_type\":\"text/plain\",\"byte_length\":5,\"range_start\":0,\"range_end\":3,\"complete\":false,\"text\":\"abc\",\"base64\":\"YWJj\"}"
                        )

                    let partial, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification (firstId, firstChunk.RootElement)
                            ))
                            requesting

                    Expect.equal
                        partial.conversations["main"].items["input:1"].contentSlices[0].base64
                        "YWJj"
                        "exact returned bytes are retained"

                    let more, effects = act (ClientAction.LoadContentPart("input:1", 0)) partial

                    let secondId, secondBody =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.number "offset" secondBody) 3L "More advances by exact byte range"

                    use finalChunk =
                        JsonDocument.Parse(
                            "{\"digest\":\""
                            + digest
                            + "\",\"media_type\":\"text/plain\",\"byte_length\":5,\"range_start\":3,\"range_end\":5,\"complete\":true,\"text\":\"de\",\"base64\":\"ZGU=\"}"
                        )

                    let complete, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification (secondId, finalChunk.RootElement)
                            ))
                            more

                    let _, redundant = act (ClientAction.LoadContentPart("input:1", 0)) complete
                    Expect.isEmpty redundant "complete content does not fetch another range"
                testCase "capture receipt clears only its own panel loading marker"
                <| fun _ ->
                    let initial = ClientState.create (TestPaths.absolutePath "/tmp") "main"
                    let id = "capture-request"

                    let request =
                        Request.Workspace(
                            id,
                            { target = WorkspaceTarget.Directory(TestPaths.absolutePath "/tmp")
                              action = WorkspaceAction.CaptureFile((TestPaths.absolutePath "/tmp/a"), 0L, None, None) }
                        )

                    let panel =
                        { saveOnClose = true
                          view = PanelViewState.Empty
                          viewIdentity = 0L
                          owner = initial.selected
                          state =
                            PanelState.Files
                                { WorkspacePanelState.Empty with
                                    data =
                                        Some(
                                            WorkspaceReply.Preview
                                                { path = TestPaths.absolutePath "/tmp/a"
                                                  version = "v1"
                                                  text = Some "content"
                                                  rangeStart = 0L
                                                  rangeEnd = 7L
                                                  totalBytes = 7L
                                                  comparison = None
                                                  mediaType = Some "text/plain"
                                                  lineStart = Some 1L }
                                        ) }
                          request = Some id
                          notice = None }

                    let pending, _ =
                        act
                            (ClientAction.SendRequest request)
                            { initial with
                                activePanel = Some 1L
                                viewSequence = 1L
                                panels = initial.panels.Add(1L, panel) }

                    use captured =
                        JsonDocument.Parse(
                            (WorkspaceResponseFixtures.captureFile "token-1" (TestPaths.absolutePath "/tmp/a") "content")
                                .GetRawText()
                        )

                    let received, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                WorkspaceResponseFixtures.notification
                                    WorkspaceOperation.Capture
                                    (id)
                                    (captured.RootElement)
                            ))
                            pending

                    Expect.isNone received.panel.Value.request "matching capture clears Loading"
                    Expect.isSome received.panel.Value.data "preview remains available"
                    Expect.equal received.panel.Value.data panel.data "capture preserves the exact preview"
                    Expect.equal (ClientState.conversation received).references.Length 1 "reference is captured" ]
          testList
              "integration"
              [ testCaseTask "clients share an explicit host and disconnect preserves admitted work"
                <| fun () ->
                    task {
                        if OperatingSystem.IsLinux() then
                            let root =
                                Path.Combine(Path.GetTempPath(), "galatea-tui-open-" + Guid.NewGuid().ToString("N"))

                            Directory.CreateDirectory root |> ignore
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)

                            try
                                let directory = Path.Combine(root, "galatea")
                                let path = directory
                                use hostStop = new CancellationTokenSource()
                                let ready = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)

                                let host =
                                    AgentBackend.start
                                        Composition.services
                                        directory
                                        (fun () -> ready.SetResult())
                                        hostStop.Token

                                use _cleanup =
                                    { new IAsyncDisposable with
                                        member _.DisposeAsync() =
                                            ValueTask(
                                                task {
                                                    hostStop.Cancel()
                                                    let! _ = host
                                                    return ()
                                                }
                                                :> Task
                                            ) }

                                let! awaited1 = Task.WhenAny(ready.Task, host :> Task).WaitAsync(timeout.Token)
                                awaited1 |> ignore

                                if host.IsCompleted then
                                    let! awaited2 = host
                                    failtestf "Host exited before clients connected: %A" (awaited2)

                                let firstConnection =
                                    Task.Run<Result<IClientConnection, string>>(fun () ->
                                        HttpClientConnection.Attach(directory, None, timeout.Token))

                                let secondConnection =
                                    Task.Run<Result<IClientConnection, string>>(fun () ->
                                        HttpClientConnection.Attach(directory, None, timeout.Token))

                                let! connections = Task.WhenAll(firstConnection, secondConnection)

                                let client, otherClient =
                                    connections[0] |> Result.defaultWith failtest,
                                    connections[1] |> Result.defaultWith failtest

                                File.WriteAllText(Path.Combine(root, "attachment.txt"), "original attachment")

                                let response =
                                    exchange
                                        client
                                        1024
                                        ("{\"kind\":\"message\",\"id\":\"one\",\"session\":\"main\",\"text\":\"hello\",\"attachments\":[\"attachment.txt\"],\"workdir\":"
                                         + JsonSerializer.Serialize(root)
                                         + "}")
                                        timeout.Token

                                let! awaited4 = response
                                use receipt = JsonDocument.Parse(awaited4 |> ok)

                                Expect.equal
                                    (receipt.RootElement.GetProperty("kind").GetString())
                                    "accepted"
                                    "durable admission"

                                let admittedSession =
                                    receipt.RootElement.GetProperty("session").GetString()
                                    |> Option.ofObj
                                    |> Option.defaultWith (fun () -> failtest "Admission did not return a Session ID.")

                                let ui = ClientState.create root "main"

                                let bound, _ =
                                    (ClientTransition.update 120 40)
                                        (ClientEvent.Received(
                                            Notification.Session
                                                { session with
                                                    session = admittedSession
                                                    binding = { session.binding with workdir = root } }
                                        ))
                                        ui

                                let _, effects = act (ClientAction.SendMessage("two", "again")) bound

                                let message =
                                    effects
                                    |> List.pick (function
                                        | ClientEffect.Send request -> Some request
                                        | _ -> None)

                                match message with
                                | Request.Message value ->
                                    Expect.equal
                                        (Message.sessionId value)
                                        (Some admittedSession)
                                        "follow-up targets admitted Session"

                                    Expect.isNone (Message.workdir value) "follow-up omits creation-only directory"
                                | other -> failtestf "Expected a message, got %A" other

                                let second = exchange client 1024 (ClientProtocol.encode message) timeout.Token
                                let! awaited5 = second
                                use secondReceipt = JsonDocument.Parse(awaited5 |> ok)

                                Expect.equal
                                    (secondReceipt.RootElement.GetProperty("kind").GetString())
                                    "accepted"
                                    "second message omits creation-only workdir"

                                let history =
                                    exchange
                                        client
                                        1_048_576
                                        ("{\"kind\":\"history\",\"id\":\"wire-history\",\"view\":\"conversation\",\"session_id\":"
                                         + JsonSerializer.Serialize(admittedSession)
                                         + ",\"page_size\":32}")
                                        timeout.Token

                                let! awaited6 = history
                                use page = JsonDocument.Parse(awaited6 |> ok)
                                let entries = page.RootElement.GetProperty("items").GetProperty("entries")

                                Expect.isGreaterThan
                                    (entries.GetArrayLength())
                                    0
                                    "conversation wire response contains serialized records"

                                Expect.isTrue
                                    (entries.EnumerateArray()
                                     |> Seq.exists (fun entry ->
                                         ClientJson.text "kind" entry = "user"
                                         && (ClientJson.array "parts" entry
                                             |> List.exists (fun part ->
                                                 ClientJson.text "kind" part = "text"
                                                 && ClientJson.text "text" part = "hello"))))
                                    "conversation wire response preserves exact admitted text part"

                                do! client.Close().WaitAsync(timeout.Token)

                                let! awaited8 =
                                    (exchange
                                        otherClient
                                        1024
                                        "{\"kind\":\"sessions\",\"id\":\"still-connected\"}"
                                        timeout.Token)

                                let stillConnected = awaited8 |> ok |> ClientProtocol.decode 1_048_576 |> ok

                                match stillConnected with
                                | Notification.Sessions("still-connected", _) -> ()
                                | other -> failtestf "Remaining client lost the shared host: %A" other

                                do! otherClient.Close().WaitAsync(timeout.Token)
                                Expect.isFalse host.IsCompleted "last client exit keeps the shared host running"
                                let! observer = HttpClientConnection.Attach(directory, None, timeout.Token)
                                let observer = observer |> Result.defaultWith failtest

                                do!
                                    (Galatea.TestSupport.withAsyncCleanup
                                        (fun () ->
                                            task {
                                                let mutable idle = false

                                                while not idle do
                                                    let! awaited11 = observer.Read(timeout.Token)

                                                    match awaited11 with
                                                    | Some(Ok(Notification.Session snapshot)) when
                                                        snapshot.session = admittedSession
                                                        ->
                                                        idle <- snapshot.state = SessionRunState.Idle
                                                    | Some(Ok(Notification.Problem problem)) -> failtestf "%A" problem
                                                    | Some(Ok _) -> ()
                                                    | Some(Error detail) -> failtest detail
                                                    | None ->
                                                        failtest "Host disconnected before admitted work completed."

                                                return ()
                                            })
                                        (fun () -> task { return! observer.Close() }))

                                hostStop.Cancel()
                                let! awaited13 = host
                                Expect.equal awaited13 (Ok()) "explicit shutdown"

                                use store = Galatea.Agent.Store.Open(Path.Combine(directory, "agent"))

                                Expect.isFalse
                                    (Fixtures.hasSharedHost path)
                                    "stopped host removed discovery before releasing ownership"

                                let saved = store.Sessions() |> List.exactlyOne
                                let (Galatea.Agent.SessionId savedId) = saved.id
                                Expect.equal savedId admittedSession "admitted Session survives client exit"

                                match Galatea.Agent.Ownership.TryClaim(store, saved.root) with
                                | Some owned -> (owned :> IDisposable).Dispose()
                                | None -> failtest "stopped host did not release its Session"

                                File.Delete(Path.Combine(root, "attachment.txt"))

                                Expect.isTrue
                                    (Directory.EnumerateFiles(
                                        store.SessionDirectory saved.id,
                                        "*",
                                        SearchOption.AllDirectories
                                     )
                                     |> Seq.exists (fun file -> File.ReadAllText file = "original attachment"))
                                    "host captures bytes before acknowledging"

                                Expect.isTrue
                                    (store.Path saved.id
                                     |> List.exists (fun message ->
                                         match message.body with
                                         | Galatea.Agent.MessageBody.Assistant _ -> true
                                         | _ -> false))
                                    "the admitted message was answered"
                            finally
                                Directory.Delete(root, true)
                    }
                testCaseTask "shared HTTP clients refuse oversized input and remain usable"
                <| fun () ->
                    task {
                        let root =
                            Path.Combine(Path.GetTempPath(), "galatea-client-" + Guid.NewGuid().ToString("N"))

                        let directory = Path.Combine(root, "data")
                        Directory.CreateDirectory root |> ignore
                        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 15.)
                        use hostStop = new CancellationTokenSource()
                        let host = AgentBackend.start Composition.services directory ignore hostStop.Token
                        let ready = DateTime.UtcNow.AddSeconds 5.

                        while not (Fixtures.hasSharedHost directory) && DateTime.UtcNow < ready do
                            do! System.Threading.Tasks.Task.Delay(10)

                        do!
                            (Galatea.TestSupport.withAsyncCleanup
                                (fun () ->
                                    task {
                                        let! client = HttpClientConnection.Attach(directory, None, timeout.Token)
                                        let client = client |> Result.defaultWith failtest

                                        return!
                                            (Galatea.TestSupport.withAsyncCleanup
                                                (fun () ->
                                                    task {
                                                        let request =
                                                            Request.Message
                                                                { id = "oversized"
                                                                  target =
                                                                    MessageTarget.Selector(
                                                                        "main",
                                                                        Some root,
                                                                        None,
                                                                        None
                                                                    )
                                                                  text = String('中', 180000)
                                                                  attachments = []
                                                                  captures = []
                                                                  context_only = false
                                                                  capture = None }

                                                        let! awaited15 = client.Send(request, timeout.Token)

                                                        match awaited15 with
                                                        | Error problem ->
                                                            Expect.equal
                                                                problem.id
                                                                (Some "oversized")
                                                                "local refusal preserves request identity"
                                                        | Ok() -> failtest "oversized request reached the backend"

                                                        let! awaited16 =
                                                            exchange
                                                                client
                                                                1024
                                                                "{\"kind\":\"sessions\",\"id\":\"mine\"}"
                                                                timeout.Token

                                                        let response = awaited16 |> ok

                                                        match ClientProtocol.decode 1048576 response |> ok with
                                                        | Notification.Sessions("mine", _) -> return ()
                                                        | value ->
                                                            return
                                                                failtestf
                                                                    "Expected a correlated sessions response, got %A"
                                                                    value
                                                    })
                                                (fun () -> task { return! client.Close() }))
                                    })
                                (fun () ->
                                    task {
                                        hostStop.Cancel()
                                        let! awaited18 = host
                                        awaited18 |> ignore
                                        return Directory.Delete(root, true)
                                    }))
                    } ] ]
