module Galatea.App.HostInteractionTests

open System
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open Expecto
open Galatea.App.Fixtures
open Galatea.Core
open Galatea.Protocol
open Galatea.Runtime

let private cursorOf (page: JsonElement) =
    match page.TryGetProperty "cursor" with
    | true, value -> value.GetString() |> Option.ofObj
    | _ -> None

let private parseLines (text: string) =
    text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map parseJson

let private kind (value: JsonElement) = value.GetProperty("kind").GetString()

let private run (directory: string) (text: string) =
    task {
        let selector = Guid.NewGuid().ToString("N")
        let workdir = Path.GetDirectoryName directory |> Option.ofObj |> Option.get

        let encoded =
            text.Split('\n')
            |> Array.map (fun line ->
                if line = "" then
                    line
                elif line.TrimStart().StartsWith("{", StringComparison.Ordinal) then
                    match Protocol.decode 1_048_576 line with
                    | Ok(Request.Message message) ->
                        Request.Message
                            { message with
                                target =
                                    match message.target with
                                    | MessageTarget.Selector(sel, None, model, effort) ->
                                        MessageTarget.Selector(sel, Some workdir, model, effort)
                                    | target -> target }
                        |> ClientProtocol.encode
                    | Ok request -> ClientProtocol.encode request
                    | Error _ -> line
                else
                    Request.Message
                        { id = Guid.NewGuid().ToString("N")
                          target = MessageTarget.Selector(selector, Some workdir, None, None)
                          text = line
                          attachments = []
                          captures = []
                          context_only = false
                          capture = None }
                    |> ClientProtocol.encode)
            |> String.concat "\n"

        use input = new MemoryStream(Encoding.UTF8.GetBytes encoded)
        use output = new StringWriter()
        let! result = BackendFixture.run directory input output CancellationToken.None
        ok result
        return parseLines (output.ToString())
    }

let private hostE2e name action =
    testCaseTask name (fun () -> withDirectory "galatea-host-" action)

