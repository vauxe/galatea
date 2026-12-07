module Galatea.App.ClientReaderStateTests

open System
open System.Text.Json
open Expecto
open Galatea.Protocol
open Galatea.Tui
open Galatea.App.ClientPresentationFixture

let private retainedId (item: ClientItem) =
    let id = item.record.Value
    id.value

let private toolItem id kind sequence state text =
    ({
        id = id
        label = "shell"
        textContent = ClientText.ofString text
        source = ClientItemSource.Record sequence
        state = state
        call = Some "call-1"
        turn = None
        record = Some(RecordId.create ("record:" + id))
        parts = []
        availability = None
        partCount = None
        fullText = Map.empty
        body = ClientItemBody.create kind text
     }
     |> fun item ->
         if kind = ItemKind.Tool then
             ClientViewTestFixture.editTool
                 (fun tool ->
                     { tool with
                         identity = ToolIdentity.ofName "shell"
                     })
                 item
         else
             item)

let private withItem (source: ClientItem) =
    let initial = ClientState.create "/project" "main"

    let view =
        ((initial.conversations["main"]) |> ConversationState.bind ("session"))
        |> ConversationState.updateTimeline (ConversationTimeline.put source)

    { initial with
        conversations = initial.conversations.Add("main", view)
    }

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "the last reader row gives the composer focus only on ordinary navigation"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"
                    let key = initial.readerKey

                    let openConversation =
                        ClientEvent.Act(ClientAction.FocusRegion FocusRegion.Conversation)

                    let act action (state: ClientSnapshot) =
                        ClientTransition.update 0L (ClientEvent.Act action) state |> fst

                    let initial = ClientTransition.update 0L openConversation initial |> fst

                    let entry =
                        {
                            id = "stream"
                            kind = TranscriptKind.UserMessage
                            summary = TranscriptSummary.plain ""
                            text = "one\ntwo\nthree"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = false
                        }

                    let reader = TranscriptState().SetEntries([ entry ]).Layout(30, 4).MoveToStart()

                    let start =
                        ClientTransition.commitPreparedReaders (Map.ofList [ key, reader ]) initial

                    let read action = act (ClientAction.Reader(key, action))

                    for action in [ ReaderAction.Scroll 3; ReaderAction.Page 1; ReaderAction.JumpToLatest ] do
                        let next = start |> read action
                        Expect.isTrue (next.interaction.reader key).Follow "reached the bottom"
                        Expect.equal next.focusOrigin.region FocusRegion.Composer "focus returns to the editor"

                    let down = ReaderAction.MoveCursor(1, false)
                    let middle = start |> read down

                    Expect.equal
                        middle.focusOrigin.region
                        FocusRegion.Conversation
                        "keep reading while above the last text row"

                    let bottom = middle |> read down
                    Expect.isTrue (bottom.interaction.reader key).Follow "the final navigable row precedes the divider"
                    Expect.equal bottom.focusOrigin.region FocusRegion.Composer "plain Down restores composer focus"

                    let selecting =
                        start
                        |> read ReaderAction.ToggleSelection
                        |> read down
                        |> read down
                        |> read (ReaderAction.Page 1)

                    Expect.equal
                        selecting.focusOrigin.region
                        FocusRegion.Conversation
                        "keyboard selection retains focus"

                    Expect.isSome (selecting.interaction.reader key).Selection "keyboard selection survives"

                    let shifted =
                        start |> read (ReaderAction.MoveCursor(1, true)) |> read (ReaderAction.Page 1)

                    Expect.equal
                        shifted.focusOrigin.region
                        FocusRegion.Conversation
                        "a Shift selection keeps focus while scrolling"

                    Expect.isSome (shifted.interaction.reader key).Selection "the Shift selection remains available"

                    let shiftedUp =
                        bottom
                        |> act (ClientAction.FocusRegion FocusRegion.Conversation)
                        |> ClientTransition.commitPreparedReaders (
                            Map.ofList [ key, (bottom.interaction.reader key).Layout(30, 2) ]
                        )
                        |> read (ReaderAction.MoveCursor(-1, true))

                    let selected = (shiftedUp.interaction.reader key).SelectedText
                    Expect.isNonEmpty selected "Shift+Up selects the preceding line"

                    Expect.isFalse
                        (shiftedUp.interaction.reader key).Follow
                        "the selected line is above the bottom viewport"

                    let latest = shiftedUp |> read ReaderAction.JumpToLatest
                    Expect.isTrue (latest.interaction.reader key).Follow "End resumes following the bottom"
                    Expect.equal latest.focusOrigin.region FocusRegion.Conversation "End preserves reader focus"
                    Expect.equal (latest.interaction.reader key).SelectedText selected "End preserves the selection"

                    let covered = shiftedUp |> act (ClientAction.OpenPanel PanelKind.Close)
                    let latestBehindPanel = covered |> read ReaderAction.JumpToLatest
                    Expect.equal latestBehindPanel.panel covered.panel "the panel stays open"
                    Expect.equal latestBehindPanel.focusOrigin covered.focusOrigin "the panel retains focus"

                testCase "collapsing a detail from its expanded body anchors the keyboard cursor on its title"
                <| fun () ->
                    let source =
                        toolItem "detail" ItemKind.Tool 1L ItemState.Returned "one\ntwo\nthree\nfour"

                    let initial = withItem source |> ClientPresentationFixture.initialize 60 20
                    let key = initial.readerKey
                    let toggle = ClientEvent.Act(ClientAction.Reader(key, ReaderAction.ExpandFocused))

                    let update event state =
                        ClientTransition.update 0L event state |> fst

                    let opened = update toggle initial
                    let expanded = opened.interaction.reader key
                    Expect.isTrue (expanded.Entry source.id).Value.expanded "Enter expands the block"

                    let cursor = TranscriptPosition.Text { entryId = source.id; offset = 0 }

                    let navigated =
                        ClientTransition.commitPreparedReaders (Map.ofList [ key, expanded.SetCursor cursor ]) opened

                    let collapsed = update toggle navigated
                    let reader = collapsed.interaction.reader key
                    Expect.isFalse (reader.Entry source.id).Value.expanded "Enter collapses the block"

                    Expect.equal
                        reader.Cursor
                        (Some(TranscriptPosition.Summary { entryId = source.id; offset = 0 }))
                        "cursor returns to the title"
                testCase "a conversation body failure adds a real retry at the reader cursor"
                <| fun () ->
                    let key = ReaderKey.Conversation "main"
                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ConversationState.bind "session" initial.conversations["main"]
                                )
                        }

                    let message =
                        { HistoryResponseFixtures.user "session" "prompt" None 1L "" with
                            body =
                                MessageContent.Input(
                                    InputSource.User,
                                    {
                                        parts = [ HistoryPart.Text "visible preview" ]
                                        part_count = 1
                                        complete = false
                                    },
                                    false
                                )
                        }

                    let update event state = ClientTransition.update 0L event state

                    let loading, _ =
                        update (ClientEvent.Received(ServerFrame.Event(HostEvent.Message message))) initial

                    let read, _ =
                        loading.pending
                        |> Map.toSeq
                        |> Seq.find (fun (_, request) -> request.recordRead.IsSome)

                    let shown (state: ClientSnapshot) =
                        state.interaction.readers[key].Entry("input:prompt").Value.text

                    Expect.equal (shown loading) "visible preview" "loading has no placeholder instruction"

                    let failed, effects =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request read
                                        code = ProblemCode.Unavailable
                                        text = "read failed"
                                    }
                            ))
                            loading

                    Expect.isEmpty effects "a failed body waits for an explicit retry"

                    Expect.isEmpty
                        (ClientState.inputHistory false failed)
                        "a failed preview is never recalled as a complete prompt"

                    let failed, _ =
                        failed
                        |> update (
                            ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Message(
                                        HistoryResponseFixtures.assistant
                                            "session"
                                            "reply"
                                            (Some "prompt")
                                            2L
                                            "answer"
                                            []
                                    )
                                )
                            )
                        )

                    let reader = failed.interaction.readers[key].Layout(80, 10).MoveToStart()
                    Expect.equal (shown failed) "visible preview" "the retry hint stays outside the source"

                    let hint =
                        reader.VisibleRows |> Array.findIndex (fun row -> row.style = ReadFailure)

                    Expect.stringContains reader.VisibleRows[hint].text "Press Enter" "the reader explains how to retry"
                    Expect.isNone (reader.HitTest(10, hint)) "the decorative line has no text hit"

                    let reply =
                        reader.Entries
                        |> List.find (fun entry -> entry.kind = TranscriptKind.AssistantMessage)

                    let copied =
                        reader
                            .BeginSelection({ entryId = "input:prompt"; offset = 0 })
                            .ExtendSelection(
                                {
                                    entryId = reply.id
                                    offset = reply.text.Length
                                }
                            )

                    Expect.equal copied.SelectedText "visible preview\n\nanswer" "cross-message copy excludes the hint"

                    let positioned =
                        ClientTransition.commitReaders (failed.interaction.readers.Add(key, reader)) failed

                    let retrying, effects =
                        update (ClientEvent.Act(ClientAction.Reader(key, ReaderAction.ExpandFocused))) positioned

                    Expect.equal (shown retrying) "visible preview" "the hint clears while retrying"

                    Expect.isFalse
                        (retrying.interaction.readers[key].Rows
                         |> Array.exists (fun row -> row.style = ReadFailure))
                        "the retry clears the decoration"

                    Expect.isTrue
                        (effects
                         |> List.exists (function
                             | ClientEffect.Send(Request.ReadHistory(id,
                                                                     {
                                                                         view = HistoryReadView.RecordText(record,
                                                                                                           RecordField.Text,
                                                                                                           range)
                                                                     })) ->
                                 id <> read && record = RecordId.create "prompt" && range.offset = 0L
                             | _ -> false))
                        "Enter schedules a fresh read for the focused message"

                testCase "popping and closing panels evicts their readers while preserving covered readers"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"
                    let conversation = ReaderKey.Conversation "main"

                    let opened =
                        initial
                        |> PanelRouter.openPanel (PanelPage.Close)
                        |> PanelRouter.openPanel PanelPage.Alerts

                    let parent =
                        ReaderKey.Panel(
                            (fst opened.coveredPanels.Head).scope,
                            "main",
                            PanelKind.Close,
                            Some ReaderSlot.Body
                        )

                    let child =
                        ReaderKey.Panel(opened.panel.Value.scope, "main", PanelKind.Notice, Some ReaderSlot.Body)

                    let cached =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    readers =
                                        Map.ofList
                                            [
                                                parent, TranscriptState()
                                                child, TranscriptState()
                                                conversation, TranscriptState()
                                            ]
                                }
                        }

                    let popped = PanelRouter.pop cached
                    Expect.isFalse (popped.interaction.readers.ContainsKey child) "closed overlay reader is released"
                    Expect.isTrue (popped.interaction.readers.ContainsKey parent) "covered panel still owns its reader"
                    let closed = PanelRouter.showConversation popped

                    Expect.sequenceEqual
                        (Map.keys closed.interaction.readers)
                        [ conversation ]
                        "the conversation reader survives"

                testCase "visiting another Session and returning preserves covered panel reading state"
                <| fun () ->
                    let opened =
                        ClientState.create "/project" "main"
                        |> PanelRouter.openPanel (PanelPage.Close)
                        |> PanelRouter.openPanel PanelPage.Alerts

                    let help =
                        ReaderKey.Panel(
                            (fst opened.coveredPanels.Head).scope,
                            "main",
                            PanelKind.Close,
                            Some ReaderSlot.Body
                        )

                    let notice =
                        ReaderKey.Panel(opened.panel.Value.scope, "main", PanelKind.Notice, Some ReaderSlot.Body)

                    let conversation = ReaderKey.Conversation "other"

                    let entry =
                        {
                            id = "body"
                            kind = TranscriptKind.Notice
                            summary = TranscriptSummary.plain "Notice"
                            text = "alpha\nbeta\ngamma\ndelta"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = true
                        }

                    let reader =
                        TranscriptState()
                            .SetEntries([ entry ])
                            .Layout(20, 1)
                            .Scroll(-1)
                            .BeginSelection({ entryId = entry.id; offset = 0 })
                            .ExtendSelection({ entryId = entry.id; offset = 5 })

                    let cached =
                        { opened with
                            interaction =
                                { opened.interaction with
                                    readers =
                                        Map.ofList
                                            [ help, TranscriptState(); notice, reader; conversation, TranscriptState() ]
                                }
                        }

                    let away, _ =
                        ClientActions.actVisitSession "other" (SessionDestination.Panel PanelKind.Close) cached

                    Expect.equal
                        (away.panel |> Option.map _.owner)
                        (Some "other")
                        "destination opened in the other Session"

                    Expect.equal
                        away.interaction.readers[notice].Selection
                        reader.Selection
                        "covered selection survived"

                    Expect.isTrue
                        (away.interaction.readers.ContainsKey conversation)
                        "target conversation reader survived"

                    let visited =
                        ReaderKey.Panel(away.panel.Value.scope, "other", PanelKind.Close, Some ReaderSlot.Body)

                    let away =
                        { away with
                            interaction =
                                { away.interaction with
                                    readers = away.interaction.readers.Add(visited, TranscriptState())
                                }
                        }

                    let returned, _ = ClientState.closePanel away
                    Expect.equal (returned.panel |> Option.map _.owner) (Some "main") "returned to the original Session"
                    let restored = returned.interaction.readers[notice]
                    Expect.equal restored.Top reader.Top "restored scroll position"
                    Expect.equal restored.SelectedText "alpha" "restored selection"
                    Expect.isTrue (returned.interaction.readers.ContainsKey help) "the deeper covered reader survived"
                    Expect.isFalse (returned.interaction.readers.ContainsKey visited) "the closed reader was evicted"

                testCase "conversation metadata preserves unchanged reader projections"
                <| fun () ->
                    let populated =
                        withItem (toolItem "reply" ItemKind.Assistant 1L ItemState.Complete "retained text")

                    let populated =
                        { populated with
                            conversations = populated.conversations.Add("other", populated.conversations["main"])
                        }

                    let before = ClientPresentationFixture.initialize 80 24 populated

                    let other = before.conversations["other"]

                    let changed =
                        { before with
                            conversations =
                                before.conversations.Add(
                                    "other",
                                    { other with
                                        gitBranchCache =
                                            Some
                                                {
                                                    directory = other.Workdir(before.sessions)
                                                    session = other.session
                                                    branch = Some "topic"
                                                }
                                    }
                                )
                        }

                    let after = ClientPresentationFixture.refresh before 80 24 changed

                    Expect.isTrue
                        (obj.ReferenceEquals(before.interaction.readers, after.interaction.readers))
                        "metadata does not replace reader identities or their layout state"

                    Expect.isTrue
                        (obj.ReferenceEquals(changed.conversations, after.conversations))
                        "reconciliation preserves an already committed map when no reveal clears"

                testCase "the compaction seam uses the retained position independently of the body"
                <| fun () ->
                    let text = "Retained notes with no position header."

                    let state =
                        toolItem "summary" ItemKind.Summary 12L ItemState.Complete text
                        |> withItem
                        |> ClientPresentationFixture.initialize 80 24

                    let entry =
                        state.interaction.readers[ReaderKey.Conversation "main"].Entry("summary")
                        |> Option.get

                    Expect.equal entry.kind TranscriptKind.Compacted "summaries appear as seams"
                    Expect.equal entry.label "Context compacted · through #12" "the label uses the record position"
                    Expect.equal entry.text text "the source text stays literal"

                testCase "a stream delta does not rebuild retained history"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"

                    let items =
                        [
                            for index in 1..20000 ->
                                let id = $"input:{index}"

                                toolItem id ItemKind.User (int64 index) ItemState.Admitted "prompt"
                        ]

                    let seeded = ClientConversations.mergeHistory "main" items initial

                    let delta text state =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("main", Some "turn", false, text))))
                            state
                        |> fst

                    let streamed = seeded |> delta "a" |> delta "b"

                    let before = GC.GetAllocatedBytesForCurrentThread()
                    let streamed = streamed |> delta "c" |> ClientState.conversation
                    let allocated = GC.GetAllocatedBytesForCurrentThread() - before

                    Expect.isLessThan
                        allocated
                        (256L * 1024L)
                        "a delta updates the transcript and Director without scanning all items"

                    Expect.equal
                        (ClientText.materialize streamed.items["stream:turn"].textContent)
                        "abc"
                        "the delta text"

                    Expect.isTrue
                        (obj.ReferenceEquals(
                            streamed.items["input:3"],
                            (ClientState.conversation seeded).items["input:3"]
                        ))
                        "other items retain their identity"

                testCase "record reads use explicit identity and never interpret display ids"
                <| fun () ->
                    for identity in [ None; Some "native:record:opaque" ] do
                        let source =
                            { toolItem "stream:looks-like-a-record" ItemKind.Assistant 1L ItemState.Complete "preview" with
                                record = identity |> Option.map RecordId.create
                                availability = Some ContentAvailability.Chunked
                            }

                        let loaded, effects =
                            ClientTransition.update
                                0L
                                (ClientEvent.Act(ClientAction.LoadRecordText(source.id, RecordField.Text)))
                                (withItem source)

                        match identity with
                        | None ->
                            Expect.isEmpty effects "missing provenance cannot produce a read"
                            Expect.isEmpty loaded.pending "no request is fabricated from a display key"
                            Expect.isSome loaded.notice "missing provenance is explained"
                        | Some expected ->
                            let actual =
                                effects
                                |> List.pick (function
                                    | ClientEffect.Send(Request.ReadHistory(_,
                                                                            {
                                                                                view = HistoryReadView.RecordText(record,
                                                                                                                  _,
                                                                                                                  _)
                                                                            })) -> Some record
                                    | _ -> None)

                            Expect.equal actual (RecordId.create expected) "the wire uses retained identity"
                            let pending = loaded.pending |> Map.toSeq |> Seq.exactlyOne |> snd

                            Expect.equal
                                (pending.recordRead |> Option.map _.source.entry)
                                (Some source.id)
                                "display identity stays in pending state"

                        let copying, copyEffects =
                            ClientTransition.update
                                0L
                                (ClientEvent.Act(ClientAction.CopyItem(source.id, CopyContent.Record RecordField.Text)))
                                (withItem source)

                        if identity.IsNone then
                            Expect.isEmpty copyEffects "missing provenance cannot trigger deferred copy"
                            Expect.isNone copying.pendingCopy "no unresolved copy is left behind"
                testCase "tool projection uses the host summary even after its label changes"
                <| fun () ->
                    let raw =
                        """{"text":"body","byte_length":4,"file_byte_length":4,"offset":0,"end_offset":4,"available":true,"text_truncated":false}"""

                    let source =
                        ({ toolItem "opaque-tool" ItemKind.Tool 1L ItemState.Returned raw with
                            call = None
                            availability = Some ContentAvailability.Exact
                         }
                         |> ClientViewTestFixture.editTool (fun tool ->
                             { tool with
                                 identity = ToolIdentity.ofName "open"
                             })
                         |> ClientViewTestFixture.editTool (fun tool ->
                             { tool with
                                 arguments = Some """{"path":"src/A.fs"}"""
                             })
                         |> ClientViewTestFixture.withToolSummary (
                             Some
                                 {
                                     action = "Read"
                                     subject = Some "src/A.fs"
                                     outcome = None
                                 }
                         ))

                    let project item =
                        let state = withItem item |> ClientPresentationFixture.initialize 120 40

                        state.interaction.readers[ReaderKey.Conversation "main"].Entries
                        |> List.find (fun entry -> entry.id = item.id)

                    let expected = project source

                    let renamed =
                        project
                            { source with
                                label = "translated · shell · failed"
                            }

                    Expect.equal renamed.summary expected.summary "display labels do not change the summary"
                    Expect.equal renamed.text expected.text "body formatting does not depend on the label"
                    Expect.equal renamed.label "Read · src/A.fs" "the host summary supplies the header"

                    let legacy =
                        project (
                            { source with label = "open" }
                            |> ClientViewTestFixture.editTool (fun tool -> { tool with summary = None })
                            |> ClientViewTestFixture.editTool (fun tool ->
                                { tool with
                                    identity = ToolIdentity.Unspecified
                                })
                        )

                    Expect.equal legacy.label "open" "a legacy label stays plain text"
                    Expect.stringContains legacy.text "Byte length: 4" "the generic formatter does not need the tool"
                testCase "history navigation preserves record and display coordinates separately"
                <| fun () ->
                    let source =
                        { toolItem "stream:display:part" ItemKind.Assistant 1L ItemState.Complete "retained" with
                            record = Some(RecordId.create "native:record:opaque")
                        }

                    let target = HistoryTarget.displayed source.record.Value source.id

                    let loading, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.LoadHistory(None, Some target)))
                            (withItem source)

                    let request, around =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id,
                                                                    {
                                                                        view = HistoryReadView.Conversation query
                                                                    })) -> Some(id, query.around)
                            | _ -> None)

                    Expect.equal around source.record "backend receives the record identity unchanged"

                    Expect.equal
                        loading.conversations["main"].reveal
                        (Some target)
                        "display selection keeps its own coordinate"

                    let completed, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    request,
                                    HostReply.History("session", HistoryResponseFixtures.page [] [] None)
                                )
                            ))
                            loading

                    Expect.isNone
                        completed.conversations["main"].reveal
                        "the matching display entry is revealed after the read"

                testCase "search reveal reads a folded chunked detail and return restores its fold"
                <| fun () ->
                    for kind in [ ItemKind.Tool; ItemKind.Reasoning ] do
                        let source =
                            toolItem "detail" kind 1L ItemState.Complete "first thought\nNeedle in the body\nlast line"
                            |> ClientItem.setFieldAvailability
                                (if kind = ItemKind.Tool then
                                     RecordField.Text
                                 else
                                     RecordField.Reasoning)
                                ContentAvailability.Chunked

                        let source, expectedFields =
                            if kind = ItemKind.Tool then
                                ClientViewTestFixture.withToolDiff (Some { text = "+preview"; complete = false }) source,
                                [ RecordField.Text; RecordField.Diff ]
                            else
                                source, [ RecordField.Reasoning ]

                        let recordReads effects =
                            effects
                            |> List.choose (function
                                | ClientEffect.Send(Request.ReadHistory(id,
                                                                        {
                                                                            view = HistoryReadView.RecordText(record,
                                                                                                              field,
                                                                                                              range)
                                                                        })) -> Some(id, record, field, range.offset)
                                | _ -> None)

                        let step event state = ClientTransition.update 0L event state

                        let act action state =
                            step (ClientEvent.Act action) state |> fst

                        let reader (state: ClientSnapshot) =
                            (state.interaction.reader state.readerKey).Layout(80, 24)

                        let search =
                            withItem source
                            |> ClientPresentationFixture.initialize 80 24
                            |> act (ClientAction.OpenPanel PanelKind.Search)

                        let search =
                            act
                                (ClientAction.PanelMessage(
                                    search.panel.Value.scope,
                                    PanelMsg.Search(SearchMsg.Edit(Galatea.Terminal.TextEditor "needle"))
                                ))
                                search

                        Expect.isFalse (reader search).Entries.Head.expanded "detail starts folded"

                        let target = HistoryTarget.displayed source.record.Value source.id

                        let loading, effects =
                            step (ClientEvent.Act(ClientAction.RevealSearchResult target)) search

                        Expect.isEmpty (recordReads effects) "the detail stays folded during the history request"

                        let request =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.ReadHistory(id, _)) -> Some id
                                | _ -> None)

                        let revealed, effects =
                            step
                                (ClientEvent.Received(
                                    ServerFrame.Reply(
                                        request,
                                        HostReply.History("session", HistoryResponseFixtures.page [] [] None)
                                    )
                                ))
                                loading

                        let reads = recordReads effects
                        Expect.equal (reads |> List.map (fun (_, _, field, _) -> field)) expectedFields "missing fields"

                        for id, record, _, offset in reads do
                            Expect.equal record source.record.Value "read targets the revealed record"
                            Expect.equal offset 0L "read starts at the beginning"

                            match revealed.pending[id].context with
                            | RequestContext.ConversationBody entry ->
                                Expect.equal entry source.id "background body read"
                            | _ -> failtest "expected a background body read"

                        let shown = reader revealed
                        Expect.isTrue (shown.Entry source.id).Value.expanded "search opens the matching block"
                        Expect.equal shown.SelectedText "Needle" "the displayed match is selected"

                        let returned = act ClientAction.ReturnToSearch revealed
                        Expect.isFalse (reader returned).Entries.Head.expanded "return restores the original fold"
                        Expect.equal (returned.panel |> Option.map _.name) (Some PanelKind.Search) "Search is restored"

                testCase "reader preparation keeps reserved-looking conversation names separate"
                <| fun () ->
                    let initial = ClientState.create "/project" "welcome"
                    let message = toolItem "message" ItemKind.User 1L ItemState.Complete "saved message"

                    let owner =
                        ({ initial.conversations["welcome"] with
                            timeline = ConversationTimeline.put message ConversationTimeline.Empty
                         }
                         |> ConversationState.bind ("welcome"))

                    let initial =
                        { initial with
                            conversations = initial.conversations.Add("welcome", owner)
                        }

                    let state = ClientPresentationFixture.initialize 120 40 initial

                    let conversation = state.interaction.readers[ReaderKey.Conversation "welcome"]
                    Expect.isSome (conversation.Entry "message") "real conversation retains its message"
                    let panelKey = ReaderKey.Panel(PanelId 0L, "welcome", PanelKind.Close, None)
                    let otherKey = ReaderKey.Conversation "welcome:reader"

                    let state =
                        state
                        |> ClientTransition.commitPreparedReaders (
                            Map.ofList [ panelKey, conversation; otherKey, TranscriptState() ]
                        )

                    Expect.isSome
                        (state.interaction.readers[panelKey].Entry "message")
                        "panel ownership survives a similar conversation ID"

                    Expect.isNone
                        (state.interaction.readers[otherKey].Entry "message")
                        "conversation ownership does not consume the panel reader"

                testCase "output display and copy reject malformed boundaries without losing the source"
                <| fun () ->
                    let original = toolItem "output" ItemKind.Context 1L ItemState.Complete "prefix:out"
                    let initial = ClientState.create "/project" "main"

                    for offset, length, expected in
                        [
                            Some 7, Some 3, Some "out"
                            Some 0, Some 0, Some ""
                            None, None, None
                            Some -1, Some 3, None
                            Some 7, Some 4, None
                            Some Int32.MaxValue, Some 3, None
                        ] do
                        let item =
                            (original
                             |> fun item ->
                                 { item with
                                     body =
                                         ClientItemBody.CapturedShell(
                                             ShellMetadata.Retained(
                                                 Option.map2 (fun offset length -> offset, length) offset length
                                             )
                                         )
                                 })

                        let state =
                            { initial with
                                conversations =
                                    initial.conversations.Add(
                                        "main",
                                        { initial.conversations["main"] with
                                            timeline = ConversationTimeline.put item ConversationTimeline.Empty
                                        }
                                    )
                            }

                        let next, effects =
                            (ClientTransition.update 0L)
                                (ClientEvent.Act(ClientAction.CopyItem(item.id, CopyContent.ShellOutput)))
                                state

                        Expect.equal next.conversations["main"].items[item.id] item "source stays intact"

                        Expect.equal
                            (ClientItem.displayText "Unavailable" item)
                            (Option.defaultValue "Unavailable" expected)
                            "display follows the same boundary contract"

                        match expected with
                        | Some text ->
                            Expect.equal effects [ ClientEffect.Copy("main", text) ] "copy uses the exact output span"
                        | None ->
                            Expect.isEmpty effects "malformed coordinates cannot produce a clipboard effect"
                            Expect.isSome next.notice "copy failure is explicit"
                testCase "record text rejects missing fields, wrong types and duplicates"
                <| fun () ->
                    let record =
                        """{"record":"entry","field":{"kind":"text"},"range_start":0,"range_end":3,"total_bytes":3,"complete":true,"text":"abc"}"""

                    let mutations json required decode =
                        let parse text =
                            use document = JsonDocument.Parse(text: string)
                            decode document.RootElement

                        Expect.isOk (parse json) "valid response"

                        for name in required do
                            let node = (System.Text.Json.Nodes.JsonNode.Parse(json) |> nonNull).AsObject()
                            node.Remove name |> ignore
                            Expect.isError (parse (node.ToJsonString())) ("missing " + name)

                            for invalid in [ "null"; "[]"; "{}" ] do
                                let node = (System.Text.Json.Nodes.JsonNode.Parse(json) |> nonNull).AsObject()
                                node[name] <- System.Text.Json.Nodes.JsonNode.Parse invalid
                                Expect.isError (parse (node.ToJsonString())) ("invalid " + name)

                        Expect.isError
                            (parse (json.Replace("\"range_start\":0", "\"range_start\":0,\"range_start\":0")))
                            "duplicate field"

                    mutations
                        record
                        [
                            "record"
                            "field"
                            "range_start"
                            "range_end"
                            "total_bytes"
                            "complete"
                            "text"
                        ]
                        ((TestJson.decode ProtocolCodecs.recordTextSlice) >> Result.map ignore)

                    use empty =
                        JsonDocument.Parse
                            """{"record":"entry","field":{"kind":"text"},"range_start":0,"range_end":0,"total_bytes":0,"complete":true,"text":""}"""

                    Expect.isOk
                        ((TestJson.decode ProtocolCodecs.recordTextSlice) empty.RootElement)
                        "explicit empty text is valid"
                testCase "malformed text completion preserves the source and retires copy intent"
                <| fun () ->
                    let item =
                        { toolItem "entry" ItemKind.Assistant 1L ItemState.Complete "visible preview" with
                            availability = Some ContentAvailability.Chunked
                        }

                    let initial = ClientState.create "/project" "main"

                    let state =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ({ initial.conversations["main"] with
                                        timeline = ConversationTimeline.put item ConversationTimeline.Empty
                                     }
                                     |> ConversationState.bind ("session"))
                                )
                        }

                    let loading, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text)))
                            state

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send request -> Some(Request.id request)
                            | _ -> None)

                    let malformed =
                        TestJson.element (
                            TestJson.objectValue
                                [
                                    "record", box (retainedId item)
                                    "field", box (TestJson.objectValue [ "kind", box "text" ])
                                    "complete", box (true)
                                ]
                        )

                    let rejected, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(HistoryResponseFixtures.notification "session" (id, malformed)))
                            loading

                    Expect.equal
                        rejected.conversations["main"].items[item.id]
                        item
                        "source and completeness are unchanged"

                    Expect.isNone rejected.pendingCopy "malformed completion cannot leave a copy action armed"
                    Expect.isEmpty effects "nothing is copied"
                    Expect.isFalse (rejected.pending.ContainsKey id) "failed request is retired"
                    Expect.isNonEmpty (ClientState.noticeDetails rejected) "failure remains visible"
                testCase "append ancestry distinguishes shared revisions from equal text replacements"
                <| fun _ ->
                    let first = ClientText.append "first" (ClientText.ofString "")
                    let second = first |> ClientText.append "中" |> ClientText.append "last"
                    Expect.equal (ClientText.tryAppended first second) (Some "中last") "only new segments are read"
                    Expect.equal (ClientText.tryAppended second first) None "a shorter revision is not an append"

                    Expect.equal
                        (ClientText.tryAppended first (ClientText.ofString "firstlast"))
                        None
                        "replacement has no ancestry"

                    for content in [ first; second ] do
                        match content with
                        | ClientText.Segmented(_, _, text) ->
                            Expect.isFalse text.IsValueCreated "proving ancestry does not flatten source"
                        | _ -> failtest "expected segmented source"

                    let original = ClientText.ofString "base"

                    Expect.equal
                        (ClientText.tryAppended original (ClientText.append "tail" original))
                        (Some "tail")
                        "complete source can start a stream"
                testCase "diagnostics follow the focused part and hide already loaded controls"
                <| fun () ->
                    let field = RecordField.part 1

                    let item =
                        { toolItem "entry" ItemKind.Assistant 1L ItemState.Complete "preview" with
                            parts = [ HistoryPart.Text "first"; HistoryPart.Text "second preview" ]
                            fullText = Map.ofList [ field, "second exact" ]
                        }

                    let inspection =
                        { ItemInspectionState.empty with
                            itemId = item.id
                            selectedPartIndex = Some 0
                        }

                    let state =
                        withItem item
                        |> PanelRouter.openPanel (PanelPage.Item(ItemPanelState.init ItemMode.Diagnostics inspection))
                        |> ClientPanelTestFixture.resolveFocused

                    let parts = state.panel.Value.ControlKey "parts"

                    let focused =
                        ClientTransition.commitTerminal
                            { state.interaction.terminal with
                                FocusedKey = parts
                            }
                            state

                    let before, _ = ClientPanelTestFixture.frame 120 64 ignore focused
                    Expect.stringContains before "Load exact part text" "unloaded part offers a read"

                    let selected, effects = ClientPanelTestFixture.routeFocused "Down" focused
                    Expect.isEmpty effects "moving focus does not request text"

                    match selected.panel.Value.state with
                    | PanelPage.Item local ->
                        Expect.equal local.inspection.selectedPartIndex (Some 1) "focus selects the part"
                    | _ -> failtest "Expected Diagnostics"

                    let after, _ = ClientPanelTestFixture.frame 120 64 ignore selected
                    Expect.isFalse (after.Contains "Load exact part text") "the full part is loaded"
                    Expect.stringContains after "Copy exact part text" "the loaded part remains copyable"

                testCase "diagnostics shows byte progress only on the exact field being loaded"
                <| fun () ->
                    let item =
                        toolItem "entry" ItemKind.Tool 1L ItemState.Complete "preview"
                        |> ClientViewTestFixture.editTool (fun tool -> { tool with arguments = Some "preview" })

                    let inspection =
                        { ItemInspectionState.empty with
                            itemId = item.id
                        }

                    let state =
                        withItem item
                        |> PanelRouter.openPanel (PanelPage.Item(ItemPanelState.init ItemMode.Diagnostics inspection))

                    let screen state =
                        ClientPanelTestFixture.frame 120 64 ignore state |> fst

                    Expect.stringContains (screen state) "Load exact arguments" "available action"

                    let loading, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.LoadRecordText(item.id, RecordField.Arguments)))
                            state

                    Expect.stringContains (screen loading) "Loading…" "read started"
                    Expect.isFalse ((screen loading).Contains "Load exact arguments") "duplicate control removed"
                    Expect.stringContains (screen loading) "Copy exact arguments" "independent action retained"

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send request -> Some(Request.id request)
                            | _ -> None)

                    let partial, _ =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History(
                                        "session",
                                        HistoryReply.RecordText
                                            {
                                                record = item.record.Value
                                                field = RecordField.Arguments
                                                range_start = 0L
                                                range_end = 4L
                                                total_bytes = 8L
                                                complete = false
                                                text = "part"
                                            }
                                    )
                                )
                            ))
                            loading

                    Expect.stringContains (screen partial) "Loading… 4 bytes" "received bytes"

                testCase "retained record text accumulates immutable chunks until completion"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let item = toolItem "entry" ItemKind.Assistant 1L ItemState.Complete "preview"

                    let state =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ({ initial.conversations["main"] with
                                        timeline = ConversationTimeline.put item ConversationTimeline.Empty
                                     }
                                     |> ConversationState.bind ("session"))
                                )
                        }

                    let loading, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.LoadRecordText(item.id, RecordField.Text)))
                            state

                    let firstText, secondText = "中文", String.replicate 16384 "x"
                    let firstBytes = int64 (System.Text.Encoding.UTF8.GetByteCount firstText)
                    let total = firstBytes + int64 secondText.Length

                    let answer start finish complete text (state: ClientSnapshot) =
                        let request =
                            state.pending
                            |> Map.toSeq
                            |> Seq.find (fun (_, pending) -> pending.recordRead.IsSome)
                            |> fst

                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification
                                    "session"
                                    (request,
                                     TestJson.element (
                                         TestJson.objectValue
                                             [
                                                 "record", box (retainedId item)
                                                 "field", box (TestJson.objectValue [ "kind", box "text" ])
                                                 "range_start", box (start)
                                                 "range_end", box (finish)
                                                 "total_bytes", box (total)
                                                 "complete", box (complete)
                                                 "text", box (text)
                                             ]
                                     ))
                            ))
                            state
                        |> fst

                    let partial = answer 0L firstBytes false firstText loading

                    let accumulated =
                        partial.recordProgress["main", item.retained.Value, RecordField.Text].text

                    match accumulated with
                    | ClientText.Segmented(_, _, text) ->
                        Expect.isFalse text.IsValueCreated "partial responses stay segmented"
                    | _ -> failtest "expected retained segments"

                    let completed = answer firstBytes total true secondText partial
                    Expect.isEmpty completed.recordProgress "completion retires progress"

                    Expect.equal
                        completed.conversations["main"].items[item.id].fullText[RecordField.Text]
                        (firstText + secondText)
                        "full text preserves chunk order and Unicode"

                    Expect.equal (ClientText.materialize accumulated) firstText "older progress is immutable"

                testCase "copy after returning to a Session restarts an invalidated continuation"
                <| fun () ->
                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ConversationState.bind "session" initial.conversations["main"]
                                )
                        }

                    let message =
                        { HistoryResponseFixtures.assistant "session" "reply" None 1L "" [] with
                            body =
                                MessageContent.Assistant(
                                    {
                                        parts = [ HistoryPart.Text "preview" ]
                                        part_count = 1
                                        complete = false
                                    },
                                    None,
                                    []
                                )
                        }

                    let update = ClientTransition.update 0L
                    let act action = update (ClientEvent.Act action)

                    let request effects =
                        effects
                        |> List.choose (function
                            | ClientEffect.Send(Request.ReadHistory(id,
                                                                    {
                                                                        view = HistoryReadView.RecordText(_, _, range)
                                                                    })) -> Some(id, range.offset)
                            | _ -> None)
                        |> List.exactlyOne

                    let reply id start finish text state =
                        update
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History(
                                        "session",
                                        HistoryReply.RecordText
                                            {
                                                record = RecordId.create "reply"
                                                field = RecordField.Text
                                                range_start = start
                                                range_end = finish
                                                total_bytes = 8L
                                                complete = finish = 8L
                                                text = text
                                            }
                                    )
                                )
                            ))
                            state

                    let loading, effects =
                        update (ClientEvent.Received(ServerFrame.Event(HostEvent.Message message))) initial

                    let first, _ = request effects
                    let partial, effects = reply first 0L 4L "part" loading
                    let stale, offset = request effects
                    Expect.equal offset 4L "the original automatic read has a second page in flight"

                    let away, _ = act (ClientAction.SelectSession "other") partial
                    Expect.isFalse away.pending[stale].current "leaving invalidates the in-flight page"
                    Expect.isEmpty away.recordProgress "leaving discards the original prefix"

                    let returned, _ = act (ClientAction.SelectSession "session") away
                    let copying, effects = act ClientAction.CopyLatest returned
                    let restarted, offset = request effects
                    Expect.notEqual restarted stale "copy owns a new request"
                    Expect.equal offset 0L "copy restarts from the first byte"
                    Expect.isSome copying.pendingCopy "copy waits on the new request"

                    let copying, effects = reply restarted 0L 4L "full" copying
                    let continuation, _ = request effects

                    let afterStale, effects = reply stale 4L 8L " old" copying
                    Expect.isEmpty effects "the old response has no visible effect"
                    Expect.equal afterStale.pendingCopy copying.pendingCopy "the old response leaves copy pending"
                    Expect.equal afterStale.recordProgress copying.recordProgress "the new prefix survives the old page"

                    let completed, effects = reply continuation 4L 8L "text" afterStale
                    Expect.equal effects [ ClientEffect.Copy("main", "fulltext") ] "copy emits the exact full reply"

                    Expect.equal
                        (completed.feedback.progress |> Option.map _.text)
                        (Some "Copying...")
                        "clipboard admission replaces the loading hint"

                    Expect.isNone completed.pendingCopy "the read continuation is retired"
                    Expect.isSome completed.interaction.clipboardPending "the clipboard owns the completed copy"

                testCase "malformed retained slices fail without copying or requesting another chunk"
                <| fun () ->
                    let item =
                        { toolItem "reply" ItemKind.Assistant 1L ItemState.Complete "preview" with
                            availability = Some ContentAvailability.Chunked
                        }

                    let copy =
                        ClientEvent.Act(ClientAction.CopyItem(item.id, CopyContent.Record RecordField.Text))

                    let request effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.ReadHistory(id,
                                                                    {
                                                                        view = HistoryReadView.RecordText(_, _, range)
                                                                    })) -> Some(id, range.offset)
                            | _ -> None)

                    let answer id start finish total complete text =
                        ClientTransition.update
                            0L
                            (ClientEvent.Received(
                                ServerFrame.Reply(
                                    id,
                                    HostReply.History(
                                        "session",
                                        HistoryReply.RecordText
                                            {
                                                record = item.record.Value
                                                field = RecordField.Text
                                                range_start = start
                                                range_end = finish
                                                total_bytes = total
                                                complete = complete
                                                text = text
                                            }
                                    )
                                )
                            ))

                    let copying, effects = ClientTransition.update 0L copy (withItem item)
                    let partial, effects = answer (fst (request effects)) 0L 3L 8L false "abc" copying
                    let id, offset = request effects
                    Expect.equal offset 3L "the next chunk starts after the valid prefix"

                    for finish, total, complete, text in
                        [
                            2L, 8L, false, "x"
                            4L, 3L, false, "x"
                            3L, 8L, false, ""
                            4L, 8L, true, "x"
                            4L, 4L, true, "x"
                            4L, 4L, true, "界"
                            4L, 4L, false, "x"
                        ] do
                        let rejected, effects = answer id offset finish total complete text partial
                        Expect.isEmpty effects "a malformed range cannot be copied or continued"
                        Expect.isNone rejected.pendingCopy "failure retires the copy"
                        Expect.isEmpty rejected.recordProgress "failure discards accumulated chunks"
                        Expect.equal rejected.conversations["main"].items[item.id] item "the preview remains in place"
                        Expect.isSome rejected.notice "the read failure is visible"
                        let _, retry = ClientTransition.update 0L copy rejected
                        Expect.equal (snd (request retry)) 0L "an explicit retry restarts the read"

                testCase "generated panel source replacement is committed before reuse"
                <| fun () ->
                    let mutable current = ClientState.create "/project" "main"

                    current <-
                        { current with
                            panelStack =
                                PanelStack.show (
                                    (ClientPanel.create (PanelId 0L) current.selected PanelPage.Alerts),
                                    []
                                )
                        }

                    let panels =
                        {
                            dispatch = ignore
                            palette = TerminalTheme.createForBackground None
                        }

                    let prepare text =
                        current <-
                            { current with
                                feedback =
                                    ClientFeedback.report
                                        (FeedbackOwner.Local("test", ClientOperation.Notice))
                                        text
                                        (Some "main")
                                        text
                                        ClientFeedback.empty
                            }

                        let prepared =
                            PanelView.prepare panels.dispatch panels.palette None current current.panel.Value 80 24

                        current <- ClientTransition.commitPreparedReaders prepared.readers current

                    let recovered =
                        {
                            surface = ActiveSurface.Session "main"
                            editor = Galatea.Terminal.TextEditor("same text")
                            attachments = []
                            admission = AdmissionState.Unknown
                        }

                    current <-
                        { current with
                            drafts =
                                Map.ofList
                                    [
                                        "one", PromptDraft.Recovered recovered
                                        "two", PromptDraft.Recovered recovered
                                    ]
                        }

                    prepare "original"

                    Expect.isTrue
                        (current.interaction.readers.ContainsKey(
                            ReaderKey.Panel(
                                current.panel.Value.scope,
                                "main",
                                PanelKind.Notice,
                                Some(ReaderSlot.Recovered "one")
                            )
                        ))
                        "first recovered message has its own reader"

                    Expect.isTrue
                        (current.interaction.readers.ContainsKey(
                            ReaderKey.Panel(
                                current.panel.Value.scope,
                                "main",
                                PanelKind.Notice,
                                Some(ReaderSlot.Recovered "two")
                            )
                        ))
                        "equal second message has an independent reader"

                    let key =
                        ReaderKey.Panel(current.panel.Value.scope, "main", PanelKind.Notice, Some ReaderSlot.Summary)

                    let reader = current.interaction.readers[key]

                    let selected =
                        reader
                            .BeginSelection(
                                {
                                    entryId = reader.Entries.Head.id
                                    offset = 0
                                }
                            )
                            .ExtendSelection(
                                {
                                    entryId = reader.Entries.Head.id
                                    offset = 3
                                }
                            )

                    current <-
                        { current with
                            interaction =
                                { current.interaction with
                                    readers = current.interaction.readers.Add(key, selected)
                                }
                        }

                    prepare "replacement"
                    Expect.isNone current.interaction.readers[key].Selection "replacement clears saved selection"
                    prepare "original"

                    Expect.isNone
                        current.interaction.readers[key].Selection
                        "restoring content does not resurrect selection"
                testCase "confirmed explicit copy clears its selection without moving the reader"
                <| fun _ ->
                    let entry =
                        {
                            id = "message"
                            kind = TranscriptKind.Message
                            summary = TranscriptSummary.plain ("Agent")
                            text = "0123456789abcdefghijklmnop\nsecond line\nthird line\nfourth line"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = true
                        }

                    let selected =
                        TranscriptState()
                            .SetEntries([ entry ])
                            .Layout(12, 2)
                            .Scroll(2)
                            .ScrollHorizontal(3)
                            .BeginSelection({ entryId = entry.id; offset = 10 })
                            .ExtendSelection({ entryId = entry.id; offset = 13 })

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers = initial.interaction.readers.Add((ReaderKey.Conversation "main"), selected)
                                }
                        }

                    let copying, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopySelection(ReaderKey.Conversation "main")))
                            initial

                    let snapshot =
                        match effects with
                        | [ ClientEffect.CopySelection((ReaderKey.Conversation "main"), snapshot) ] -> snapshot
                        | _ -> failtestf "Expected one explicit selection copy, got %O" effects

                    Expect.equal snapshot.SelectedText "abc" "the copy carries the selected source text"

                    Expect.equal
                        copying.interaction.readers[(ReaderKey.Conversation "main")].Selection
                        selected.Selection
                        "copy remains pending"

                    let copied, followup =
                        (ClientTransition.update 0L)
                            (ClientEvent.ClipboardFinished(
                                copying.interaction.clipboardPending.Value.operation,
                                "main",
                                Ok ClipboardDelivery.Terminal
                            ))
                            copying

                    Expect.isEmpty followup "clipboard confirmation has no further effect"
                    let reader = copied.interaction.readers[(ReaderKey.Conversation "main")]
                    Expect.isNone reader.Selection "successful clipboard confirmation clears the copied selection"
                    Expect.equal reader.Cursor selected.Cursor "confirmation keeps the reading cursor"
                    Expect.equal reader.Top selected.Top "confirmation keeps the vertical position"

                    Expect.equal
                        reader.HorizontalOffset
                        selected.HorizontalOffset
                        "confirmation keeps horizontal position"

                    Expect.equal reader.Follow selected.Follow "confirmation keeps follow mode"
                testCase "late copy confirmation cannot clear a new selection at the same source range"
                <| fun _ ->
                    let entry =
                        {
                            id = "message"
                            kind = TranscriptKind.Message
                            summary = TranscriptSummary.plain ("Agent")
                            text = "repeat repeat"
                            readFailed = false
                            state = ItemState.Complete
                            complete = true
                            expanded = true
                        }

                    let position offset = { entryId = entry.id; offset = offset }

                    let selected =
                        TranscriptState()
                            .SetEntries([ entry ])
                            .Layout(20, 3)
                            .BeginSelection(position 0)
                            .ExtendSelection(position 6)

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            interaction =
                                { initial.interaction with
                                    readers = initial.interaction.readers.Add((ReaderKey.Conversation "main"), selected)
                                }
                        }

                    let copying, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopySelection(ReaderKey.Conversation "main")))
                            initial

                    let snapshot =
                        match effects with
                        | [ ClientEffect.CopySelection((ReaderKey.Conversation "main"), snapshot) ] -> snapshot
                        | _ -> failtestf "Expected one explicit selection copy, got %O" effects

                    let reselected =
                        selected.ClearSelection().BeginSelection(position 0).ExtendSelection(position 6)

                    Expect.equal
                        reselected.Selection
                        snapshot.Selection
                        "new selection uses the same source coordinates"

                    Expect.equal reselected.SelectedText snapshot.SelectedText "new selection uses the same text"

                    let current =
                        { copying with
                            interaction =
                                { copying.interaction with
                                    readers =
                                        copying.interaction.readers.Add((ReaderKey.Conversation "main"), reselected)
                                }
                        }

                    let afterLateCopy, followup =
                        (ClientTransition.update 0L)
                            (ClientEvent.ClipboardFinished(
                                copying.interaction.clipboardPending.Value.operation,
                                "main",
                                Ok ClipboardDelivery.Terminal
                            ))
                            current

                    Expect.isEmpty followup "late confirmation has no further effect"

                    Expect.equal
                        afterLateCopy.interaction.readers[(ReaderKey.Conversation "main")].Selection
                        reselected.Selection
                        "new selection survives"

                    Expect.equal
                        afterLateCopy.interaction.readers[(ReaderKey.Conversation "main")].SelectedText
                        "repeat"
                        "new text remains selected"
                testCase "default conversation shows reasoning and consecutive reads individually"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"

                    let entries =
                        [
                            { toolItem "reason" ItemKind.Reasoning 1L ItemState.Complete "reasoning text" with
                                call = None
                                label = "Reasoning"
                            }
                            { toolItem "read-one" ItemKind.Tool 2L ItemState.Returned "first file contents" with
                                call = Some "one"
                                label = "open"
                            }
                            { toolItem "read-two" ItemKind.Tool 3L ItemState.Returned "second file contents" with
                                call = Some "two"
                                label = "open"
                            }
                        ]

                    let state =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        timeline = ConversationTimeline.mergeHistory entries ConversationTimeline.Empty
                                    }
                                )
                        }

                    let projected = ClientPresentationFixture.initialize 80 24 state

                    let reader = projected.interaction.readers[(ReaderKey.Conversation "main")]

                    Expect.equal
                        (reader.Entries |> List.map _.id)
                        [ "reason"; "read-one"; "read-two" ]
                        "source order stays visible"

                    let rendered = reader.Rows |> Array.map _.text |> String.concat "\n"

                    Expect.equal
                        (reader.Rows
                         |> Array.filter (fun row -> row.style = DetailHeader)
                         |> Array.length)
                        3
                        "each detail has a single title"

                    Expect.stringContains rendered "Reasoning · reasoning text" "reasoning shows an excerpt"

                    for body in [ "first file contents"; "second file contents" ] do
                        Expect.isFalse (rendered.Contains body) "tool bodies stay folded"

                    for entry in reader.Entries do
                        let rows =
                            reader.Rows
                            |> Array.filter (fun row -> row.entryId = entry.id && not row.IsEmpty)

                        Expect.equal rows.Length 1 "only the title is rendered"

                    let expandedState =
                        { state with
                            conversations =
                                state.conversations.Add(
                                    "main",
                                    { state.conversations["main"] with
                                        expanded = Set.ofList [ "reason"; "read-one"; "read-two" ]
                                    }
                                )
                        }

                    let expandedProjected = ClientPresentationFixture.initialize 80 24 expandedState

                    let expandedRendered =
                        expandedProjected.interaction.readers[(ReaderKey.Conversation "main")].Rows
                        |> Array.map _.text
                        |> String.concat "\n"

                    for text in [ "reasoning text"; "first file contents"; "second file contents" ] do
                        Expect.stringContains expandedRendered text "expanding spine entries reveals full output"
                testCase "stream deltas retain immutable segments and materialize once per revision"
                <| fun _ ->
                    let chunk = String.replicate 64 "x"
                    let initial = ClientState.create "/project" "main"

                    let addChunk (state: ClientSnapshot) =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("main", Some "turn", false, chunk))))
                            state
                        |> fst

                    let first = addChunk initial
                    let firstItem = first.conversations["main"].items["stream:turn"]
                    let firstText = firstItem.text

                    let streamed = [ 1..4095 ] |> List.fold (fun state _ -> addChunk state) first

                    let current = streamed.conversations["main"].items["stream:turn"]

                    match current.textContent with
                    | ClientText.Segmented(chunks, length, materialized) ->
                        Expect.equal chunks.Length 4096 "each delta stays as one immutable segment"
                        Expect.equal length (4096 * chunk.Length) "the accumulated length is tracked"
                        Expect.isFalse materialized.IsValueCreated "deltas do not flatten their prior source"
                    | ClientText.Complete _ -> failtest "stream content remains segmented until read"

                    Expect.equal current.text (String.replicate (4096 * chunk.Length) "x") "reading yields ordered text"

                    Expect.isTrue
                        (obj.ReferenceEquals(current.text, current.text))
                        "a materialized revision reuses its cached string"

                    Expect.equal firstItem.text firstText "an older client snapshot remains unchanged"
                    Expect.equal firstText chunk "the earlier revision remains independently readable"
                testCase "a text cursor clears before layout when its tool joins an exploration group"
                <| fun () ->
                    let first = ClientViewTestFixture.tool "item1" "read" "/src/readme.md"
                    let second = ClientViewTestFixture.tool "item2" "skill" "guide"
                    let initial = withItem first |> initialize 80 24
                    let key = initial.readerKey
                    let position = TranscriptPosition.Text { entryId = first.id; offset = 0 }
                    let reader = (initial.interaction.reader key).SetCursor position
                    Expect.equal reader.Cursor (Some position) "the first collapsed tool still has a text source"
                    Expect.isNone reader.Selection "a cursor alone does not pin the tool open"

                    let initial =
                        ClientTransition.commitPreparedReaders (Map.ofList [ key, reader ]) initial

                    let merged =
                        initial
                        |> ClientConversations.add initial.selected second
                        |> refresh initial 80 24

                    let reader = merged.interaction.reader key
                    Expect.isNone reader.Cursor "the merged-away cursor clears before forcing the projection"

                    Expect.equal
                        (reader.Entries |> List.map _.id)
                        [ "exploration:item1" ]
                        "both tools form a single group"

                testCase "cursor validation on a streaming message checks length without flattening"
                <| fun _ ->
                    let chunk = String.replicate 64 "x"
                    let id = "stream:turn"
                    let initial = ClientState.create "/project" "main"

                    let addChunk (state: ClientSnapshot) =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("main", Some "turn", false, chunk))))
                            state
                        |> fst

                    let first = addChunk initial

                    let entry =
                        {
                            id = id
                            kind = TranscriptKind.Message
                            summary = TranscriptSummary.plain ("Agent")
                            text = chunk
                            readFailed = false
                            state = ItemState.Streaming
                            complete = false
                            expanded = true
                        }

                    let cursor = { entryId = id; offset = 32 }

                    let reader =
                        TranscriptState().SetEntries([ entry ]).SetCursor(TranscriptPosition.Text cursor)

                    let first =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers = first.interaction.readers.Add((ReaderKey.Conversation "main"), reader)
                                }
                        }

                    let changed = addChunk first
                    let reconciled = ClientPresentationFixture.refresh first 80 24 changed

                    let textContent = reconciled.conversations["main"].items[id].textContent

                    match textContent with
                    | ClientText.Segmented(_, _, materialized) ->
                        Expect.isFalse
                            materialized.IsValueCreated
                            "validating the cursor does not flatten streamed text"
                    | ClientText.Complete _ -> failtest "stream content stays segmented"

                    Expect.equal
                        reconciled.interaction.readers[(ReaderKey.Conversation "main")].Cursor
                        (Some(TranscriptPosition.Text cursor))
                        "a cursor within the new streamed source survives the update"

                    let header =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers =
                                        first.interaction.readers.Add(
                                            (ReaderKey.Conversation "main"),
                                            reader.SetCursor(TranscriptPosition.Summary { entryId = id; offset = 0 })
                                        )
                                }
                        }

                    let headerChanged =
                        addChunk header |> ClientPresentationFixture.refresh header 80 24

                    match headerChanged.conversations["main"].items[id].textContent with
                    | ClientText.Segmented(_, _, materialized) ->
                        Expect.isFalse
                            materialized.IsValueCreated
                            "an ordinary header cursor validates identity without projecting its body"
                    | ClientText.Complete _ -> failtest "stream content stays segmented"
                testCase "stream selection validation preserves append ancestry without flattening each revision"
                <| fun _ ->
                    let id = "stream:turn"

                    let delta text state =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("main", Some "turn", false, text))))
                            state
                        |> fst

                    let first =
                        ClientState.create "/project" "main" |> delta (String.replicate 4096 "x")

                    let first = ClientPresentationFixture.initialize 80 24 first

                    let selected =
                        first.interaction.readers[(ReaderKey.Conversation "main")]
                            .Layout(80, 24)
                            .BeginSelection({ entryId = id; offset = 4080 })
                            .ExtendSelection({ entryId = id; offset = 4096 })

                    let mutable state =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers = first.interaction.readers.Add((ReaderKey.Conversation "main"), selected)
                                }
                        }

                    for _ in 1..50 do
                        state <- delta "x" state

                        match state.conversations["main"].items[id].textContent with
                        | ClientText.Segmented(_, _, text) ->
                            Expect.isFalse
                                text.IsValueCreated
                                "every unpresented append stays segmented, including a tail selection"
                        | _ -> failtest "expected stream segments"

                    Expect.equal
                        state.interaction.readers[(ReaderKey.Conversation "main")].SelectedText
                        (String.replicate 16 "x")
                        "appending another grapheme does not enlarge the selected range"

                    Expect.equal selected.SelectedText (String.replicate 16 "x") "older reader remains unchanged"
                testCase "unpresented Unicode appends extend a selected grapheme and a later rewrite invalidates it"
                <| fun _ ->
                    let id = "stream:turn"

                    let delta text state =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("main", Some "turn", false, text))))
                            state
                        |> fst

                    let first = ClientState.create "/project" "main" |> delta "A👩"

                    let first = ClientPresentationFixture.initialize 80 24 first

                    let selected =
                        first.interaction.readers[(ReaderKey.Conversation "main")]
                            .Layout(80, 24)
                            .BeginSelection({ entryId = id; offset = 1 })
                            .ExtendSelection({ entryId = id; offset = 3 })

                    let first =
                        { first with
                            interaction =
                                { first.interaction with
                                    readers = first.interaction.readers.Add((ReaderKey.Conversation "main"), selected)
                                }
                        }

                    let append text previous = delta text previous

                    let extended = first |> append "\u200d" |> append "💻"

                    Expect.equal
                        extended.interaction.readers[(ReaderKey.Conversation "main")].SelectedText
                        "👩‍💻"
                        "ZWJ completion belongs to the original selected grapheme"
                    // Repeat without reading the intermediate reader so the rewrite
                    // must validate the append proof, not only a presented source.
                    let pending = first |> append "\u200d" |> append "💻"

                    let replace text previous =
                        let view = previous.conversations["main"]

                        let changed =
                            { view.items[id] with
                                textContent = ClientText.ofString text
                            }

                        { previous with
                            conversations =
                                previous.conversations.Add(
                                    "main",
                                    { view with
                                        timeline = ConversationTimeline.put changed view.timeline
                                    }
                                )
                        }
                        |> ClientPresentationFixture.refresh previous 80 24

                    let reverted = pending |> replace "A👩‍🔬" |> replace "A👩‍💻"

                    Expect.isNone
                        reverted.interaction.readers[(ReaderKey.Conversation "main")].Selection
                        "rewriting a newly completed grapheme cannot revive the previous selection"
                testCase "hidden conversation unread follows source changes without comparing projections"
                <| fun _ ->
                    let initial = ClientState.create "/project" "main"
                    let conversation = initial.conversations["main"]
                    let payload = String.replicate 256 "x"

                    let ordinaryItems =
                        [ 1..5000 ]
                        |> List.map (fun index ->
                            let entry =
                                toolItem
                                    ("message:" + string index)
                                    ItemKind.Assistant
                                    (int64 index)
                                    ItemState.Complete
                                    payload

                            entry.id, entry)
                        |> Map.ofList

                    let retained = toolItem "message:1" ItemKind.Assistant 1L ItemState.Complete payload

                    let retainedText = ClientText.append payload (ClientText.ofString "")

                    let items =
                        ordinaryItems.Add(
                            "message:1",
                            { retained with
                                textContent = retainedText
                            }
                        )

                    let populated =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { conversation with
                                        timeline =
                                            ConversationTimeline.mergeHistory
                                                (items |> Map.values |> Seq.toList)
                                                ConversationTimeline.Empty
                                    }
                                )
                        }

                    let visible = ClientPresentationFixture.initialize 80 24 populated

                    let isMaterialized state =
                        match state.conversations["main"].items["message:1"].textContent with
                        | ClientText.Segmented(_, _, materialized) -> materialized.IsValueCreated
                        | ClientText.Complete _ -> failtest "the test source stays segmented"

                    Expect.isFalse (isMaterialized visible) "creating a hidden-capable reader stays deferred"

                    let hidden =
                        ClientTransition.update 0L (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Settings)) visible
                        |> fst
                        |> ClientPresentationFixture.refresh visible 80 24


                    let changed, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Event(HostEvent.Delta("main", Some "turn", false, "new streamed output"))
                            ))
                            hidden

                    let reconciled = ClientPresentationFixture.refresh hidden 80 24 changed


                    Expect.isFalse
                        (isMaterialized reconciled)
                        "hidden reader reconciliation does not project the 5000-item source"
                testCase "opening the external editor retires a copy waiting for record text"
                <| fun () ->
                    let item =
                        { toolItem "reply" ItemKind.Assistant 1L ItemState.Complete "preview" with
                            availability = Some ContentAvailability.Chunked
                        }

                    let copying, effects =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.CopyLatest) (withItem item)

                    let request =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) when
                                ClientJson.text "kind" (body.GetProperty("view")) = "record_text"
                                ->
                                Some id
                            | _ -> None)

                    Expect.isSome copying.pendingCopy "copy waits for the complete reply"

                    let editing, effects =
                        ClientTransition.update 0L (ClientEvent.Act ClientAction.OpenExternalEditor) copying

                    match effects with
                    | [ ClientEffect.OpenExternalEditor _ ] -> ()
                    | _ -> failtest "expected to open the external editor"

                    Expect.isNone editing.pendingCopy "suspension abandons the delayed copy"

                    let response =
                        HistoryResponseFixtures.notification
                            "session"
                            (request,
                             TestJson.element (
                                 TestJson.objectValue
                                     [
                                         "record", box (retainedId item)
                                         "field", box (TestJson.objectValue [ "kind", box "text" ])
                                         "range_start", box (0L)
                                         "range_end", box (4L)
                                         "total_bytes", box (4L)
                                         "complete", box (true)
                                         "text", box ("full")
                                     ]
                             ))

                    let loaded, effects =
                        ClientTransition.update 0L (ClientEvent.Received response) editing

                    Expect.equal
                        loaded.conversations["main"].items[item.id].text
                        "full"
                        "late response still loads the reply"

                    Expect.isEmpty effects "the late response never writes the clipboard"
                testCase "failed output copy retires its intent before a later text view"
                <| fun _ ->
                    let item =
                        ({ toolItem "call:tool" ItemKind.Tool 10L ItemState.Returned "preview" with
                            availability = Some ContentAvailability.Chunked
                         }
                         |> fun item ->
                             match item.body with
                             | ClientItemBody.Tool tool ->
                                 { item with
                                     body =
                                         ClientItemBody.Tool
                                             { tool with
                                                 output = ToolOutput.Shell(ShellMetadata.Retained(Some(1, 2)))
                                             }
                                 }
                             | _ -> failtest "Expected a tool item")

                    let initial = ClientState.create "/project" "main"

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ({ initial.conversations["main"] with
                                        timeline = ConversationTimeline.put item ConversationTimeline.Empty
                                     }
                                     |> ConversationState.bind ("session"))
                                )
                        }

                    let request effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, _)) -> Some id
                            | _ -> None)

                    let copying, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopyItem(item.id, CopyContent.ShellOutput)))
                            initial

                    let failed, _ =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                ServerFrame.Problem
                                    {
                                        owner = ProblemOwner.Request(request effects)
                                        code = ProblemCode.Refused
                                        text = "Read failed."
                                    }
                            ))
                            copying

                    Expect.isNone failed.pendingCopy "read failure retires the output copy intent"

                    let viewing, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.LoadRecordText(item.id, RecordField.Text)))
                            failed

                    let loaded, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification
                                    "session"
                                    (request effects,
                                     TestJson.element (
                                         TestJson.objectValue
                                             [
                                                 "record", box (retainedId item)
                                                 "field", box (TestJson.objectValue [ "kind", box "text" ])
                                                 "range_start", box (0L)
                                                 "range_end", box (3L)
                                                 "total_bytes", box (3L)
                                                 "complete", box (true)
                                                 "text", box ("abc")
                                             ]
                                     ))
                            ))
                            viewing

                    Expect.isEmpty effects "viewing text does not resume the failed copy"

                    let _, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopyItem(item.id, CopyContent.ShellOutput)))
                            loaded

                    Expect.equal effects [ ClientEffect.Copy("main", "bc") ] "explicit retry copies only the output"
                testCase "stale record text read cannot overwrite a newer tool CallObservation"
                <| fun _ ->
                    let oldItem =
                        { toolItem "call:tool" ItemKind.Tool 10L ItemState.Returned "old preview" with
                            record = Some(RecordId.create "observation:old")
                            availability = Some ContentAvailability.Chunked
                        }

                    let initial = ClientState.create "/project" "main"
                    let view = initial.conversations["main"]

                    let initial =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ({ view with
                                        timeline = ConversationTimeline.put oldItem ConversationTimeline.Empty
                                     }
                                     |> ConversationState.bind ("session"))
                                )
                        }

                    let request effects =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(HistoryRequest(id, body)) when
                                ClientJson.text "kind" (body.GetProperty("view")) = "record_text"
                                ->
                                Some(id, body)
                            | _ -> None)

                    let reply record id start finish total complete text state =
                        (ClientTransition.update 0L)
                            (ClientEvent.Received(
                                HistoryResponseFixtures.notification
                                    "session"
                                    (id,
                                     TestJson.element (
                                         TestJson.objectValue
                                             [
                                                 "record", box (record)
                                                 "field", box (TestJson.objectValue [ "kind", box "text" ])
                                                 "range_start", box (start)
                                                 "range_end", box (finish)
                                                 "total_bytes", box (total)
                                                 "complete", box (complete)
                                                 "text", box (text)
                                             ]
                                     ))
                            ))
                            state

                    let readingOld, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopyItem(oldItem.id, CopyContent.Record RecordField.Text)))
                            initial

                    let oldId, oldBody = request effects

                    Expect.equal
                        (ClientJson.text "record" (oldBody.GetProperty("view")))
                        "observation:old"
                        "the first read targets the old CallObservation"

                    let partial, effects =
                        reply (retainedId oldItem) oldId 0L 4L 9L false "old " readingOld

                    let oldContinuationId, _ = request effects

                    let newItem =
                        { oldItem with
                            textContent = ClientText.ofString "new preview"
                            source = ClientItemSource.Record 20L
                            record = Some(RecordId.create "observation:new")
                        }

                    let newView = partial.conversations["main"]

                    let updated =
                        { partial with
                            conversations =
                                partial.conversations.Add(
                                    "main",
                                    { newView with
                                        timeline = ConversationTimeline.put newItem newView.timeline
                                    }
                                )
                        }

                    let readingNew, effects =
                        (ClientTransition.update 0L)
                            (ClientEvent.Act(ClientAction.CopyItem(newItem.id, CopyContent.Record RecordField.Text)))
                            updated

                    let newId, newBody = request effects

                    Expect.equal
                        (ClientJson.text "record" (newBody.GetProperty("view")))
                        "observation:new"
                        "old read does not block the new one"

                    Expect.equal
                        (ClientJson.number "offset" (newBody.GetProperty("view").GetProperty("range")))
                        0L
                        "new CallObservation starts at byte zero"

                    let afterOld, oldEffects =
                        reply (retainedId oldItem) oldContinuationId 4L 9L 9L true "exact" readingNew

                    Expect.isEmpty oldEffects "stale CallObservation produces no copy"
                    Expect.equal afterOld.pendingCopy readingNew.pendingCopy "old response leaves the new copy pending"

                    Expect.equal
                        afterOld.conversations["main"].items[newItem.id].text
                        "new preview"
                        "old text is ignored"

                    let completed, copyEffects =
                        reply (retainedId newItem) newId 0L 9L 9L true "new exact" afterOld

                    Expect.equal
                        copyEffects
                        [ ClientEffect.Copy("main", "new exact") ]
                        "new CallObservation copies its own exact text"

                    Expect.equal
                        completed.conversations["main"].items[newItem.id].text
                        "new exact"
                        "new result is retained"

                    Expect.isNone completed.pendingCopy "completed copy intent is retired"
            ]
    ]


