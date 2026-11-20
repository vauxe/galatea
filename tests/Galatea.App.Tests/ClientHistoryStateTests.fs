module Galatea.App.ClientHistoryStateTests

open Expecto
open System.Text.Json
open Galatea.Protocol
open Galatea.Tui

let private apply action state =
    (ClientTransition.update 120 40) (ClientEvent.Act action) state

let private seeded key session =
    let state = ClientState.create "/project" key
    let view = state.conversations[key]

    { state with
        conversations = state.conversations.Add(key, { view with session = Some session }) }

let private sentHistory effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, ClientJson.text "around" body)
        | _ -> None)

let private answer id state =
    (ClientTransition.update 120 40)
        (ClientEvent.Received(
            HistoryResponseFixtures.notification (
                id,
                JsonFixture.objectValue [ "entries", HostJson.serializeToElement ([||]: obj array) ]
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

    (ClientTransition.update 120 40)
        (ClientEvent.Received(
            HistoryResponseFixtures.notification (
                id,
                JsonFixture.objectValue [ "entries", HostJson.serializeToElement entries ]
            )
        ))
        state

let private receive notification state =
    (ClientTransition.update 120 40) (ClientEvent.Received notification) state
    |> fst

let private projectedIds state =
    let presented = ClientPresentationFixture.initialize 100 40 state

    presented.interaction.readers[(ReaderKey.Conversation "main")].Entries
    |> List.map _.id

let private historyPage entries continuation state =
    let cursor = state.conversations["main"].cursor
    let loading, effects = apply (ClientAction.LoadHistory(cursor, None)) state
    let request, _ = sentHistory effects

    let fields =
        [ "entries", HostJson.serializeToElement entries ]
        @ (continuation
           |> Option.map (fun value -> [ "cursor", JsonFixture.value value ])
           |> Option.defaultValue [])

    receive (HistoryResponseFixtures.notification (request, JsonFixture.objectValue fields)) loading

let private observationEntries turn _observation sequence reasoning answer =
    [| {| id = "stream:" + turn
          kind = "assistant"
          label = "Assistant"
          text = answer
          sequence = sequence
          state = "complete"
          availability = "exact" |}
       {| id = "stream:" + turn + ":reasoning"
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
              [ testCase "request contents keep search and details independent of transcript synchronization"
                <| fun _ ->
                    let loading, effects =
                        seeded "main" "session" |> apply (ClientAction.LoadHistory(None, None))

                    let historyId, _ = sentHistory effects

                    let send id query state =
                        apply
                            (ClientAction.SendRequest(
                                Request.ReadHistory(
                                    id,
                                    { session = "session"
                                      view = HistoryReadView.Conversation query }
                                )
                            ))
                            state
                        |> fst

                    let pending =
                        loading
                        |> send
                            "search"
                            { ConversationQuery.empty with
                                query = Some "needle" }
                        |> send
                            "detail"
                            { ConversationQuery.empty with
                                record = Some(RecordId.create "turn") }

                    Expect.isTrue pending.pending[historyId].current "inspection preserves the transcript request"
                    Expect.isTrue pending.pending["search"].current "details do not supersede search"

                    let detailed =
                        receive
                            (HistoryResponseFixtures.notification (
                                "detail",
                                HostJson.serializeToElement
                                    {| entries =
                                        [| {| id = "observation"
                                              kind = "observation"
                                              call = "turn"
                                              text = "detail"
                                              sequence = 1L |} |] |}
                            ))
                            pending

                    Expect.equal
                        detailed.conversations["main"].toolDetails["turn"].Head.text
                        "detail"
                        "raw requests populate their detail destination"

                    Expect.equal
                        detailed.conversations["main"].historyRequest
                        loading.conversations["main"].historyRequest
                        "details leave synchronization pending"

                    let searched, _ = answer "search" detailed

                    Expect.equal
                        searched.conversations["main"].historyRequest
                        loading.conversations["main"].historyRequest
                        "search does not complete synchronization"

                    let completed, _ = answer historyId searched

                    Expect.isNone
                        completed.conversations["main"].historyRequest
                        "the matching history reply completes synchronization"

                    Expect.isTrue completed.conversations["main"].historyLoaded "transcript data is accepted"

                testCase "a jump during the initial page starts after that page completes"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, around = sentHistory effects
                    Expect.equal around "" "initial page has no around target"

                    let queued, effects =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                            loading

                    Expect.isEmpty effects "the active page is serialized"

                    Expect.equal
                        queued.conversations["main"].desiredHistoryTarget
                        (Some(HistoryTarget.recordOnly (RecordId.create "record")))
                        "jump is retained"

                    let following, effects = answer first queued
                    let second, around = sentHistory effects
                    Expect.equal around "record" "jump runs after the first page"

                    Expect.equal
                        following.conversations["main"].reveal
                        (Some(HistoryTarget.recordOnly (RecordId.create "record")))
                        "target awaits reveal"

                    Expect.equal
                        following.conversations["main"].historyRequest
                        (Some(second, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                        "jump is active"

                testCase "latest jump wins and an already active target cancels an older queued jump"
                <| fun _ ->
                    let initial = seeded "main" "session"

                    let loading, effects =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "alpha"))))
                            initial

                    let first, _ = sentHistory effects

                    let queued, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "beta"))))
                            loading

                    let latest, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "gamma"))))
                            queued

                    let following, effects = answer first latest
                    let second, around = sentHistory effects
                    Expect.equal around "gamma" "only the latest jump runs"
                    let _, effects = answer second following
                    Expect.isEmpty effects "completed jump does not retry"

                    let loading, effects =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "alpha"))))
                            initial

                    let first, _ = sentHistory effects

                    let queued, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "beta"))))
                            loading

                    let restored, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "alpha"))))
                            queued

                    let completed, effects = answer first restored
                    Expect.isEmpty effects "returning to active target cancels the queued jump"

                    Expect.equal
                        completed.conversations["main"].reveal
                        (Some(HistoryTarget.recordOnly (RecordId.create "alpha")))
                        "active target remains"

                testCase "failure drains the queued jump and a failed jump does not retry"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, _ = sentHistory effects

                    let queued, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                            loading

                    let following, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some first
                                      session = None
                                      code = ProblemCode.Refused
                                      text = "page failed" }
                            ))
                            queued

                    let second, around = sentHistory effects
                    Expect.equal around "record" "queued jump runs despite page failure"

                    let failed, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(
                                Notification.Problem
                                    { id = Some second
                                      session = None
                                      code = ProblemCode.Refused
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

                    let queued, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                            loading

                    let cleared, _ =
                        apply (ClientAction.ClearReveal(HistoryTarget.recordOnly (RecordId.create "record"))) queued

                    let completed, effects = answer first cleared
                    Expect.isEmpty effects "cleared jump is not sent"
                    Expect.isNone completed.conversations["main"].desiredHistoryTarget "intent is removed"

                testCase "switching Sessions keeps each request and jump with its source conversation"
                <| fun _ ->
                    let initial = seeded "first" "session-first"
                    let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                    let first, _ = sentHistory effects

                    let queued, _ =
                        apply
                            (ClientAction.LoadHistory(
                                None,
                                Some(HistoryTarget.recordOnly (RecordId.create "record-first"))
                            ))
                            loading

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

                    let queued, _ =
                        apply
                            (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                            loading

                    let disconnected, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "lost") queued

                    Expect.isNone disconnected.conversations["main"].historyRequest "disconnect clears active request"
                    Expect.isNone disconnected.conversations["main"].desiredHistoryTarget "disconnect clears jump"
                    let afterLate, effects = answer first disconnected
                    Expect.isEmpty effects "stale reply is ignored"

                    let _, effects = (ClientTransition.update 120 40) ClientEvent.Reconnected afterLate

                    Expect.isFalse
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(HistoryRequest _) -> true
                             | _ -> false))
                        "reconnect waits for fresh Session metadata before reading history"

                    Expect.isNonEmpty effects "reconnect requests fresh Session metadata"

                    let replaced, _ = apply (ClientAction.NewSession "main") queued
                    let afterLate, effects = answerWithEntry first replaced
                    Expect.isEmpty effects "reply for replaced conversation has no new effects"

                    Expect.isEmpty
                        afterLate.conversations["main"].items
                        "old history is not inserted into new conversation"

                testCase "live stream order survives reply and retained history in either arrival order"
                <| fun _ ->
                    let answerId = "stream:turn"
                    let reasonId = answerId + ":reasoning"

                    for firstReasoning in [ true; false ] do
                        let first =
                            Notification.Delta(
                                "session",
                                "turn",
                                firstReasoning,
                                if firstReasoning then "thinking" else "answer"
                            )

                        let second =
                            Notification.Delta(
                                "session",
                                "turn",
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
                            |> receive (Notification.Reply("session", "reply", 30L, "preview", Some "turn"))

                        Expect.equal (projectedIds replied) expected "reply confirms text in its original place"

                        let retained =
                            replied
                            |> historyPage
                                (observationEntries
                                    "turn"
                                    "observation"
                                    10L
                                    "confirmed thinking"
                                    "exact retained answer")
                                None

                        Expect.equal (projectedIds retained) expected "history confirms both original stream places"

                        let answer = retained.conversations["main"].items[answerId]
                        let reason = retained.conversations["main"].items[reasonId]

                        Expect.equal
                            answer.text
                            "exact retained answer"
                            "model CallObservation text replaces the later reply preview"

                        Expect.equal
                            answer.availability
                            (Some ContentAvailability.Exact)
                            "the answer is confirmed as exact"

                        Expect.equal
                            reason.text
                            "confirmed thinking"
                            "reasoning is confirmed from the model CallObservation"

                testCase "compact history preserves an exact reply read while upgrading its position"
                <| fun _ ->
                    let answerId = "stream:turn"
                    let exactText = "The complete answer retained by the model CallObservation."

                    let streamed =
                        seeded "main" "session"
                        |> receive (Notification.Delta("session", "turn", true, "checking"))
                        |> receive (Notification.Delta("session", "turn", false, "A longer live answer"))

                    let replied, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Received(Notification.Reply("session", "reply", 30L, "preview", Some "turn")))
                            streamed

                    let readId, readBody =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.text "view" readBody) "record_text" "short reply preview starts exact read"
                    let byteCount = int64 (System.Text.Encoding.UTF8.GetByteCount exactText)

                    let exactResponse =
                        HostJson.serializeToElement
                            {| entry = answerId
                               field = "text"
                               range_start = 0L
                               range_end = byteCount
                               total_bytes = byteCount
                               complete = true
                               text = exactText |}

                    let exact =
                        receive (HistoryResponseFixtures.notification (readId, exactResponse)) replied

                    Expect.equal
                        exact.conversations["main"].items[answerId].fullText[RecordField.Text]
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

                    Expect.equal item.recordPosition (Some 10L) "history supplies the model CallObservation position"
                    Expect.equal item.text exactText "compact preview does not replace exact text"
                    Expect.equal item.fullText[RecordField.Text] exactText "exact source remains available"

                    Expect.equal
                        item.availability
                        (Some ContentAvailability.Exact)
                        "history does not downgrade availability"

                    Expect.equal
                        (projectedIds confirmed)
                        [ answerId + ":reasoning"; answerId ]
                        "history confirmation keeps the live display slots"

                testCase "late reply and deltas do not replace retained answer or reasoning"
                <| fun _ ->
                    let answerId = "stream:turn"
                    let reasonId = answerId + ":reasoning"

                    let retained =
                        seeded "main" "session"
                        |> historyPage
                            (observationEntries "turn" "observation" 10L "retained reasoning" "retained answer")
                            None

                    let late =
                        retained
                        |> receive (Notification.Reply("session", "reply", 30L, "reply preview", Some "turn"))
                        |> receive (Notification.Delta("session", "turn", false, "late answer"))
                        |> receive (Notification.Delta("session", "turn", true, "late reasoning"))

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
                        "the reply's delivery position does not replace the CallObservation position"

                testCase "older history cannot downgrade a complete retained item"
                <| fun _ ->
                    let answerId = "stream:turn"

                    let retained =
                        seeded "main" "session"
                        |> historyPage
                            (observationEntries "turn" "observation" 10L "reason" "exact answer")
                            (Some "older")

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

                    Expect.equal
                        item.availability
                        (Some ContentAvailability.Exact)
                        "older page cannot downgrade availability"

                    Expect.equal item.recordPosition (Some 10L) "older page cannot move the record position"

                testCase "equal-position compact history cannot downgrade exact retained text"
                <| fun _ ->
                    let answerId = "stream:turn"

                    let retained =
                        seeded "main" "session"
                        |> historyPage
                            (observationEntries "turn" "observation" 10L "reason" "complete answer")
                            (Some "older")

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

                    Expect.equal
                        item.availability
                        (Some ContentAvailability.Exact)
                        "equal-position preview cannot downgrade availability"

                    Expect.equal item.recordPosition (Some 10L) "record position remains stable"

                testCase "reading tool arguments does not mask newer exact history text"
                <| fun _ ->
                    let preview =
                        [| {| id = "call:open"
                              kind = "tool"
                              label = "open"
                              text = "output preview"
                              arguments = "arguments preview"
                              record = "observation-record"
                              sequence = 20L
                              state = "returned"
                              availability = "chunked" |} |]

                    let initial = seeded "main" "session" |> historyPage preview (Some "older")

                    let reading, effects =
                        apply (ClientAction.LoadRecordText("call:open", RecordField.Arguments)) initial

                    let request, body =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                            | _ -> None)

                    Expect.equal (ClientJson.text "field" body) "arguments" "the read targets tool arguments"
                    let exactArguments = "{\"path\":\"readme.md\"}"
                    let byteCount = int64 (System.Text.Encoding.UTF8.GetByteCount exactArguments)

                    let completedRead =
                        receive
                            (HistoryResponseFixtures.notification (
                                request,
                                HostJson.serializeToElement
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
                              record = "observation-record"
                              sequence = 20L
                              state = "returned"
                              availability = "exact" |} |]

                    let merged = historyPage exactHistory None completedRead
                    let item = merged.conversations["main"].items["call:open"]
                    Expect.equal item.text "Complete output" "exact history text replaces the preview"
                    Expect.equal item.availability (Some ContentAvailability.Exact) "the source is now exact"
                    Expect.equal item.arguments (Some exactArguments) "the exact argument read survives"
                    Expect.equal item.fullText[RecordField.Arguments] exactArguments "argument bytes remain available"

                testCase "new tool CallObservation replaces its Call row and stale duplicate cannot reverse it"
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
                              record = "observation-record"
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
                    Expect.equal (projectedIds merged) [ "call:open" ] "the Call and CallObservation share one row"
                    Expect.equal item.text "File contents" "newer CallObservation result is visible"
                    Expect.equal item.state ItemState.Returned "stale Call cannot restore the running state"

                    Expect.equal
                        item.record
                        (Some(RecordId.create "observation-record"))
                        "the row retains the CallObservation source identity"

                    Expect.equal item.recordPosition (Some 20L) "newer CallObservation position wins"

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
                        receive (Notification.Reply("session", "later", 30L, "later reply", None)) pending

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

                testCase "model history marks only selected inputs included across pages and windows"
                <| fun () ->
                    let inputs =
                        [| {| id = "input:selected"
                              kind = "user"
                              label = "You"
                              text = "first"
                              sequence = 10L
                              state = "pending" |}
                           {| id = "input:remaining"
                              kind = "user"
                              label = "You"
                              text = "second"
                              sequence = 11L
                              state = "pending" |} |]

                    let started =
                        [| {| id = "call:model"
                              kind = "model"
                              label = "Model"
                              text = ""
                              sequence = 12L
                              state = "running"
                              metadata = {| included_inputs = [ "selected" ] |} |} |]

                    for evidenceFirst in [ true; false ] do
                        let seed = seeded "main" "session"

                        let merged =
                            if evidenceFirst then
                                seed |> historyPage started (Some "older") |> historyPage inputs None
                            else
                                seed |> historyPage inputs (Some "more") |> historyPage started None

                        Expect.equal
                            merged.conversations["main"].items["input:selected"].state
                            ItemState.Included
                            "selected input updates"

                        Expect.equal
                            merged.conversations["main"].items["input:remaining"].state
                            ItemState.Pending
                            "context overflow remains withdrawable"

                        Expect.equal (projectedIds merged).Length 2 "dispatch evidence adds no display row"

                testCase "late admission preserves a retained input already loaded from history"
                <| fun _ ->
                    for inputState in [ "pending"; "included" ] do
                        let initial = seeded "main" "session"
                        let pending, _ = apply (ClientAction.SendMessage("request", "local draft")) initial

                        let retained =
                            [| {| id = "input:new"
                                  kind = "user"
                                  label = "You"
                                  text = "retained input"
                                  record = "input-record"
                                  sequence = 20L
                                  state = inputState
                                  availability = "exact" |} |]

                        let loaded = historyPage retained None pending

                        let accepted =
                            receive (Notification.Accepted("request", "session", "new", 20L)) loaded

                        let item = accepted.conversations["main"].items["input:new"]
                        Expect.equal (projectedIds accepted) [ "input:new" ] "late admission leaves one input row"
                        Expect.equal item.text "retained input" "retained text remains authoritative"

                        Expect.equal
                            item.record
                            (Some(RecordId.create "input-record"))
                            "retained source identity remains attached"

                        Expect.equal
                            item.availability
                            (Some ContentAvailability.Exact)
                            "late admission does not downgrade availability"

                        Expect.equal item.recordPosition (Some 20L) "late admission does not remove the record position"

                        Expect.equal
                            item.state
                            ((WireCases.tryFind<ItemState> inputState |> Option.get))
                            "receipt preserves the retained input state"

                testCase "one history page merges unsorted entries without moving live rows"
                <| fun _ ->
                    let firstLive = "stream:newer"
                    let secondLive = "stream:older"

                    let live =
                        seeded "main" "session"
                        |> receive (Notification.Delta("session", "newer", false, "first shown"))
                        |> receive (Notification.Delta("session", "older", false, "second shown"))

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

                testCase "a later CallObservation keeps its reasoning after the previous answer and tool"
                <| fun _ ->
                    let oldReason = "stream:first:reasoning"
                    let oldAnswer = "stream:first"
                    let tool = "call:open"
                    let newReason = "stream:second:reasoning"
                    let newAnswer = "stream:second"

                    let streamed =
                        seeded "main" "session"
                        |> receive (Notification.Delta("session", "first", true, "read the file"))
                        |> receive (Notification.Delta("session", "first", false, "Opening it."))
                        |> receive (Notification.Reply("session", "reply-first", 20L, "Opening it.", Some "first"))

                    let entries =
                        Array.append
                            [| {| id = tool
                                  kind = "tool"
                                  label = "open"
                                  text = "file contents"
                                  sequence = 12L
                                  state = "returned"
                                  availability = "exact" |} |]
                            (observationEntries "first" "a" 10L "read the file" "Opening it.")

                    let oldComplete = historyPage entries None streamed

                    let next =
                        oldComplete
                        |> receive (Notification.Delta("session", "second", true, "now answer"))
                        |> receive (Notification.Delta("session", "second", false, "Final answer."))

                    Expect.equal
                        (projectedIds next)
                        [ oldReason; oldAnswer; tool; newReason; newAnswer ]
                        "the new CallObservation follows the completed tool round"

                testCase "initial history and older pages put reasoning before the same CallObservation answer"
                <| fun _ ->
                    let initial = seeded "main" "session"
                    let newest = observationEntries "newer" "b" 20L "new reason" "new answer"
                    let firstPage = historyPage newest (Some "older-page") initial

                    Expect.equal
                        (projectedIds firstPage)
                        [ "stream:newer:reasoning"; "stream:newer" ]
                        "initial history has a canonical order for equal record positions"

                    let older = observationEntries "older" "a" 10L "old reason" "old answer"
                    let withOlder = historyPage older None firstPage

                    Expect.equal
                        (projectedIds withOlder)
                        [ "stream:older:reasoning"
                          "stream:older"
                          "stream:newer:reasoning"
                          "stream:newer" ]
                        "an older page prepends the complete CallObservation in canonical order" ] ]
