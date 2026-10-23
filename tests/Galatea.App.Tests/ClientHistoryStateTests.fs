module Galatea.App.ClientHistoryStateTests

open Expecto
open System.Text.Json
open Galatea.Protocol
open Galatea.Tui

let private apply action state =
    ClientState.update (ClientEvent.Act action) state

let private seeded key session =
    let state = ClientState.create "/project" key
    let view = state.conversations[key]

    { state with
        conversations = state.conversations.Add(key, { view with session = Some session }) }

let private sentHistory effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(RecallRequest(id, body)) -> Some(id, ClientJson.text "around" body)
        | _ -> None)

let private answer id state =
    ClientState.update
        (ClientEvent.Received(
            Notification.Query(
                "recall",
                id,
                ClientJson.objectValue [ "entries", JsonSerializer.SerializeToElement([||]: obj array) ]
            )
        ))
        state

let private answerWithEntry id state =
    let entries =
        [| {| id = "stale-entry"
              kind = "assistant"
              label = "Agent"
              text = "old history"
              sequence = 1L
              state = "complete" |} |]

    ClientState.update
        (ClientEvent.Received(
            Notification.Query(
                "recall",
                id,
                ClientJson.objectValue [ "entries", JsonSerializer.SerializeToElement entries ]
            )
        ))
        state

let private receive notification state =
    ClientState.update (ClientEvent.Received notification) state |> fst

let private projectedIds state =
    let presented =
        ClientPresentation.reconcileInteraction ClientPreferences.defaults 100 40 state

    presented.interaction.readers["main"].Entries |> List.map _.id

let private historyPage entries continuation state =
    let cursor = state.conversations["main"].cursor
    let loading, effects = apply (ClientAction.LoadHistory(cursor, None)) state
    let request, _ = sentHistory effects

    let fields =
        [ "entries", JsonSerializer.SerializeToElement entries ]
        @ (continuation
           |> Option.map (fun value -> [ "cursor", ClientJson.value value ])
           |> Option.defaultValue [])

    receive (Notification.Query("recall", request, ClientJson.objectValue fields)) loading

let private attemptEntries turn attempt sequence reasoning answer =
    [| {| id = "stream:" + turn + ":" + attempt
          kind = "assistant"
          label = "Assistant"
          text = answer
          sequence = sequence
          state = "complete"
          availability = "exact" |}
       {| id = "stream:" + turn + ":" + attempt + ":reasoning"
          kind = "reasoning"
          label = "Reasoning"
          text = reasoning
          sequence = sequence
          state = "complete"
          availability = "exact" |} |]