let tests =
    testList
        "host interaction"
        [ testList
              "unit"
              [ testCase "Session publication includes estimate changes and suppresses unchanged projections" (fun () ->
                    let id = SessionId.derive [ "publication" ] |> ok

                    let initial: SessionSnapshot =
                        { session = SessionId.toText id
                          selector = "main"
                          title = None
                          preview = ""
                          parent = None
                          state = SessionRunState.Idle
                          goal = None
                          binding =
                            { model = "stub"
                              reasoning_effort = None
                              workdir = "/project"
                              tools = [] }
                          question = None
                          budget_owner = SessionId.toText id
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
                              window_tokens = 1000L } }

                    let mutable current = initial
                    let published = ResizeArray<SessionSnapshot>()

                    let publish =
                        AgentHost.sessionPublisher (obj ()) (fun _ -> Some current) published.Add

                    publish id
                    current <- { current with revision = 2L }
                    publish id
                    Expect.equal published.Count 1 "a new observation alone is not broadcast again"

                    current <-
                        { current with
                            context =
                                { current.context with
                                    estimated_tokens = Some 42L } }

                    publish id
                    publish id
                    Expect.equal published.Count 2 "a prepared estimate alone publishes once"

                    Expect.equal
                        published[1].context.estimated_tokens
                        (Some 42L)
                        "the wire projection contains the new estimate"

                    current <-
                        { current with
                            context =
                                { current.context with
                                    estimated_tokens = None } }

                    publish id
                    Expect.equal published.Count 3 "invalidated estimates are explicitly withdrawn"
                    current <- { current with title = Some "Renamed" }
                    publish id
                    Expect.equal published[3].title (Some "Renamed") "metadata changes still publish"
                    publish id
                    Expect.equal published.Count 4 "unchanged metadata is suppressed") ]
          testList
              "integration"
              [ testCase "conversation pages fit the wire limit and preserve the snapshot" (fun () ->
                    withDirectorySync "galatea-history-page-" (fun directory ->
                        let pageLimits = { limits with maxParts = 32 }
                        use store = Store.openDirectory directory |> ok

                        let admit id value =
                            store.AdmitMessage(
                                pageLimits,
                                { requestId = id
                                  selector = "main"
                                  requestedWorkdir = None
                                  binding =
                                    { model = "fixture"
                                      dialect = "test"
                                      reasoningEffort = None
                                      workingDirectory = directory
                                      tools = Set.empty }
                                  content = Content.text pageLimits value |> ok }
                            )
                            |> ok

                        let receipts = [ for i in 1..32 -> admit (string i) (String('\\', 32000)) ]
                        let mutable cursor: string option = None
                        let mutable reading = true
                        let mutable pages = 0
                        let ids = ResizeArray<string>()
                        let mutable snapshot = None

                        while reading do
                            Expect.isLessThan pages 32 "each page advances"

                            let request: HistoryRead =
                                { session = SessionId.toText receipts.Head.session
                                  view =
                                    HistoryReadView.Conversation
                                        { query = None
                                          around = None
                                          record = None
                                          cursor = cursor
                                          after = None
                                          through = None
                                          pageSize = 32 } }

                            let reply = ClientHistory.read store (ToolAdapter.summarizer []) request |> ok
                            let wire = Protocol.encode (Notification.History("history-page", reply))
                            let page = HistoryReply.encode reply |> HostJson.serializeToElement

                            Expect.isLessThanOrEqual
                                (Utf8.byteCount wire)
                                ClientLimits.maxObjectUtf8Bytes
                                "encoded notification fits"

                            let entries = page.GetProperty("entries").EnumerateArray() |> Seq.toList
                            Expect.isNonEmpty entries "byte limiting never skips a matching record"
                            let currentSnapshot = page.GetProperty("snapshot").GetInt64()

                            if pages = 0 then
                                Expect.isLessThan entries.Length 32 "escaping forces a smaller page"
                                snapshot <- Some currentSnapshot
                                admit "later" "outside the snapshot" |> ignore
                            else
                                Expect.equal (Some currentSnapshot) snapshot "pagination keeps the initial snapshot"

                            for entry in entries do
                                ids.Add(entry.GetProperty("id").GetString() |> Option.ofObj |> Option.get)

                            cursor <- cursorOf page
                            reading <- cursor.IsSome
                            pages <- pages + 1

                        Expect.equal
                            (Seq.toList ids)
                            (receipts |> List.rev |> List.map (fun r -> "input:" + EntryId.toText r.entry))
                            "pages return each original record once")) ]
          testList
              "e2e"
              [ hostE2e "host fixture drains concurrent replies before closing the store" (fun directory ->
                    task {
                        let messages =
                            [ 1..32 ]
                            |> List.map (fun i ->
                                json
                                    {| kind = "message"
                                       id = string i
                                       session = string i
                                       text = $"Reply {i}" |})
                            |> String.concat "\n"

                        let! notifications = run directory (messages + "\n")
                        let replies = notifications |> Array.filter (fun item -> kind item = "reply")

                        Expect.equal
                            replies.Length
                            32
                            "every accepted conversation reaches its reply before the fixture exits"

                        Expect.equal
                            (replies
                             |> Array.map (fun item -> item.GetProperty("session").GetString())
                             |> Array.distinct
                             |> Array.length)
                            32
                            "all conversations are represented"
                    })
                hostE2e
                    "goal controls produce durable structured outcomes and reject ambiguous clearing"
                    (fun directory ->
                        task {
                            let message =
                                """{"kind":"message","id":"start","session":"main","text":"Goal."}""" + "\n"

                            let session = SessionId.ofSelector "main" |> ok |> SessionId.toText

                            let goal =
                                json
                                    {| kind = "control"
                                       id = "goal"
                                       session = session
                                       control = "goal"
                                       expected_revision = 0L
                                       objective = "Finish the task" |}
                                + "\n"

                            let cancel =
                                json
                                    {| kind = "control"
                                       id = "cancel"
                                       session = session
                                       control = "cancel" |}
                                + "\n"

                            let! first = run directory (message + goal + cancel)

                            let outcomes notifications =
                                notifications
                                |> Array.choose (fun item ->
                                    if kind item = "session" then
                                        match item.TryGetProperty "goal" with
                                        | true, g when
                                            g.ValueKind = JsonValueKind.Object
                                            && g.GetProperty("state").GetString() = "cancelled"
                                            ->
                                            Some g
                                        | _ -> None
                                    else
                                        None)

                            let ended = outcomes first
                            Expect.isNonEmpty ended "Session snapshots publish the committed cancellation"
                            let outcome = Array.last ended

                            Expect.equal
                                (outcome.GetProperty("objective").GetString())
                                "Finish the task"
                                "structured authorized objective"

                            Expect.equal
                                (outcome.GetProperty("revision").GetInt64())
                                2L
                                "cancellation advances the goal revision"

                            let! repeated = run directory goal
                            let restored = outcomes repeated
                            Expect.isNonEmpty restored "reconnection restores the terminal goal from its Session"

                            Expect.equal
                                ((Array.last restored).GetRawText())
                                (outcome.GetRawText())
                                "redelivery does not change the recorded outcome"

                            let! conflict = run directory (goal.Replace("\"id\":\"goal\"", "\"id\":\"stale-goal\""))

                            Expect.isTrue
                                (conflict
                                 |> Array.exists (fun item ->
                                     kind item = "problem" && item.GetProperty("id").GetString() = "stale-goal"))
                                "an unseen revision is refused through the client protocol"

                            let invalid =
                                json
                                    {| kind = "control"
                                       id = "bad"
                                       session = session
                                       control = "goal"
                                       expected_revision = 0L
                                       clear = true
                                       objective = "Cannot coexist" |}
                                + "\n"

                            let! rejected = run directory invalid

                            Expect.isTrue
                                (rejected
                                 |> Array.exists (fun item ->
                                     kind item = "problem" && item.GetProperty("id").GetString() = "bad"))
                                "ambiguous goal control is rejected"

                            let! queried = run directory ("""{"kind":"sessions","id":"snapshot"}""" + "\n")
                            let query = queried |> Array.find (fun item -> kind item = "sessions")

                            Expect.equal
                                ((query.GetProperty("items").GetProperty("entries").EnumerateArray() |> Seq.head)
                                    .GetProperty("goal")
                                    .GetProperty("state")
                                    .GetString())
                                "cancelled"
                                "reconnection query includes recorded goal"
                        })
                hostE2e "reconnect snapshots expose execution state and queries do not schedule work" (fun directory ->
                    task {
                        let! first =
                            run
                                directory
                                ("""{"kind":"message","id":"start","session":"main","text":"hello"}""" + "\n")

                        let settled =
                            first |> Array.filter (fun item -> kind item = "session") |> Array.last

                        Expect.equal
                            (settled.GetProperty("state").GetString())
                            "idle"
                            "live snapshot reaches idle after reply delivery"

                        Expect.equal (settled.GetProperty("running_calls").GetInt32()) 0 "no running Calls remain"

                        Expect.equal
                            (settled.GetProperty("binding").GetProperty("model").GetString())
                            "stub"
                            "binding is visible"

                        Expect.isTrue
                            (settled.GetProperty("context").GetProperty("estimated_tokens").GetInt64() > 0L)
                            "the latest prepared request estimate remains available while idle"

                        let! _ =
                            run
                                directory
                                ("""{"kind":"control","id":"budget","session":"main","control":"budget","tokens":1000}"""
                                 + "\n")

                        let records () =
                            use store = Store.openDirectory (Path.Combine(directory, "store")) |> ok
                            let session = store.Sessions() |> ok |> List.exactlyOne

                            (store.Calls() |> ok).Length,
                            (store.Observations() |> ok).Length,
                            store.PendingInputs session.id |> ok |> List.map _.id

                        let before = records ()
                        let mainId = SessionId.ofSelector "main" |> ok |> SessionId.toText

                        let! replies =
                            run
                                directory
                                ([ """{"kind":"sessions","id":"list"}"""
                                   json
                                       {| kind = "history"
                                          id = "history"
                                          view = "conversation"
                                          session_id = mainId
                                          page_size = 2 |}
                                   json
                                       {| kind = "settings"
                                          id = "catalog"
                                          operation = "capabilities"
                                          session_id = mainId
                                          page_size = 100 |} ]
                                 |> String.concat "\n"
                                 |> fun s -> s + "\n")

                        let findKind target =
                            replies |> Array.find (fun item -> kind item = target)

                        let snapshot = findKind "session"

                        Expect.equal
                            (snapshot.GetProperty("balance").GetInt64())
                            1000L
                            "reconnect includes remaining budget"

                        Expect.equal (snapshot.GetProperty("blocked_calls").GetArrayLength()) 0 "blockers are explicit"

                        Expect.equal
                            ((findKind "sessions").GetProperty("id").GetString())
                            "list"
                            "query correlation survives reconnect"

                        Expect.equal
                            ((findKind "history").GetProperty("id").GetString())
                            "history"
                            "history query is correlated"

                        let tools =
                            (findKind "settings").GetProperty("items").GetProperty("entries").EnumerateArray()
                            |> Seq.map (fun item -> item.GetProperty("name").GetString())
                            |> Set.ofSeq

                        Expect.isTrue (tools.Contains "open") "ordinary content access remains registered"

                        Expect.isFalse
                            (tools.Contains "status")
                            "model state inspection uses Runtime notices instead of a status tool"

                        Expect.isFalse (tools.Contains "recall") "the host does not register a recall tool"
                        Expect.equal (records ()) before "queries do not write Inputs, Calls, or Observations"

                        Expect.isFalse
                            (replies |> Array.exists (fun item -> kind item = "reply" || kind item = "delta"))
                            "queries never invoke the model"
                    })
                hostE2e "host fixture redelivery returns one durable receipt and one reply" (fun directory ->
                    task {
                        let message =
                            "{\"kind\":\"message\",\"id\":\"request\",\"session\":\"main\",\"text\":\"你好\"}\n"

                        let! first = run directory (message + message)
                        let accepted = first |> Array.filter (fun value -> kind value = "accepted")
                        Expect.equal accepted.Length 2 "both deliveries have receipts"

                        Expect.equal
                            (accepted[0].GetRawText())
                            (accepted[1].GetRawText())
                            "redelivery returns original identity and position"

                        let replies = first |> Array.filter (fun value -> kind value = "reply")
                        Expect.equal replies.Length 1 "duplicate input does not execute again"

                        Expect.equal
                            (replies[0].GetProperty("text").GetString())
                            "你好"
                            "Unicode reply survives persistence and framing"

                        let! reopened = run directory message

                        Expect.isFalse
                            (reopened |> Array.exists (fun value -> kind value = "reply"))
                            "reopening does not redeliver replies"

                        let! conflict = run directory (message.Replace("你好", "changed"))

                        Expect.isTrue
                            (conflict |> Array.exists (fun value -> kind value = "problem"))
                            "conflicting request is refused"
                    }) ] ]
