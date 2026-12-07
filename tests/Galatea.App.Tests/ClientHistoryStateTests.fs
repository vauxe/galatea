module Galatea.App.ClientHistoryStateTests

open Expecto
open System.Text.Json
open Galatea.Protocol
open Galatea.Tui

let private apply action state =
    (ClientTransition.update 0L) (ClientEvent.Act action) state

let private seeded key session =
    let state = ClientState.create "/project" key
    let view = state.conversations[key]

    { state with
        conversations = state.conversations.Add(key, (view |> ConversationState.bind (session)))
    }

let private sentHistory effects =
    effects
    |> List.pick (function
        | ClientEffect.Send(HistoryRequest(id, body)) ->
            Some(id, ClientJson.text "around" (body.GetProperty("view").GetProperty("conversation_query")))
        | _ -> None)

let private target id (state: ClientSnapshot) =
    match state.pending.TryFind id |> Option.map _.request with
    | Some(Request.ReadHistory(_, read)) -> read.session
    | None -> "session"
    | _ -> failtest "Expected a pending history read"

let private answer id state =
    (ClientTransition.update 0L)
        (ClientEvent.Received(
            HistoryResponseFixtures.notification
                (target id state)
                (id, JsonFixture.objectValue [ "entries", TestJson.element ([||]: obj array) ])
        ))
        state

let private answerWithEntry id state =
    let entries =
        [|
            (JsonElement.Parse
                """{"id":"stream:stale-entry","kind":"assistant","label":"Agent","text":"old history","sequence":1,"state":"complete"}""")
        |]

    (ClientTransition.update 0L)
        (ClientEvent.Received(
            HistoryResponseFixtures.notification
                (target id state)
                (id, JsonFixture.objectValue [ "entries", TestJson.element entries ])
        ))
        state

let private receive notification state =
    (ClientTransition.update 0L) (ClientEvent.Received notification) state |> fst

let private projectedIds state =
    let presented = ClientPresentationFixture.initialize 100 40 state

    presented.interaction.readers[(ReaderKey.Conversation "main")].Entries
    |> List.map _.id

let private historyPage entries continuation state =
    let cursor = state.conversations["main"].cursor
    let loading, effects = apply (ClientAction.LoadHistory(cursor, None)) state

    // A live record can already have started the conversation's first history read.
    let request =
        if
            effects
            |> List.exists (function
                | ClientEffect.Send(HistoryRequest _) -> true
                | _ -> false)
        then
            fst (sentHistory effects)
        else
            ClientRequests.historyRead "main" loading |> Option.map fst |> Option.get

    let fields =
        [ "entries", TestJson.element entries ]
        @ (continuation
           |> Option.map (fun value -> [ "cursor", JsonFixture.value value ])
           |> Option.defaultValue [])

    receive (HistoryResponseFixtures.notification "session" (request, JsonFixture.objectValue fields)) loading

let private observationEntries turn _observation sequence reasoning answer =
    [|
        (TestJson.objectValue
            [
                "id", box ("stream:" + turn)
                "kind", box ("assistant")
                "label", box ("Assistant")
                "text", box (answer)
                "sequence", box (sequence)
                "state", box ("complete")
                "availability", box ("exact")
            ])
        (TestJson.objectValue
            [
                "id", box ("stream:" + turn + ":reasoning")
                "kind", box ("reasoning")
                "label", box ("Reasoning")
                "text", box (reasoning)
                "sequence", box (sequence)
                "state", box ("complete")
                "availability", box ("exact")
            ])
    |]

let private recordReads effects =
    effects
    |> List.choose (function
        | ClientEffect.Send(Request.ReadHistory(id,
                                                {
                                                    view = HistoryReadView.RecordText(record, field, range)
                                                })) -> Some(id, record, field, range)
        | _ -> None)

let private packet notification =
    ClientTransition.update 0L (ClientEvent.Received notification)

let private sliced (id, record, field, range: HistoryRange) (text: string) total =
    let finish = range.offset + int64 (System.Text.Encoding.UTF8.GetByteCount text)

    packet (
        ServerFrame.Reply(
            id,
            HostReply.History(
                "session",
                HistoryReply.RecordText
                    {
                        record = record
                        field = field
                        range_start = range.offset
                        range_end = finish
                        total_bytes = total
                        complete = finish = total
                        text = text
                    }
            )
        )
    )

let private body parts =
    {
        parts = parts
        part_count = List.length parts
        complete = false
    }