let tests =
    testList
        "client history state"
        [ testList
              "unit"
              [ testCase "a jump during the initial page starts after that page completes"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, around = sentHistory effects
                    Expect.equal around "" "initial page has no around target"

                    let queued, effects = apply (ClientAction.LoadHistory(None, Some "record")) loading
                    Expect.isEmpty effects "the active page is serialized"
                    Expect.equal queued.conversations["main"].desiredHistoryTarget (Some "record") "jump is retained"

                    let following, effects = answer first queued
                    let second, around = sentHistory effects
                    Expect.equal around "record" "jump runs after the first page"
                    Expect.equal following.conversations["main"].reveal (Some "record") "target awaits reveal"

                    Expect.equal
                        following.conversations["main"].historyRequest
                        (Some(second, Some "record"))
                        "jump is active"

                testCase "latest jump wins and an already active target cancels an older queued jump"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, Some "alpha")) initial
                    let first, _ = sentHistory effects
                    let queued, _ = apply (ClientAction.LoadHistory(None, Some "beta")) loading
                    let latest, _ = apply (ClientAction.LoadHistory(None, Some "gamma")) queued
                    let following, effects = answer first latest
                    let second, around = sentHistory effects
                    Expect.equal around "gamma" "only the latest jump runs"
                    let _, effects = answer second following
                    Expect.isEmpty effects "completed jump does not retry"

                    let loading, effects = apply (ClientAction.LoadHistory(None, Some "alpha")) initial
                    let first, _ = sentHistory effects
                    let queued, _ = apply (ClientAction.LoadHistory(None, Some "beta")) loading
                    let restored, _ = apply (ClientAction.LoadHistory(None, Some "alpha")) queued
                    let completed, effects = answer first restored
                    Expect.isEmpty effects "returning to active target cancels the queued jump"
                    Expect.equal completed.conversations["main"].reveal (Some "alpha") "active target remains"

                testCase "failure drains the queued jump and a failed jump does not retry"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, _ = sentHistory effects
                    let queued, _ = apply (ClientAction.LoadHistory(None, Some "record")) loading

                    let following, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some first
                                      session = None
                                      text = "page failed" }
                            ))
                            queued

                    let second, around = sentHistory effects
                    Expect.equal around "record" "queued jump runs despite page failure"

                    let failed, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some second
                                      session = None
                                      text = "jump failed" }
                            ))
                            following

                    Expect.isEmpty effects "failed jump is not retried"
                    Expect.isNone failed.conversations["main"].historyRequest "failure releases the request"
                    Expect.isNone failed.conversations["main"].reveal "failed target is cleared"

                testCase "clearing a queued reveal cancels its pending jump"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, _ = sentHistory effects
                    let queued, _ = apply (ClientAction.LoadHistory(None, Some "record")) loading
                    let cleared, _ = apply (ClientAction.ClearReveal "record") queued
                    let completed, effects = answer first cleared
                    Expect.isEmpty effects "cleared jump is not sent"
                    Expect.isNone completed.conversations["main"].desiredHistoryTarget "intent is removed"

                testCase "switching Sessions keeps each request and jump with its source conversation"
                <| fun _ ->
                    let initial = seeded "first" "session-first"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, _ = sentHistory effects
                    let queued, _ = apply (ClientAction.LoadHistory(None, Some "record-first")) loading
                    let switched, effects = apply (ClientAction.SelectSession "session-second") queued
                    let second, around = sentHistory effects
                    Expect.equal around "" "second Session starts its own page"

                    let afterFirst, effects = answer first switched
                    let jump, around = sentHistory effects
                    Expect.equal around "record-first" "first Session's jump survives navigation"
                    Expect.equal afterFirst.selected "session-second" "selection remains on the second Session"

                    Expect.isNone
                        afterFirst.conversations["session-second"].reveal
                        "second Session has no foreign reveal"

                    let afterSecond, effects = answer second afterFirst
                    Expect.isEmpty effects "second Session has no queued jump"
                    Expect.isNone afterSecond.conversations["session-second"].historyRequest "second page completes"
                    let _, effects = answer jump afterSecond
                    Expect.isEmpty effects "first Session's jump completes once"

                testCase "disconnect and reused conversation key ignore stale responses"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, _ = sentHistory effects
                    let queued, _ = apply (ClientAction.LoadHistory(None, Some "record")) loading
                    let disconnected, _ = ClientState.update (ClientEvent.Disconnected "lost") queued
                    Expect.isNone disconnected.conversations["main"].historyRequest "disconnect clears active request"
                    Expect.isNone disconnected.conversations["main"].desiredHistoryTarget "disconnect clears jump"
                    let afterLate, effects = answer first disconnected
                    Expect.isEmpty effects "stale reply is ignored"

                    let _, effects = ClientState.update ClientEvent.Reconnected afterLate
                    let _, around = sentHistory effects
                    Expect.equal around "" "reconnect refreshes without replaying the old jump"

                    let replaced, _ = apply (ClientAction.NewSession "main") queued
                    let afterLate, effects = answerWithEntry first replaced
                    Expect.isEmpty effects "reply for replaced conversation has no new effects"

                    Expect.isEmpty
                        afterLate.conversations["main"].items
                        "old history is not inserted into new conversation"

                testCase "live stream order survives reply and retained history in either arrival order"
                <| fun _ ->
                    let answerId = "stream:turn:attempt"
                    let reasonId = answerId + ":reasoning"

                    for firstReasoning in [ true; false ] do
                        let first =
                            Notification.Delta(
                                "session",
                                "turn",
                                "attempt",
                                firstReasoning,
                                if firstReasoning then "thinking" else "answer"
                            )

                        let second =
                            Notification.Delta(
                                "session",
                                "turn",
                                "attempt",
                                not firstReasoning,
                                if firstReasoning then "answer" else "thinking"
                            )

                        let expected =
                            if firstReasoning then
                                [ reasonId; answerId ]
                            else
                                [ answerId; reasonId ]

                        let firstSeen = seeded "main" "session" |> receive first
                        let streamed = firstSeen |> receive second
                        Expect.equal (projectedIds streamed) expected "first appearance fixes live order"

                        let replied =
                            streamed
                            |> receive (
                                Notification.Reply("session", "reply", 30L, "preview", Some "turn", Some "attempt")
                            )

                        Expect.equal (projectedIds replied) expected "reply confirms text in its original place"

                        let retained =
                            replied
                            |> historyPage
                                (attemptEntries "turn" "attempt" 10L "confirmed thinking" "exact retained answer")
                                None

                        Expect.equal (projectedIds retained) expected "history confirms both original stream places"

                        let answer = retained.conversations["main"].items[answerId]
                        let reason = retained.conversations["main"].items[reasonId]

                        Expect.equal
                            answer.text
                            "exact retained answer"
                            "model Attempt text replaces the later reply preview"

                        Expect.equal answer.availability (Some "exact") "the answer is confirmed as exact"
                        Expect.equal reason.text "confirmed thinking" "reasoning is confirmed from the model Attempt"

                testCase "compact history preserves an exact reply read while upgrading its position"
                <| fun _ ->
                    let answerId = "stream:turn:attempt"
                    let exactText = "The complete answer retained by the model Attempt."

                    let streamed =
                        seeded "main" "session"
                        |> receive (Notification.Delta("session", "turn", "attempt", true, "checking"))
                        |> receive (Notification.Delta("session", "turn", "attempt", false, "A longer live answer"))

                    let replied, effects =
                        ClientState.update
                            (ClientEvent.Received(
                                Notification.Reply("session", "reply", 30L, "preview", Some "turn", Some "attempt")
                            ))
                            streamed

                    let readId, readBody =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(RecallRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.text "view" readBody) "record_text" "short reply preview starts exact read"
                    let byteCount = int64 (System.Text.Encoding.UTF8.GetByteCount exactText)

                    let exactResponse =
                        JsonSerializer.SerializeToElement
                            {| entry = answerId
                               field = "text"
                               range_start = 0L
                               range_end = byteCount
                               total_bytes = byteCount
                               complete = true
                               text = exactText |}

                    let exact = receive (Notification.Query("recall", readId, exactResponse)) replied

                    Expect.equal
                        exact.conversations["main"].items[answerId].fullText["text"]
                        exactText
                        "source read is exact"

                    let compact =
                        [| {| id = answerId
                              kind = "assistant"
                              label = "Assistant"
                              text = "short history preview"
                              sequence = 10L
                              state = "complete"
                              availability = "chunked" |} |]

                    let confirmed = historyPage compact None exact
                    let item = confirmed.conversations["main"].items[answerId]

                    Expect.equal item.recordPosition (Some 10L) "history supplies the model Attempt position"
                    Expect.equal item.text exactText "compact preview does not replace exact text"
                    Expect.equal item.fullText["text"] exactText "exact source remains available"
                    Expect.equal item.availability (Some "exact") "history does not downgrade availability"

                    Expect.equal
                        (projectedIds confirmed)
                        [ answerId + ":reasoning"; answerId ]
                        "history confirmation keeps the live display slots"

                testCase "late reply and deltas do not replace retained answer or reasoning"
                <| fun _ ->
                    let answerId = "stream:turn:attempt"
                    let reasonId = answerId + ":reasoning"

                    let retained =
                        seeded "main" "session"
                        |> historyPage (attemptEntries "turn" "attempt" 10L "retained reasoning" "retained answer") None

                    let late =
                        retained
                        |> receive (
                            Notification.Reply("session", "reply", 30L, "reply preview", Some "turn", Some "attempt")
                        )
                        |> receive (Notification.Delta("session", "turn", "attempt", false, "late answer"))
                        |> receive (Notification.Delta("session", "turn", "attempt", true, "late reasoning"))

                    Expect.equal (projectedIds late) [ reasonId; answerId ] "late events add no duplicate rows"

                    Expect.equal
                        late.conversations["main"].items[answerId].text
                        "retained answer"
                        "history owns the answer"

                    Expect.equal
                        late.conversations["main"].items[reasonId].text
                        "retained reasoning"
                        "history owns the reasoning"

                    Expect.equal
                        late.conversations["main"].items[answerId].recordPosition
                        (Some 10L)
                        "the reply's delivery position does not replace the Attempt position"

                testCase "older history cannot downgrade a complete retained item"
                <| fun _ ->
                    let answerId = "stream:turn:attempt"

                    let retained =
                        seeded "main" "session"
                        |> historyPage (attemptEntries "turn" "attempt" 10L "reason" "exact answer") (Some "older")

                    let oldPage =
                        [| {| id = answerId
                              kind = "assistant"
                              label = "Assistant"
                              text = "stale preview"
                              sequence = 5L
                              state = "complete"
                              availability = "chunked" |} |]

                    let afterOldPage = historyPage oldPage None retained
                    let item = afterOldPage.conversations["main"].items[answerId]
                    Expect.equal item.text "exact answer" "older page cannot replace exact text"
                    Expect.equal item.availability (Some "exact") "older page cannot downgrade availability"
                    Expect.equal item.recordPosition (Some 10L) "older page cannot move the record position"

                testCase "equal-position compact history cannot downgrade exact retained text"
                <| fun _ ->
                    let answerId = "stream:turn:attempt"

                    let retained =
                        seeded "main" "session"
                        |> historyPage (attemptEntries "turn" "attempt" 10L "reason" "complete answer") (Some "older")

                    let compact =
                        [| {| id = answerId
                              kind = "assistant"
                              label = "Assistant"
                              text = "short preview"
                              sequence = 10L
                              state = "complete"
                              availability = "chunked" |} |]

                    let repeated = historyPage compact None retained
                    let item = repeated.conversations["main"].items[answerId]
                    Expect.equal item.text "complete answer" "equal-position preview cannot replace exact text"
                    Expect.equal item.availability (Some "exact") "equal-position preview cannot downgrade availability"
                    Expect.equal item.recordPosition (Some 10L) "record position remains stable"

                testCase "reading tool arguments does not mask newer exact history text"
                <| fun _ ->
                    let preview =
                        [| {| id = "call:open"
                              kind = "tool"
                              label = "open"
                              text = "output preview"
                              arguments = "arguments preview"
                              record = "attempt-record"
                              sequence = 20L
                              state = "returned"
                              availability = "chunked" |} |]

                    let initial = seeded "main" "session" |> historyPage preview (Some "older")

                    let reading, effects =
                        apply (ClientAction.LoadRecordText("call:open", "arguments")) initial

                    let request, body =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(RecallRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.text "field" body) "arguments" "the read targets tool arguments"
                    let exactArguments = "{\"path\":\"readme.md\"}"
                    let byteCount = int64 (System.Text.Encoding.UTF8.GetByteCount exactArguments)

                    let completedRead =
                        receive
                            (Notification.Query(
                                "recall",
                                request,
                                JsonSerializer.SerializeToElement
                                    {| entry = "call:open"
                                       field = "arguments"
                                       range_start = 0L
                                       range_end = byteCount
                                       total_bytes = byteCount
                                       complete = true
                                       text = exactArguments |}
                            ))
                            reading

                    let exactHistory =
                        [| {| id = "call:open"
                              kind = "tool"
                              label = "open"
                              text = "Complete output"
                              arguments = "arguments preview"
                              record = "attempt-record"
                              sequence = 20L
                              state = "returned"
                              availability = "exact" |} |]

                    let merged = historyPage exactHistory None completedRead
                    let item = merged.conversations["main"].items["call:open"]
                    Expect.equal item.text "Complete output" "exact history text replaces the preview"
                    Expect.equal item.availability (Some "exact") "the source is now exact"
                    Expect.equal item.arguments (Some exactArguments) "the exact argument read survives"
                    Expect.equal item.fullText["arguments"] exactArguments "argument bytes remain available"

                testCase "new tool Attempt replaces its Call row and stale duplicate cannot reverse it"
                <| fun _ ->
                    let call =
                        [| {| id = "call:open"
                              kind = "tool"
                              label = "open"
                              text = "Waiting for output"
                              sequence = 10L
                              record = "call-record"
                              state = "running"
                              availability = "exact" |} |]

                    let initial = seeded "main" "session" |> historyPage call (Some "older")

                    let completedAndStale =
                        [| {| id = "call:open"
                              kind = "tool"
                              label = "open"
                              text = "File contents"
                              sequence = 20L
                              record = "attempt-record"
                              state = "returned"
                              availability = "exact" |}
                           {| id = "call:open"
                              kind = "tool"
                              label = "open"
                              text = "Waiting for output"
                              sequence = 10L
                              record = "call-record"
                              state = "running"
                              availability = "exact" |} |]

                    let merged = historyPage completedAndStale None initial
                    let item = merged.conversations["main"].items["call:open"]
                    Expect.equal (projectedIds merged) [ "call:open" ] "the Call and Attempt share one row"
                    Expect.equal item.text "File contents" "newer Attempt result is visible"
                    Expect.equal item.state "returned" "stale Call cannot restore the running state"
                    Expect.equal item.record (Some "attempt-record") "the row retains the Attempt source identity"
                    Expect.equal item.recordPosition (Some 20L) "newer Attempt position wins"

                testCase "accepted input keeps its pending display slot"
                <| fun _ ->
                    let old =
                        [| {| id = "input:old"
                              kind = "user"
                              label = "You"
                              text = "earlier"
                              sequence = 10L
                              state = "complete"
                              availability = "exact" |} |]

                    let initial =
                        seeded "main" "session"
                        |> historyPage old None
                        |> fun state -> { state with connected = true }

                    let pending, _ = apply (ClientAction.SendMessage("request", "new message")) initial

                    let withLater =
                        receive (Notification.Reply("session", "later", 30L, "later reply", None, None)) pending

                    Expect.equal
                        (projectedIds withLater)
                        [ "input:old"; "pending:request"; "call:later" ]
                        "a later reply follows the pending input"

                    let accepted =
                        receive (Notification.Accepted("request", "session", "new", 20L)) withLater

                    Expect.equal
                        (projectedIds accepted)
                        [ "input:old"; "input:new"; "call:later" ]
                        "admission replaces the pending identity in its original slot"

                    Expect.equal
                        accepted.conversations["main"].items["input:new"].text
                        "new message"
                        "input text survives"

                testCase "late admission preserves a retained input already loaded from history"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let pending, _ = apply (ClientAction.SendMessage("request", "local draft")) initial

                    let retained =
                        [| {| id = "input:new"
                              kind = "user"
                              label = "You"
                              text = "retained input"
                              record = "input-record"
                              sequence = 20L
                              state = "complete"
                              availability = "exact" |} |]

                    let loaded = historyPage retained None pending

                    let accepted =
                        receive (Notification.Accepted("request", "session", "new", 20L)) loaded

                    let item = accepted.conversations["main"].items["input:new"]
                    Expect.equal (projectedIds accepted) [ "input:new" ] "late admission leaves one input row"
                    Expect.equal item.text "retained input" "retained text remains authoritative"
                    Expect.equal item.record (Some "input-record") "retained source identity remains attached"
                    Expect.equal item.availability (Some "exact") "late admission does not downgrade availability"
                    Expect.equal item.recordPosition (Some 20L) "late admission does not remove the record position"

                testCase "one history page merges unsorted entries without moving live rows"
                <| fun _ ->
                    let firstLive = "stream:newer:b"
                    let secondLive = "stream:older:a"

                    let live =
                        seeded "main" "session"
                        |> receive (Notification.Delta("session", "newer", "b", false, "first shown"))
                        |> receive (Notification.Delta("session", "older", "a", false, "second shown"))

                    let entries =
                        [| {| id = firstLive
                              kind = "assistant"
                              label = "Assistant"
                              text = "first retained"
                              sequence = 30L
                              state = "complete"
                              availability = "exact" |}
                           {| id = "input:middle"
                              kind = "user"
                              label = "You"
                              text = "middle"
                              sequence = 20L
                              state = "complete"
                              availability = "exact" |}
                           {| id = "input:old"
                              kind = "user"
                              label = "You"
                              text = "old"
                              sequence = 5L
                              state = "complete"
                              availability = "exact" |}
                           {| id = secondLive
                              kind = "assistant"
                              label = "Assistant"
                              text = "second retained"
                              sequence = 10L
                              state = "complete"
                              availability = "exact" |}
                           {| id = "input:old"
                              kind = "user"
                              label = "You"
                              text = "stale duplicate"
                              sequence = 3L
                              state = "complete"
                              availability = "chunked" |} |]

                    let merged = historyPage entries None live

                    Expect.equal
                        (projectedIds merged)
                        [ "input:old"; "input:middle"; firstLive; secondLive ]
                        "new history enters by record position while live first-appearance order remains"

                    Expect.equal merged.conversations["main"].items["input:old"].text "old" "stale duplicate is ignored"
                    Expect.equal (projectedIds merged |> List.distinct |> List.length) 4 "duplicate IDs show once"

                testCase "a later Attempt keeps its reasoning after the previous answer and tool"
                <| fun _ ->
                    let oldReason = "stream:first:a:reasoning"
                    let oldAnswer = "stream:first:a"
                    let tool = "call:open"
                    let newReason = "stream:second:b:reasoning"
                    let newAnswer = "stream:second:b"

                    let streamed =
                        seeded "main" "session"
                        |> receive (Notification.Delta("session", "first", "a", true, "read the file"))
                        |> receive (Notification.Delta("session", "first", "a", false, "Opening it."))
                        |> receive (
                            Notification.Reply("session", "reply-first", 20L, "Opening it.", Some "first", Some "a")
                        )

                    let entries =
                        Array.append
                            [| {| id = tool
                                  kind = "tool"
                                  label = "open"
                                  text = "file contents"
                                  sequence = 12L
                                  state = "returned"
                                  availability = "exact" |} |]
                            (attemptEntries "first" "a" 10L "read the file" "Opening it.")

                    let oldComplete = historyPage entries None streamed

                    let next =
                        oldComplete
                        |> receive (Notification.Delta("session", "second", "b", true, "now answer"))
                        |> receive (Notification.Delta("session", "second", "b", false, "Final answer."))

                    Expect.equal
                        (projectedIds next)
                        [ oldReason; oldAnswer; tool; newReason; newAnswer ]
                        "the new Attempt follows the completed tool round"

                testCase "initial history and older pages put reasoning before the same Attempt answer"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let newest = attemptEntries "newer" "b" 20L "new reason" "new answer"
                    let firstPage = historyPage newest (Some "older-page") initial

                    Expect.equal
                        (projectedIds firstPage)
                        [ "stream:newer:b:reasoning"; "stream:newer:b" ]
                        "initial history has a canonical order for equal record positions"

                    let older = attemptEntries "older" "a" 10L "old reason" "old answer"
                    let withOlder = historyPage older None firstPage

                    Expect.equal
                        (projectedIds withOlder)
                        [ "stream:older:a:reasoning"
                          "stream:older:a"
                          "stream:newer:b:reasoning"
                          "stream:newer:b" ]
                        "an older page prepends the complete Attempt in canonical order" ] ]