module private Presentation =

    open System
    open System.Collections.Generic
    open System.IO
    open Expecto
    open Galatea.App
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui

    open Galatea.App.ClientViewTestFixture

    let tests =
        testList
            "reader presentation/unit"
            [
                testCase "one line up pins immediately and streaming preserves the anchor"
                <| fun () ->
                    let body = String.concat "\n" [ for n in 1..25 -> string n ]
                    let reader = TranscriptState().SetEntries([ textEntry body ]).Layout(80, 4)
                    let locked = reader.Scroll(-1)
                    Expect.isFalse locked.Follow "one line breaks follow"
                    let grown = locked.SetEntries([ textEntry (body + "\n26\n27") ]).Layout(80, 4)
                    Expect.equal grown.Top locked.Top "append never yanks a pinned viewport"
                    Expect.equal grown.LinesBelow 3 "horizon counts unread visual lines"
                    Expect.isTrue (grown.JumpToLatest()).Follow "End reattaches"

                    let short =
                        TranscriptState().SetEntries([ textEntry "short" ]).Layout(80, 4).Scroll(-1)

                    Expect.isFalse short.Follow "even a pre-overflow upward gesture locks"
                    let state = running ()

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    readers = state.interaction.readers.Add(state.readerKey, grown)
                                }
                        }

                    Expect.stringContains
                        (BottomChrome.horizonSpans palette 100 0 state |> spansText)
                        "⠋ ↓ 3 new lines · End"
                        "background work uses the latest landmark while scrolled up"
                testCase "folded read groups expose combined readable content in Item inspection"
                <| fun () ->
                    let state =
                        ready ()
                        |> ClientConversations.add
                            "s"
                            { tool "read-a" "read" "/src/A.fs" with
                                textContent = ClientText.ofString "first file"
                            }
                        |> ClientConversations.add
                            "s"
                            { tool "read-b" "read" "/src/B.fs" with
                                textContent = ClientText.ofString "second file"
                            }
                        |> ClientPresentationFixture.initialize 100 24

                    let group = (state.interaction.reader state.readerKey).Entries.Head
                    let inspected = state |> act (ClientAction.InspectConversationItem group.id)

                    let inspection =
                        match inspected.panel.Value.state with
                        | PanelPage.Item local -> local.inspection
                        | page -> failtestf "Expected Item, got %O" page

                    Expect.equal inspected.panel.Value.name PanelKind.Item "opens Item inspection"
                    Expect.isFalse inspection.fromSelection "inspects the full group"

                    for content in [ "A.fs"; "first file"; "B.fs"; "second file" ] do
                        Expect.stringContains inspection.text content "both calls remain readable"
                testCase "an adjacent read preserves active selection on an existing read header"
                <| fun () ->
                    let state =
                        ready ()
                        |> ClientConversations.add "s" (tool "read-a" "read" "/src/A.fs")
                        |> ClientPresentationFixture.initialize 100 24

                    let reader = (state.interaction.reader state.readerKey).Layout(98, 20)
                    let entry = reader.Entries.Head

                    let selected =
                        reader
                            .BeginSelectionAt(TranscriptPosition.Summary { entryId = entry.id; offset = 0 })
                            .ExtendSelectionAt(
                                TranscriptPosition.Summary
                                    {
                                        entryId = entry.id
                                        offset = entry.label.Length
                                    }
                            )

                    Expect.isNonEmpty selected.SelectedText "the first read header owns an active selection"

                    let state =
                        state
                        |> ClientTransition.commitPreparedReaders (Map.ofList [ state.readerKey, selected ])

                    let updated =
                        state
                        |> ClientConversations.add "s" (tool "read-b" "read" "/src/B.fs")
                        |> ClientPresentationFixture.refresh state 100 24

                    let reader = updated.interaction.reader updated.readerKey
                    Expect.equal reader.SelectedText selected.SelectedText "selected header text survives"
                    Expect.equal reader.Selection selected.Selection "selection endpoints keep their identities"
                    Expect.equal (reader.Entries |> List.map _.id) [ "read-a"; "read-b" ] "selected call stays unfolded"
                testCase "End and the horizon landmark both dispatch reattachment"
                <| fun () ->
                    let state = running ()

                    let reader =
                        TranscriptState()
                            .SetEntries([ textEntry (String.replicate 40 "line\n") ])
                            .Layout(98, 10)
                            .Scroll(-1)

                    let state =
                        { state with
                            interaction =
                                { state.interaction with
                                    readers = state.interaction.readers.Add(state.readerKey, reader)
                                }
                        }

                    let actions = ResizeArray<ClientAction>()
                    let _, tree = renderWith actions.Add 100 24 false state

                    let editor =
                        UiLayout.tryFind (fun node -> node.Element.Key = ComposerControl.Editor.key) tree
                        |> Option.get

                    (configured editor).TryFind(KeyPress.Of Key.End)
                    |> Option.get
                    |> fun press -> press ()

                    Expect.equal
                        (List.ofSeq actions)
                        [ ClientAction.JumpToLatest ]
                        "End on the composer reattaches without editing"

                    actions.Clear()

                    let rule =
                        UiLayout.tryFind (fun node -> node.Element.Key = "horizon.latest") tree
                        |> Option.get

                    Galatea.App.ClientPanelTestFixture.clickAt rule.Bounds.X rule.Bounds.Y tree state
                    |> ignore

                    Expect.equal
                        (List.ofSeq actions)
                        [ ClientAction.JumpToLatest ]
                        "landmark click uses the same pure action"
            ]