let tests =
    testList
        "client history state"
        [
            testList
                "unit"
                [
                    testCase "visual-row history recall replaces drafts once and preserves undo"
                    <| fun () ->
                        let state =
                            seeded "main" "session"
                            |> receive (
                                ServerFrame.Event(
                                    HostEvent.Message(HistoryResponseFixtures.user "session" "old" None 1L "older")
                                )
                            )
                            |> receive (
                                ServerFrame.Event(
                                    HostEvent.Message(
                                        HistoryResponseFixtures.user "session" "new" (Some "old") 2L "newest"
                                    )
                                )
                            )

                        let set (editor: Galatea.Terminal.TextEditor) state =
                            apply (ClientAction.SetEditor(ClientState.composerKey state, editor)) state
                            |> fst

                        let vertical delta width state =
                            apply (ClientAction.ComposerVertical(delta, width)) state |> fst

                        let draft = (Galatea.Terminal.TextEditor "typed draft").MoveDocumentEnd()
                        let typed = set draft state
                        let recalled = vertical -1 80 typed

                        Expect.equal
                            (ClientState.composerEditor recalled).Text
                            "newest"
                            "one Up at any first-row column recalls"

                        Expect.equal ((ClientState.composerEditor recalled).Undo()).Text draft.Text "recall is undoable"
                        let older = vertical -1 80 recalled
                        Expect.equal (ClientState.composerEditor older).Text "older" "Up recalls older"
                        let newer = vertical 1 80 older
                        Expect.equal (ClientState.composerEditor newer).Text "newest" "Down recalls newer"

                        Expect.equal
                            (vertical 1 80 newer |> ClientState.composerEditor).Text
                            ""
                            "Down past newest returns empty"

                        let wrapped =
                            set ((Galatea.Terminal.TextEditor "abcdefghijk").MoveDocumentEnd()) state

                        let moved = vertical -1 5 wrapped

                        Expect.equal
                            (ClientState.composerEditor moved).Text
                            "abcdefghijk"
                            "interior wrapped row keeps text"

                        Expect.equal (ClientState.composerEditor moved).Cursor 6 "cursor moves one visual row"

                        let firstRow =
                            set ((Galatea.Terminal.TextEditor "abcdefghijk").SetCursor(3, false)) state

                        Expect.equal
                            (vertical -1 5 firstRow |> ClientState.composerEditor).Text
                            "newest"
                            "first wrapped row recalls"

                        let selected = set ((Galatea.Terminal.TextEditor "draft").SelectAll()) state

                        Expect.equal
                            (vertical -1 80 selected |> ClientState.composerEditor).Text
                            "draft"
                            "selection prevents recall"

                    testCase "inline history search is chronological, editable, cancellable and undoable"
                    <| fun () ->
                        let state =
                            seeded "main" "session"
                            |> receive (
                                ServerFrame.Event(
                                    HostEvent.Message(
                                        HistoryResponseFixtures.user "session" "old" None 1L "review older"
                                    )
                                )
                            )
                            |> receive (
                                ServerFrame.Event(
                                    HostEvent.Message(
                                        HistoryResponseFixtures.user "session" "new" (Some "old") 2L "review newest"
                                    )
                                )
                            )

                        let draft = (Galatea.Terminal.TextEditor "unfinished").SetCursor(3, true)

                        let state =
                            apply (ClientAction.SetEditor(ClientState.composerKey state, draft)) state
                            |> fst

                        let search = apply ClientAction.SearchPromptHistory state |> fst
                        Expect.isNone search.panel "search reuses the composer"
                        Expect.equal (ClientState.composerEditor search).Text "" "query starts empty"

                        Expect.equal
                            (ComposerTray.promptHistory search)
                            [| "review older"; "review newest" |]
                            "oldest at top"

                        Expect.equal
                            (ComposerTray.selectedPrompt search (ComposerTray.promptHistory search))
                            1
                            "newest selected"

                        let older = apply ClientAction.SearchPromptHistory search |> fst

                        Expect.equal
                            (ComposerTray.selectedPrompt older (ComposerTray.promptHistory older))
                            0
                            "Ctrl+R moves older"

                        let filtered = apply (ClientAction.TypeComposerText "newest") older |> fst

                        Expect.equal
                            filtered.interaction.historySearch.Value.selected
                            (Some "review newest")
                            "query falls back to newest match"

                        let accepted = apply ClientAction.ComposerEnter filtered |> fst
                        Expect.isNone accepted.interaction.historySearch "Enter closes search"

                        Expect.equal
                            (ClientState.composerEditor accepted).Text
                            "review newest"
                            "Enter loads the selection"

                        Expect.equal
                            ((ClientState.composerEditor accepted).Undo()).Text
                            "unfinished"
                            "accept is one edit over draft"

                        for cancel in [ ClientAction.Escape; ClientAction.HandleInterrupt ] do
                            let cancelled, effects = apply cancel filtered

                            Expect.isTrue
                                (obj.ReferenceEquals(ClientState.composerEditor cancelled, draft))
                                "cancel restores exact editor"

                            Expect.isEmpty effects "cancel never interrupts work"

                        let literal = apply (ClientAction.TypeComposerText "!") search |> fst
                        let literal = apply (ClientAction.TypeComposerText "@") literal |> fst
                        let literal = apply (ClientAction.PasteComposerText "/?") literal |> fst
                        Expect.equal (ClientState.composerEditor literal).Text "!@/?" "special prefixes stay literal"
                        Expect.isFalse (ClientState.shellMode literal) "query never enters shell"
                        Expect.isNone literal.panel "query never opens references"
                        let opened = apply (ClientAction.OpenPanel PanelKind.Settings) filtered |> fst
                        Expect.isNone opened.interaction.historySearch "opening a panel cancels search"

                        Expect.isTrue
                            (obj.ReferenceEquals(ClientState.composerEditor opened, draft))
                            "panel restores draft"

                        let switched = apply (ClientAction.NewSession "next") filtered |> fst
                        Expect.isNone switched.interaction.historySearch "session switch cancels search"

                        Expect.isTrue
                            (obj.ReferenceEquals(switched.interaction.editor (EditorKey.composer "main" false), draft))
                            "source editor restored"

                    testCase "expanded tools read arguments output and diff independently including late results"
                    <| fun () ->
                        let initial =
                            { seeded "main" "session" with
                                connection = ConnectionState.Connected
                            }

                        let call =
                            { HistoryResponseFixtures.call "tool" "custom" "arg preview" with
                                arguments_complete = false
                            }

                        let assistant =
                            HistoryResponseFixtures.assistant "session" "turn" None 1L "" [ call ]

                        let initial = receive (ServerFrame.Event(HostEvent.Message assistant)) initial
                        let expanded, effects = apply (ClientAction.ToggleDetails "call:turn/tool") initial
                        let arguments = recordReads effects |> List.exactlyOne
                        let _, _, field, _ = arguments
                        Expect.equal field RecordField.Arguments "reads incomplete arguments even before output"
                        let exactArgs = "{\"command\":\"full command\"}"

                        let loaded, _ =
                            sliced
                                arguments
                                exactArgs
                                (int64 (System.Text.Encoding.UTF8.GetByteCount exactArgs))
                                expanded

                        let outcome =
                            { HistoryResponseFixtures.outcome OutcomeKind.Returned "output preview" with
                                complete = false
                                diff =
                                    Some
                                        {
                                            text = "patch preview"
                                            complete = false
                                        }
                            }

                        let finished =
                            HistoryResponseFixtures.finished "session" "result" (Some "turn") 2L "tool" outcome

                        let loading, effects = packet (ServerFrame.Event(HostEvent.Message finished)) loaded
                        let reads = recordReads effects

                        Expect.equal
                            (reads |> List.map (fun (_, _, field, _) -> field) |> Set.ofList)
                            (Set.ofList [ RecordField.Text; RecordField.Diff ])
                            "late result reads both missing fields"

                        let textRead = reads |> List.find (fun (_, _, field, _) -> field = RecordField.Text)
                        let output = "full output"
                        let loadedOutput, _ = sliced textRead output (int64 output.Length) loading
                        let item = loadedOutput.conversations["main"].items["call:turn/tool"]

                        Expect.equal
                            (ClientItem.fieldAvailability RecordField.Arguments item)
                            (Some ContentAvailability.Exact)
                            "arguments remain exact"

                        Expect.equal
                            (ClientItem.fieldAvailability RecordField.Text item)
                            (Some ContentAvailability.Exact)
                            "output is exact"

                        Expect.equal
                            (ClientItem.fieldAvailability RecordField.Diff item)
                            (Some ContentAvailability.Chunked)
                            "diff remains incomplete"

                        let diffRead = reads |> List.find (fun (_, _, field, _) -> field = RecordField.Diff)
                        let patch = "--- old\n+++ new\n-old\n+new\n"
                        let completed, _ = sliced diffRead patch (int64 patch.Length) loadedOutput

                        let entry =
                            (completed.interaction.reader completed.readerKey).Entry("call:turn/tool").Value

                        let argsAt, outputAt, diffAt =
                            entry.text.IndexOf("full command"),
                            entry.text.IndexOf(output),
                            entry.text.IndexOf("--- old")

                        Expect.isTrue
                            (argsAt >= 0 && outputAt > argsAt && diffAt > outputAt)
                            "expanded content is arguments then output then diff"

                        for field, expected in
                            [
                                RecordField.Arguments, exactArgs
                                RecordField.Text, output
                                RecordField.Diff, patch
                            ] do
                            let _, effects =
                                apply (ClientAction.CopyItem("call:turn/tool", CopyContent.Record field)) completed

                            Expect.equal effects [ ClientEffect.Copy("main", expected) ] "copy preserves exact bytes"

                    testCase "a refused historical cursor reloads the conversation without a stale boundary"
                    <| fun () ->
                        let state =
                            seeded "main" "session"
                            |> historyPage (observationEntries "old" "a" 10L "reasoning" "old branch") (Some "older")

                        let pending, effects = apply (ClientAction.LoadHistory(Some "older", None)) state
                        let request, _ = sentHistory effects

                        let refreshed, effects =
                            packet
                                (ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request request
                                        code = ProblemCode.Refused
                                        text = "Conversation path changed; refresh the Session before reading history."
                                    })
                                pending

                        let query =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.ReadHistory(_,
                                                                        {
                                                                            view = HistoryReadView.Conversation query
                                                                        })) -> Some query
                                | _ -> None)

                        Expect.isNone query.cursor "fresh cursor"
                        Expect.isNone query.after "fresh snapshot"
                        Expect.isNone (refreshed.records.TryFind "session") "abandoned records are cleared"

                    testCase
                        "a streamed assistant retains the long body while its committed text is read in UTF-8 slices"
                    <| fun () ->
                        let prefix = String.replicate 5_461 "界"
                        let tail = "🤝 finished"
                        let text = prefix + tail
                        let initial = seeded "main" "session"

                        let streamed =
                            receive (ServerFrame.Event(HostEvent.Delta("session", Some "turn", false, text))) initial

                        let message =
                            { HistoryResponseFixtures.assistant "session" "reply" (Some "turn") 2L "" [] with
                                body =
                                    MessageContent.Assistant(
                                        body [ HistoryPart.Text(String.replicate 1_365 "界") ],
                                        None,
                                        []
                                    )
                            }

                        let committed, effects =
                            packet (ServerFrame.Event(HostEvent.Message message)) streamed

                        let item (state: ClientSnapshot) =
                            state.conversations["main"].items["stream:turn"]

                        let shown (state: ClientSnapshot) =
                            state.interaction.readers[ReaderKey.Conversation "main"].Entry("stream:turn").Value.text

                        Expect.equal
                            (item committed).record
                            (Some(RecordId.create "reply"))
                            "the stream is associated with its committed record"

                        Expect.equal (shown committed) text "the committed preview never replaces the completed stream"
                        let first = recordReads effects |> List.exactlyOne
                        let _, _, field, range = first
                        Expect.equal field RecordField.Text "a single text body uses its retained field"
                        Expect.equal range.maximumBytes 16_384 "a background request uses the existing chunk limit"

                        let same, duplicate =
                            packet (ServerFrame.Event(HostEvent.Message message)) committed

                        Expect.isEmpty (recordReads duplicate) "a repeated commit does not duplicate the active read"

                        let total = int64 (System.Text.Encoding.UTF8.GetByteCount text)
                        let partial, effects = sliced first prefix total same
                        let second = recordReads effects |> List.exactlyOne
                        let _, _, _, range = second
                        Expect.equal range.offset 16_383L "continuation uses the byte count"
                        Expect.equal (shown partial) text "partial reads do not replace the streamed body"
                        let completed, effects = sliced second tail total partial
                        Expect.isEmpty (recordReads effects) "an exact record stops scheduling"
                        Expect.equal (shown completed) text "the canonical body is complete"

                        Expect.equal
                            (item completed).availability
                            (Some ContentAvailability.Exact)
                            "the body is reconciled"

                    testCase
                        "history auto-reads bounded multipart body text and drops replies after leaving the conversation"
                    <| fun () ->
                        let loaded, effects =
                            apply (ClientAction.LoadHistory(None, None)) (seeded "main" "session")

                        let id, _ = sentHistory effects

                        let user =
                            { HistoryResponseFixtures.user "session" "user" None 1L "" with
                                body =
                                    MessageContent.Input(
                                        InputSource.User,
                                        body
                                            [
                                                HistoryPart.Text "left preview"
                                                HistoryPart.Image("file.png", "image/png", None)
                                                HistoryPart.Saved("saved.txt", String.replicate 1_365 "界", None)
                                                HistoryPart.Text "right preview"
                                            ],
                                        false
                                    )
                            }

                        let assistant name parent sequence =
                            { HistoryResponseFixtures.assistant "session" name (Some parent) sequence "" [] with
                                body = MessageContent.Assistant(body [ HistoryPart.Text "assistant preview" ], None, [])
                            }

                        let records = [ user; assistant "a1" "user" 2L; assistant "a2" "a1" 3L ]

                        let page =
                            ServerFrame.Reply(
                                id,
                                HostReply.History(
                                    "session",
                                    HistoryReply.Conversation
                                        {
                                            snapshot = Some 3L
                                            cursor = None
                                            messages = records
                                            tasks = []
                                        }
                                )
                            )

                        let loaded, effects = packet page loaded
                        let reads = recordReads effects
                        Expect.hasLength reads 2 "only two records are in flight"

                        let readUser pending =
                            pending |> Seq.find (fun (_, record, _, _) -> record = RecordId.create "user")

                        let other =
                            reads |> List.find (fun (_, record, _, _) -> record <> RecordId.create "user")

                        let loaded, effects = sliced other "assistant full" 14L loaded
                        Expect.hasLength (recordReads effects) 1 "the released slot advances to another record"
                        let left = readUser reads
                        let loaded, effects = sliced left "left in full" 12L loaded
                        let saved = readUser (recordReads effects)
                        let _, _, field, _ = saved
                        Expect.equal field (RecordField.part 2) "the image keeps its original index"
                        let loaded, effects = sliced saved "saved in full" 13L loaded
                        let right = readUser (recordReads effects)
                        let loaded, effects = sliced right "right in full" 13L loaded
                        let item = loaded.conversations["main"].items["input:user"]

                        Expect.equal
                            (item.fullText.TryFind(RecordField.part 2))
                            (Some "saved in full")
                            "the Saved text is retained by index"

                        let view = loaded.interaction.readers[ReaderKey.Conversation "main"]

                        Expect.equal
                            (view.Entry("input:user").Value.text)
                            "left in full\n\nImage attachment\n\nText attachment · saved in full\n\nright in full"
                            "attachments remain between their original text parts"

                        Expect.isEmpty (recordReads effects) "multipart reads are complete"

                        let afterOther =
                            loaded.pending
                            |> Map.toSeq
                            |> Seq.find (fun (_, request) -> request.recordRead.IsSome)

                        let pendingId, request = afterOther
                        let read = request.recordRead.Value
                        let original = loaded.conversations["main"].items[read.source.entry]
                        let away, _ = apply (ClientAction.NewSession "elsewhere") loaded
                        let returned, _ = apply (ClientAction.SelectSession "main") away

                        let late, _ =
                            sliced
                                (pendingId,
                                 read.source.record,
                                 read.field,
                                 {
                                     offset = read.offset
                                     maximumBytes = 16_384
                                 })
                                "stale"
                                5L
                                returned

                        Expect.equal
                            late.conversations["main"].items[read.source.entry].fullText
                            original.fullText
                            "switching away invalidates the original background reply"

                    testCase "a search keeps the transcript read independent and does not complete it"
                    <| fun _ ->
                        let loading, effects =
                            seeded "main" "session" |> apply (ClientAction.LoadHistory(None, None))

                        let historyId, _ = sentHistory effects

                        let search = apply (ClientAction.OpenPanel PanelKind.Search) loading |> fst

                        let search =
                            apply
                                (ClientAction.PanelMessage(
                                    search.panel.Value.scope,
                                    PanelMsg.Search(SearchMsg.Edit(Galatea.Terminal.TextEditor "needle"))
                                ))
                                search
                            |> fst

                        let pending, effects = apply (ClientAction.SearchHistory None) search
                        let searchId, _ = sentHistory effects

                        Expect.isTrue pending.pending[historyId].current "a search preserves the transcript request"

                        let searched, _ = answer searchId pending

                        Expect.equal
                            (ClientRequests.historyRead "main" searched)
                            (ClientRequests.historyRead "main" loading)
                            "search does not complete synchronization"

                        let completed, _ = answer historyId searched

                        Expect.isNone
                            (ClientRequests.historyRead "main" completed)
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
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "record"))
                                ))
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
                            (ClientRequests.historyRead "main" following)
                            (Some(second, Some(HistoryTarget.recordOnly (RecordId.create "record"))))
                            "jump is active"

                    testCase "a search reveal resumes the remaining history repair"
                    <| fun () ->
                        let repair = { after = 12L; cursor = None }

                        let initial =
                            seeded "main" "session"
                            |> ClientConversations.change "main" (fun view ->
                                { view with
                                    historyLoaded = true
                                    historyRepair = Some repair
                                })

                        let repairing, effects = apply (ClientAction.LoadHistory(None, None)) initial
                        let initialId, _ = sentHistory effects
                        let jump = HistoryTarget.recordOnly (RecordId.create "record")
                        let queued, effects = apply (ClientAction.RevealSearchResult jump) repairing
                        Expect.isEmpty effects "reveal waits for the current repair page"

                        let cursor = Some "repair-page"

                        let revealing, effects =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        initialId,
                                        HostReply.History("session", HistoryResponseFixtures.page [] [] cursor)
                                    )
                                ))
                                queued

                        let id, around = sentHistory effects
                        Expect.equal around "record" "the search result owns the next read"
                        let resumed, effects = answer id revealing
                        let id, around = sentHistory effects
                        Expect.equal around "" "repair resumes without a reveal target"

                        match resumed.pending[id].request with
                        | Request.ReadHistory(_,
                                              {
                                                  view = HistoryReadView.Conversation query
                                              }) ->
                            Expect.equal query.after (Some repair.after) "resumes from the repair baseline"
                            Expect.equal query.cursor cursor "resumes at the remaining page"
                        | _ -> failtest "Expected the remaining conversation page"

                        let completed, effects = answer id resumed
                        Expect.isNone completed.conversations["main"].historyRepair "the final page settles the repair"
                        Expect.isEmpty effects "no duplicate history read"

                    testCase "a head received during a search reveal starts history catch-up when the reveal finishes"
                    <| fun () ->
                        let snapshot =
                            { QueryResponseFixtures.snapshot "session" with
                                selector = "main"
                            }

                        let loaded =
                            seeded "main" "session"
                            |> receive (ServerFrame.Event(HostEvent.Session snapshot))
                            |> ClientConversations.change "main" (fun view ->
                                { view with
                                    historyLoaded = true
                                    historyThrough = Some 12L
                                })

                        let jump = HistoryTarget.recordOnly (RecordId.create "old-message")
                        let revealing, effects = apply (ClientAction.RevealSearchResult jump) loaded
                        let revealId, _ = sentHistory effects

                        let newer =
                            { snapshot with
                                head = Some "new-message"
                                revision = 1L
                            }

                        let waiting, effects = packet (ServerFrame.Event(HostEvent.Session newer)) revealing
                        Expect.isEmpty effects "the active reveal owns the history slot"
                        Expect.isNone waiting.conversations["main"].historyRepair "no repair existed before the reveal"

                        let catchingUp, effects = answer revealId waiting
                        let id, around = sentHistory effects
                        Expect.equal around "" "catch up without a reveal target"

                        match catchingUp.pending[id].request with
                        | Request.ReadHistory(_,
                                              {
                                                  view = HistoryReadView.Conversation query
                                              }) ->
                            Expect.equal query.after (Some 12L) "catch up from the last synchronized position"
                        | _ -> failtest "Expected a history catch-up request"

                    testCase "latest jump wins and an already active target cancels an older queued jump"
                    <| fun _ ->
                        let initial = seeded "main" "session"

                        let loading, effects =
                            apply
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "alpha"))
                                ))
                                initial

                        let first, _ = sentHistory effects

                        let queued, _ =
                            apply
                                (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "beta"))))
                                loading

                        let latest, _ =
                            apply
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "gamma"))
                                ))
                                queued

                        let following, effects = answer first latest
                        let second, around = sentHistory effects
                        Expect.equal around "gamma" "only the latest jump runs"
                        let _, effects = answer second following
                        Expect.isEmpty effects "completed jump does not retry"

                        let loading, effects =
                            apply
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "alpha"))
                                ))
                                initial

                        let first, _ = sentHistory effects

                        let queued, _ =
                            apply
                                (ClientAction.LoadHistory(None, Some(HistoryTarget.recordOnly (RecordId.create "beta"))))
                                loading

                        let restored, _ =
                            apply
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "alpha"))
                                ))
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
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "record"))
                                ))
                                loading

                        let following, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request first
                                            code = ProblemCode.Refused
                                            text = "page failed"
                                        }
                                ))
                                queued

                        let second, around = sentHistory effects
                        Expect.equal around "record" "queued jump runs despite page failure"

                        let failed, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Received(
                                    ServerFrame.Problem
                                        {
                                            owner = ProblemOwner.Request second
                                            code = ProblemCode.Refused
                                            text = "jump failed"
                                        }
                                ))
                                following

                        Expect.isEmpty effects "failed jump is not retried"
                        Expect.isNone (ClientRequests.historyRead "main" failed) "failure releases the request"
                        Expect.isNone failed.conversations["main"].reveal "failed target is cleared"

                    testCase "clearing a queued reveal cancels its pending jump"
                    <| fun _ ->
                        let initial = seeded "main" "session"
                        let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                        let first, _ = sentHistory effects

                        let queued, _ =
                            apply
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "record"))
                                ))
                                loading

                        let cleared, _ = apply ClientAction.JumpToLatest queued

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
                        Expect.isNone (ClientRequests.historyRead "session-second" afterSecond) "second page completes"
                        let _, effects = answer jump afterSecond
                        Expect.isEmpty effects "first Session's jump completes once"

                    testCase "disconnect and reused conversation key ignore stale responses"
                    <| fun _ ->
                        let initial = seeded "main" "session"
                        let loading, effects = apply (ClientAction.LoadHistory(None, None)) initial
                        let first, _ = sentHistory effects

                        let queued, _ =
                            apply
                                (ClientAction.LoadHistory(
                                    None,
                                    Some(HistoryTarget.recordOnly (RecordId.create "record"))
                                ))
                                loading

                        let disconnected, _ =
                            (ClientTransition.update 0L) (ClientEvent.Disconnected "lost") queued

                        Expect.isNone
                            (ClientRequests.historyRead "main" disconnected)
                            "disconnect clears active request"

                        Expect.isNone disconnected.conversations["main"].desiredHistoryTarget "disconnect clears jump"
                        let afterLate, effects = answer first disconnected
                        Expect.isEmpty effects "stale reply is ignored"

                        let _, effects = (ClientTransition.update 0L) ClientEvent.Reconnected afterLate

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
                                ServerFrame.Event(
                                    HostEvent.Delta(
                                        "session",
                                        Some "turn",
                                        firstReasoning,
                                        if firstReasoning then "thinking" else "answer"
                                    )
                                )

                            let second =
                                ServerFrame.Event(
                                    HostEvent.Delta(
                                        "session",
                                        Some "turn",
                                        not firstReasoning,
                                        if firstReasoning then "answer" else "thinking"
                                    )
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
                                |> receive (HistoryResponseFixtures.reply "session" "turn" 10L "exact retained answer")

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

                    testCase "late deltas do not replace a stored answer or reasoning"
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
                            |> receive (
                                ServerFrame.Event(HostEvent.Delta("session", Some "turn", false, "late answer"))
                            )
                            |> receive (
                                ServerFrame.Event(HostEvent.Delta("session", Some "turn", true, "late reasoning"))
                            )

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
                            "late deltas do not move the stored position"

                    testCase "reading tool arguments does not mask newer exact history text"
                    <| fun _ ->
                        let preview =
                            [|
                                (JsonElement.Parse
                                    """{"id":"call:a/open","kind":"tool","label":"open","text":"output preview","arguments":"arguments preview","record":"observation-record","sequence":20,"state":"returned","availability":"chunked"}""")
                            |]

                        let initial = seeded "main" "session" |> historyPage preview (Some "older")

                        let reading, effects =
                            apply (ClientAction.LoadRecordText("call:a/open", RecordField.Arguments)) initial

                        let request, body =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(HistoryRequest(id, body)) -> Some(id, body)
                                | _ -> None)

                        Expect.equal
                            (ClientJson.text "kind" (body.GetProperty("view").GetProperty "field"))
                            "arguments"
                            "the read targets tool arguments"

                        let exactArguments = "{\"path\":\"readme.md\"}"
                        let byteCount = int64 (System.Text.Encoding.UTF8.GetByteCount exactArguments)

                        let completedRead =
                            receive
                                (HistoryResponseFixtures.notification
                                    "session"
                                    (request,
                                     TestJson.element (
                                         TestJson.objectValue
                                             [
                                                 "record", box ("a/open")
                                                 "field", box (TestJson.objectValue [ "kind", box "arguments" ])
                                                 "range_start", box (0L)
                                                 "range_end", box (byteCount)
                                                 "total_bytes", box (byteCount)
                                                 "complete", box (true)
                                                 "text", box (exactArguments)
                                             ]
                                     )))
                                reading

                        let exactHistory =
                            [|
                                (JsonElement.Parse
                                    """{"id":"call:a/open","kind":"tool","label":"open","text":"Complete output","arguments":"arguments preview","record":"observation-record","sequence":20,"state":"returned","availability":"exact"}""")
                            |]

                        let merged = historyPage exactHistory None completedRead
                        let item = merged.conversations["main"].items["call:a/open"]
                        Expect.equal item.text "Complete output" "exact history text replaces the preview"
                        Expect.equal item.availability (Some ContentAvailability.Exact) "the source is now exact"
                        Expect.equal item.arguments (Some exactArguments) "the exact argument read survives"

                        Expect.equal
                            item.fullText[RecordField.Arguments]
                            exactArguments
                            "argument bytes remain available"

                    testCase "accepted input keeps its pending display slot"
                    <| fun _ ->
                        let old =
                            [|
                                (JsonElement.Parse
                                    """{"id":"input:old","kind":"user","label":"You","text":"earlier","sequence":10,"state":"complete","availability":"exact"}""")
                            |]

                        let initial =
                            seeded "main" "session"
                            |> historyPage old None
                            |> fun state ->
                                { state with
                                    connection = ConnectionState.Connected
                                }

                        let pending, _ =
                            ClientDrafts.beginMessage
                                initial.selected
                                "request"
                                "new message"
                                MessageOrigin.Composer
                                initial

                        let withLater =
                            receive (HistoryResponseFixtures.reply "session" "later" 30L "later reply") pending

                        Expect.equal
                            (projectedIds withLater)
                            [ "input:old"; "pending:request"; "stream:later" ]
                            "a later reply follows the pending input"

                        let accepted =
                            receive
                                (ServerFrame.Reply(
                                    "request",
                                    HostReply.Accepted(AdmissionKind.Message, "session", "new", 20L)
                                ))
                                withLater

                        Expect.equal
                            (projectedIds accepted)
                            [ "input:old"; "input:new"; "stream:later" ]
                            "admission replaces the pending identity in its original slot"

                        Expect.equal
                            accepted.conversations["main"].items["input:new"].text
                            "new message"
                            "input text survives"

                    testCase "late admission preserves a retained input already loaded from history"
                    <| fun _ ->
                        for inputState in [ ItemState.Included ] do
                            let initial = seeded "main" "session"

                            let pending, _ =
                                ClientDrafts.beginMessage
                                    initial.selected
                                    "request"
                                    "local draft"
                                    MessageOrigin.Composer
                                    initial

                            let retained =
                                [|
                                    (TestJson.objectValue
                                        [
                                            "id", box ("input:new")
                                            "kind", box ("user")
                                            "label", box ("You")
                                            "text", box ("retained input")
                                            "record", box ("input-record")
                                            "sequence", box (20L)
                                            "state", box (inputState.key)
                                            "availability", box ("exact")
                                        ])
                                |]

                            let loaded = historyPage retained None pending

                            let accepted =
                                receive
                                    (ServerFrame.Reply(
                                        "request",
                                        HostReply.Accepted(AdmissionKind.Message, "session", "new", 20L)
                                    ))
                                    loaded

                            let item = accepted.conversations["main"].items["input:new"]
                            Expect.equal (projectedIds accepted) [ "input:new" ] "late admission leaves one input row"
                            Expect.equal item.text "retained input" "retained text remains authoritative"

                            Expect.equal
                                item.record
                                (Some(RecordId.create "new"))
                                "the stored input's identity remains attached"

                            Expect.equal
                                item.availability
                                (Some ContentAvailability.Exact)
                                "late admission does not downgrade availability"

                            Expect.equal
                                item.recordPosition
                                (Some 20L)
                                "late admission does not remove the record position"

                            Expect.equal item.state inputState "receipt preserves the retained input state"

                    testCase "one history page merges unsorted entries without moving live rows"
                    <| fun _ ->
                        let firstLive = "stream:newer"
                        let secondLive = "stream:older"

                        let live =
                            seeded "main" "session"
                            |> receive (
                                ServerFrame.Event(HostEvent.Delta("session", Some "newer", false, "first shown"))
                            )
                            |> receive (
                                ServerFrame.Event(HostEvent.Delta("session", Some "older", false, "second shown"))
                            )

                        let entries =
                            [|
                                (TestJson.objectValue
                                    [
                                        "id", box (firstLive)
                                        "kind", box ("assistant")
                                        "label", box ("Assistant")
                                        "text", box ("first retained")
                                        "sequence", box (30L)
                                        "state", box ("complete")
                                        "availability", box ("exact")
                                    ])
                                (JsonElement.Parse
                                    """{"id":"input:middle","kind":"user","label":"You","text":"middle","sequence":20,"state":"complete","availability":"exact"}""")
                                (JsonElement.Parse
                                    """{"id":"input:old","kind":"user","label":"You","text":"old","sequence":5,"state":"complete","availability":"exact"}""")
                                (TestJson.objectValue
                                    [
                                        "id", box (secondLive)
                                        "kind", box ("assistant")
                                        "label", box ("Assistant")
                                        "text", box ("second retained")
                                        "sequence", box (10L)
                                        "state", box ("complete")
                                        "availability", box ("exact")
                                    ])
                            |]

                        let merged = historyPage entries None live

                        Expect.equal
                            (projectedIds merged)
                            [ "input:old"; "input:middle"; firstLive; secondLive ]
                            "new history enters by record position while live first-appearance order remains"

                        Expect.equal (projectedIds merged |> List.distinct |> List.length) 4 "duplicate IDs show once"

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
                            [
                                "stream:older:reasoning"
                                "stream:older"
                                "stream:newer:reasoning"
                                "stream:newer"
                            ]
                            "an older page prepends the complete CallObservation in canonical order"
                ]
        ]