module private Rewind =
    open Galatea.Terminal
    open Galatea.App.ClientViewTestFixture

    let private historyId effects =
        effects
        |> List.pick (function
            | ClientEffect.Send(Request.ReadHistory(id,
                                                    {
                                                        view = HistoryReadView.Conversation _
                                                    })) -> Some id
            | _ -> None)

    let private initial () =
        let connected =
            { ready () with
                connection = ConnectionState.Connected
            }

        let created, effects =
            ClientTransition.update 0L (ClientEvent.Act(ClientAction.LoadHistory(None, None))) connected

        let id = historyId effects

        let messages =
            [
                for index in 1L .. 8L do
                    let input = sprintf "u%d" index
                    let parent = Some(sprintf "a%d" (index - 1L))
                    yield HistoryResponseFixtures.user "s" input parent (index * 2L) (sprintf "Prompt %02d" index)

                    yield
                        HistoryResponseFixtures.assistant
                            "s"
                            (sprintf "a%d" index)
                            (Some input)
                            (index * 2L + 1L)
                            (sprintf "Answer %02d\nsecond line\nthird line" index)
                            []
            ]

        created
        |> note (ServerFrame.Reply(id, HostReply.History("s", HistoryResponseFixtures.page messages [] (Some "older"))))

    let private frame width height state =
        let _, arranged = render width height false state

        let bounds key =
            UiLayout.tryFind (fun node -> node.Element.Key = key) arranged
            |> Option.map _.Bounds

        let layout (viewport: Rect) reader =
            (TranscriptPane.conversationLayout state viewport.Width viewport.Height reader).reader

        let prepared =
            ClientPresentation.prepareReaderLayouts layout (Set.singleton state.readerKey) bounds state

        let buffer, arranged = render width height false prepared
        prepared, buffer, ClientViewTestFixture.bounds "conversation" arranged

    let private select input (state: ClientSnapshot) =
        act (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.Rewind(RewindMsg.Select input))) state

    let private visibleTarget input (state, buffer: CellBuffer, bounds: Rect) =
        let reader = state.interaction.reader state.readerKey

        let viewport =
            TranscriptPane.conversationLayout state bounds.Width bounds.Height reader

        let id = "input:" + input

        let body =
            viewport.reader.VisibleRows
            |> Array.tryFindIndex (fun row -> row.entryId = id && row.sourceStart >= 0)

        Expect.isSome body "the selected prompt text is inside the docked conversation viewport"
        let row = bounds.Y + viewport.topInset + body.Value
        Expect.isLessThan row (bounds.Y + bounds.Height) "the prompt is above the Rewind dock"
        let text = (reader.Entry id).Value.text
        let column = (buffer.RowText row).IndexOf(text, StringComparison.Ordinal)
        Expect.isGreaterThanOrEqual column 0 "the prompt is drawn below the sticky previous-user bar"
        Expect.equal buffer[column, row].Style.Foreground palette.Accent "the selected prompt is highlighted"

        Expect.isFalse
            ((buffer[column, row].Style.Attributes &&& TextAttributes.Dim = TextAttributes.Dim))
            "the selected prompt is not dimmed"

        Expect.isNone reader.Cursor "scrubbing leaves no text cursor"

    let tests =
        testList
            "rewind/unit"
            [
                testCase "opening rewind reanchors the latest prompt at the actual docked height"
                <| fun () ->
                    for width, height in [ 80, 24; 110, 36; 60, 40; 160, 16 ] do
                        let before, _, full = initial () |> frame width height
                        let reader = before.interaction.reader before.readerKey

                        let targetRow =
                            reader.Rows
                            |> Array.findIndex (fun row -> row.entryId = "input:u8" && row.sourceStart >= 0)

                        Expect.isGreaterThan
                            targetRow
                            (reader.Rows.Length - full.Height)
                            "the target exercises full-height bottom clamping"

                        let opened =
                            before |> act (ClientAction.OpenPanel PanelKind.Rewind) |> frame width height

                        let _, _, docked = opened
                        Expect.isLessThan docked.Height full.Height "the dock shrinks the conversation in this frame"
                        visibleTarget "u8" opened

                testCase "rewind selection scrolls earlier and later prompts and dims subsequent turns"
                <| fun () ->
                    let opened = initial () |> act (ClientAction.OpenPanel PanelKind.Rewind)

                    let mutable state, _, _ = frame 80 24 opened

                    for input in [ "u2"; "u1"; "u5"; "u8"; "u3" ] do
                        let prepared, buffer, bounds = state |> select input |> frame 80 24
                        visibleTarget input (prepared, buffer, bounds)
                        let reader = prepared.interaction.reader prepared.readerKey

                        Expect.equal
                            prepared.panel.Value.state.meta.transcriptOverlay
                            (TranscriptOverlay.GhostAfter("input:" + input))
                            "scrolling and painting share the same target"

                        let viewport =
                            TranscriptPane.conversationLayout prepared bounds.Width bounds.Height reader

                        let answerRow =
                            viewport.reader.VisibleRows
                            |> Array.findIndex (fun row ->
                                row.entryId = "stream:" + input && row.text.Contains "Answer")

                        let y = bounds.Y + viewport.topInset + answerRow
                        let x = (buffer.RowText y).IndexOf("Answer", StringComparison.Ordinal)
                        Expect.isGreaterThanOrEqual x 0 "the subsequent answer is visible"
                        Expect.equal buffer[x, y].Style.Foreground palette.Muted "later text uses the muted color"

                        Expect.isTrue
                            ((buffer[x, y].Style.Attributes &&& TextAttributes.Dim = TextAttributes.Dim))
                            "later text is drawn dimmed"

                        state <- prepared

                testCase "Automatic Rewind paging preserves the selected record and previews a newly loaded prompt"
                <| fun () ->
                    let loading, effects =
                        ClientTransition.update
                            0L
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Rewind))
                            (initial ())

                    let older = HistoryResponseFixtures.user "s" "u0" None 1L "Oldest prompt"

                    let loaded =
                        loading
                        |> note (
                            ServerFrame.Reply(
                                historyId effects,
                                HostReply.History("s", HistoryResponseFixtures.page [ older ] [] None)
                            )
                        )

                    visibleTarget "u8" (loaded |> frame 80 24)
                    let selected = loaded |> select "u0" |> frame 80 24
                    visibleTarget "u0" selected
                    let state, _, _ = selected
                    Expect.equal (state.interaction.reader state.readerKey).Top 0 "the oldest prompt anchors at the top"

                testCase "leaving active or covered rewind restores the source scroll across session switches and forks"
                <| fun () ->
                    for covered in [ false; true ] do
                        for fork in [ false; true ] do
                            let before, _, _ = initial () |> frame 80 24
                            let key = before.readerKey
                            let original = before.interaction.reader key
                            Expect.isTrue original.Follow "the source starts following"

                            let preview, _, _ =
                                before
                                |> act (ClientAction.OpenPanel PanelKind.Rewind)
                                |> select "u2"
                                |> frame 80 24

                            Expect.isFalse
                                (preview.interaction.reader key).Follow
                                "the preview scrolls away from live follow"

                            let departing, forkRequest =
                                if fork then
                                    let next, effects =
                                        ClientTransition.update
                                            0L
                                            (ClientEvent.Act(ClientAction.ForkBeforePrompt "u2"))
                                            preview

                                    let id =
                                        effects
                                        |> List.pick (function
                                            | ClientEffect.Send(Request.Control(id, ControlRequest.Fork(_, selector, _))) ->
                                                Some(id, SessionTarget.ofSelector selector)
                                            | _ -> None)

                                    next, Some id
                                else
                                    preview, None

                            let departing =
                                if covered then
                                    departing |> act (ClientAction.OpenPanel PanelKind.Settings)
                                else
                                    departing

                            let away =
                                match forkRequest with
                                | Some(id, forkId) ->
                                    departing
                                    |> note (
                                        ServerFrame.Reply(
                                            id,
                                            HostReply.Accepted(AdmissionKind.Control, forkId, "fork-record", 20L)
                                        )
                                    )
                                | None -> departing |> act (ClientAction.SelectSession "other")

                            Expect.equal
                                away.selected
                                (forkRequest |> Option.map snd |> Option.defaultValue "other")
                                "navigation reaches the other conversation"

                            Expect.isNone away.panel "navigation dismisses active panels"
                            Expect.isEmpty away.coveredPanels "navigation dismisses covered panels"

                            Expect.isTrue
                                (away.interaction.reader key).Follow
                                "the source bookmark is restored before returning"

                            let returned, _, _ = away |> act (ClientAction.SelectSession "s") |> frame 80 24
                            let restored = returned.interaction.reader key
                            Expect.isTrue restored.Follow "the source follows again after returning"
                            Expect.equal restored.Top original.Top "the original source scroll returns"

                            Expect.equal
                                restored.VisibleRows
                                original.VisibleRows
                                "the original source viewport returns"

                testCase "accepted rewind retires its active or covered panel without restoring the old scroll"
                <| fun () ->
                    for covering in [ None; Some PanelKind.Settings; Some PanelKind.ModelPicker ] do
                        let before, _, _ = initial () |> frame 80 24
                        let key = before.readerKey
                        Expect.isTrue (before.interaction.reader key).Follow "the saved origin follows"

                        let preview, _, _ =
                            before
                            |> act (ClientAction.OpenPanel PanelKind.Rewind)
                            |> select "u2"
                            |> frame 80 24

                        let preparing, effects =
                            ClientTransition.update 0L (ClientEvent.Act(ClientAction.RewindPrompt "u2")) preview

                        let read =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.ReadHistory(id, { view = HistoryReadView.InputDraft _ })) ->
                                    Some id
                                | _ -> None)

                        let draft = { input = "u2"; text = "Prompt 02" }

                        let submitted, effects =
                            ClientTransition.update
                                0L
                                (ClientEvent.Received(
                                    ServerFrame.Reply(read, HostReply.History("s", HistoryReply.InputDraft draft))
                                ))
                                preparing

                        let control =
                            effects
                            |> List.pick (function
                                | ClientEffect.Send(Request.Control(id, ControlRequest.Rewind _)) -> Some id
                                | _ -> None)

                        let waiting =
                            match covering with
                            | Some kind -> submitted |> act (ClientAction.OpenPanel kind)
                            | None -> submitted

                        let reader = waiting.interaction.reader key

                        let accepted =
                            waiting
                            |> note (
                                ServerFrame.Reply(
                                    control,
                                    HostReply.Accepted(AdmissionKind.Control, "s", "rewind-record", 20L)
                                )
                            )

                        Expect.equal
                            (accepted.panel |> Option.map _.scope)
                            (if covering.IsSome then
                                 waiting.panel |> Option.map _.scope
                             else
                                 None)
                            "acceptance preserves the covering panel"

                        Expect.isEmpty accepted.coveredPanels "the completed rewind is removed from the stack"

                        Expect.equal
                            (ClientState.composerEditor accepted).Text
                            draft.text
                            "acceptance restores the prompt"

                        Expect.equal
                            ((accepted.interaction.reader key).ScrollState())
                            (reader.ScrollState())
                            "acceptance consumes the old bookmark"

                        let closed =
                            if covering.IsSome then
                                accepted |> act ClientAction.ClosePanel
                            else
                                accepted

                        Expect.isNone closed.panel "closing the covering panel does not revive rewind"

                        Expect.equal
                            ((closed.interaction.reader key).ScrollState())
                            (reader.ScrollState())
                            "closing cannot restore the obsolete follow bookmark"

                testCase "Escape and ClosePanel restore following or the prior manual scroll without a cursor"
                <| fun () ->
                    for manual in [ false; true ] do
                        for cancel in [ ClientAction.Escape; ClientAction.ClosePanel ] do
                            let prepared, _, _ = initial () |> frame 80 24
                            let key = prepared.readerKey
                            let original = prepared.interaction.reader key
                            let original = if manual then original.Scroll(-23) else original

                            let before, _, _ =
                                prepared
                                |> ClientTransition.commitPreparedReaders (Map.ofList [ key, original ])
                                |> frame 80 24

                            let original = before.interaction.reader key

                            let opened, _, _ =
                                before
                                |> act (ClientAction.OpenPanel PanelKind.Rewind)
                                |> select "u2"
                                |> frame 80 24

                            let reopened = opened |> act (ClientAction.OpenPanel PanelKind.Rewind)
                            let closed, _, _ = reopened |> act cancel |> frame 80 24
                            let restored = closed.interaction.reader key
                            Expect.isNone closed.panel "cancelling closes the panel"
                            Expect.equal restored.Follow original.Follow "the original follow setting returns"
                            Expect.equal restored.Top original.Top "the original scroll offset returns at full height"
                            Expect.equal restored.VisibleRows original.VisibleRows "the exact prior viewport returns"
                            Expect.isNone restored.Cursor "cancel leaves no stray text cursor"
            ]

let tests =
    testList "client reader state" (existingTests @ [ Presentation.tests; Rewind.tests ])
