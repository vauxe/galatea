module Galatea.App.ClientLifecycleFeedbackTests

open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.ClientPanelTestFixture

let private event message state =
    ClientTransition.update 0L message state |> fst

let private receive message = event (ClientEvent.Received message)
let private screen state = frame 110 64 ignore state |> fst

let private shows label state =
    Expect.stringContains (screen state) label label

let private omits (label: string) state =
    Expect.isFalse ((screen state).Contains label) label

let private requestId effects =
    effects
    |> List.pick (function
        | ClientEffect.Send request -> Some(Request.id request)
        | _ -> None)

let private refuse id state =
    receive
        (ServerFrame.Problem
            {
                owner = ProblemOwner.Request id
                code = ProblemCode.Refused
                text = "read failed"
            })
        state

let tests =
    testList
        "lifecycle feedback/unit"
        [
            testCase "idle disconnect exposes clickable recovery through failure and success"
            <| fun () ->
                let offline = initial () |> event (ClientEvent.Disconnected "closed")
                let footer = clickActions 100 "footer.reconnect" offline
                Expect.contains footer ClientAction.Reconnect "direct footer action"
                let alerts = openPanel PanelKind.Notice offline
                let actions = clickActions 100 (panelKey "reconnect" alerts) alerts

                Expect.contains
                    actions
                    (panelMessage (PanelMsg.Alerts AlertsMsg.Reconnect) alerts)
                    "Alerts reconnects without a pending message"

                let busy, effects = act ClientAction.Reconnect offline
                shows "Reconnecting…" busy
                omits "[Reconnect]" busy
                Expect.contains effects ClientEffect.Reconnect "transport starts"
                Expect.isEmpty (snd (act ClientAction.Reconnect busy)) "duplicate attempt is suppressed"
                let alertBusy = apply ClientAction.Reconnect alerts
                shows "Reconnecting…" alertBusy
                omits "[Reconnect]" alertBusy
                let _, tree = frame 100 40 ignore alertBusy

                Expect.isFalse
                    (nodes tree
                     |> Seq.exists (fun node -> node.Element.Key = panelKey "reconnect" alertBusy))
                    "no clickable reconnect target"

                let failed = event (ClientEvent.ReconnectFailed "denied") busy
                shows "Reconnect failed: denied" failed
                shows "[Reconnect]" failed
                let online = apply ClientAction.Reconnect failed |> event ClientEvent.Reconnected
                omits "Reconnecting…" online
                omits "[Reconnect]" online

            testCase "compaction survives admission and confirms the summary in either event order"
            <| fun () ->
                let waiting, effects = act (ClientAction.CompactContext None) (initial ())

                let accepted =
                    receive (
                        ServerFrame.Reply(requestId effects, HostReply.Accepted(AdmissionKind.Control, "root", "", 0L))
                    )

                let summary =
                    receive (
                        ServerFrame.Event(
                            HostEvent.Message
                                {
                                    id = "summary"
                                    session = "root"
                                    parent = None
                                    sequence = 1L
                                    body = MessageContent.Summary { text = "compressed"; complete = true }
                                }
                        )
                    )

                for state in [ waiting; accepted waiting ] do
                    shows "Compacting context…" state

                for state in [ waiting |> accepted |> summary; waiting |> summary |> accepted ] do
                    Expect.equal state.feedback.transient (Some "Context compacted.") "summary ends progress"
                    Expect.isSome (ClientFeedback.confirmationId state.feedback) "completion expires"

                let admitted = accepted waiting

                let notice session text =
                    ServerFrame.Event(
                        HostEvent.Message
                            {
                                id = "notice"
                                session = session
                                parent = None
                                sequence = 2L
                                body = MessageContent.Notice { text = text; complete = true }
                            }
                    )

                let terminal =
                    [
                        receive (notice "root" "Compaction interrupted.") admitted
                        receive (notice "root" "Compaction failed: context unavailable") admitted
                        receive (ServerFrame.Event(HostEvent.Session root)) admitted
                        receive
                            (ServerFrame.Event(
                                HostEvent.Session
                                    { root with
                                        state = SessionRunState.Closed
                                    }
                            ))
                            admitted
                        refuse (requestId effects) waiting
                        event (ClientEvent.Disconnected "closed") admitted
                    ]

                for finished in terminal do
                    Expect.isEmpty finished.compactingSessions "terminal outcome retires session"

                    Expect.notEqual
                        finished.feedback.transient
                        (Some "Compacting context…")
                        "terminal outcome clears progress"

                let other = receive (notice "other" "Compaction interrupted.") admitted
                Expect.equal other.feedback.transient (Some "Compacting context…") "other session cannot clear progress"
                let context = initial () |> openPanel PanelKind.Context
                shows "c compact now" context
                shows "t manage tools" context
                let offline = event (ClientEvent.Disconnected "closed") context
                omits "c compact now" offline
                let toolsAllowed = (CommandRegistry.reason offline ClientAction.BrowseTools).IsNone
                Expect.equal ((screen offline).Contains "t manage tools") toolsAllowed "tools hint follows availability"

            testCase "cancel updates transcript, execution, activity and interrupt hint"
            <| fun () ->
                let running = ClientViewTestFixture.running ()
                let stopping = apply ClientAction.HandleInterrupt running

                Expect.equal
                    (TranscriptPane.transcriptTip (stopping.interaction.reader stopping.readerKey) stopping)
                    (Some "Stopping…")
                    "transcript"

                Expect.equal (ClientChrome.execution stopping) "Stopping" "execution"
                Expect.equal ((ClientChrome.activity stopping).Value.description) "Stopping" "activity"
                Expect.contains (BottomChrome.supporting 100 stopping).hintParts "Stopping…" "footer"
                omits "Esc interrupt" stopping

            testCase "configuration and metadata distinguish active reads from unavailable results"
            <| fun () ->
                let blank = ClientState.create "/project" "draft"

                let reading, effects =
                    ClientTransition.update 0L ClientEvent.LoadConfiguration blank

                shows "Loading model settings…" reading
                shows "Model settings unavailable · /config or /setup" (refuse (requestId effects) reading)

                let bound =
                    blank |> ClientConversations.change "draft" (ConversationState.bind "session")

                let loading, effects =
                    ClientState.requestSessionMetadata false "draft" "session" bound

                let horizon s =
                    BottomChrome.horizonSpans ClientViewTestFixture.palette 100 0 s

                let badge label s =
                    horizon s |> List.find (fun span -> span.Text.Contains(label: string))

                Expect.equal (ClientChrome.execution loading) "Loading…" "execution loads"

                Expect.equal
                    (badge "Loading…" loading).Style.Foreground
                    ClientViewTestFixture.palette.Muted
                    "loading color"

                let failed = refuse (requestId effects) loading
                Expect.equal (ClientChrome.execution failed) "Unavailable" "metadata failed"

                Expect.equal
                    (badge "Unavailable" failed).Style.Foreground
                    ClientViewTestFixture.palette.Attention
                    "failure color"

            testCase "clipboard and composer editor feedback completes at the right severity"
            <| fun () ->
                let state = initial ()
                let reading = apply ClientAction.PasteImage state
                let reading, duplicate = act ClientAction.PasteImage reading
                Expect.isEmpty duplicate "duplicate paste does not start another read"
                shows "Reading clipboard image…" reading

                let finish result =
                    event (ClientEvent.AttachmentRead(reading.interaction.attachmentRead.Value.id, result)) reading

                let empty = finish (Ok None)
                Expect.equal empty.feedback.progress.Value.severity NoticeSeverity.Attention "empty clipboard"
                let failed = finish (Error "clipboard failed")
                Expect.equal failed.notice (Some "clipboard failed") "reader failure"
                Expect.isSome failed.feedback.current "reader error is actionable"

                let added =
                    finish (
                        Ok(
                            Some
                                {
                                    id = "img"
                                    path = "/tmp/image"
                                    label = "img"
                                }
                        )
                    )

                Expect.isNone added.feedback.progress "read finished"
                Expect.isNone added.notice "success clears clipboard feedback after duplicate paste"
                Expect.equal (ClientState.conversation added).attachments.Length 1 "one image attached"
                let key = ClientState.composerKey state
                let draft = apply (ClientAction.SetEditor(key, TextEditor "before")) state

                let finishEdit result =
                    event
                        (ClientEvent.ExternalEditFinished(
                            ExternalEditTarget.Composer key,
                            (ClientState.composerEditor draft).Version,
                            result
                        ))
                        draft

                for result in
                    [
                        Error "editor unavailable"
                        Ok(System.String('x', int ClientLimits.maxMessageUtf8Bytes + 1))
                    ] do
                    let rejected = finishEdit result
                    Expect.isSome rejected.feedback.current "editor failure owns a condition"

                    let resumed =
                        apply (ClientAction.SetEditor(key, TextEditor "continue in the composer")) rejected

                    Expect.isNone resumed.feedback.current "manual editing resolves the previous editor failure"

                let edited = finishEdit (Ok "after")
                Expect.equal edited.feedback.transient (Some "Draft updated from external editor.") "editor success"
                Expect.isSome (ClientFeedback.confirmationId edited.feedback) "editor confirmation expires"

            testCase "hidden stage prioritizes connection, input, errors and saving"
            <| fun () ->
                let baseState = ClientAvatarFixture.state false

                let hidden =
                    { baseState with
                        interaction =
                            { baseState.interaction with
                                avatar =
                                    Some
                                        { ClientAvatarFixture.interaction with
                                            uiHidden = true
                                        }
                            }
                    }

                let saving =
                    apply (ClientAction.EditStagePreferences StagePreferenceEdit.ToggleColor) hidden

                shows "Saving…" saving
                let failed = apply (ClientAction.Notice "device failed") saving
                shows "device failed" failed

                let waiting =
                    receive
                        (ServerFrame.Event(
                            HostEvent.Session
                                { (failed.sessions.detail "main").Value with
                                    state = SessionRunState.Waiting
                                }
                        ))
                        failed

                shows "Waiting for your input" waiting

                let blocked =
                    { failed with
                        sessions = SessionIndex.Empty
                    }
                    |> receive (
                        ServerFrame.Event(
                            HostEvent.Task(
                                HistoryResponseFixtures.task "main" "tool" "call" "shell" TaskRunState.Waiting
                            )
                        )
                    )

                shows "Waiting for your input" blocked
                let offline = event (ClientEvent.Disconnected "closed") waiting
                shows "Offline" offline
                shows "Esc show UI" offline

            testCase "search shows progress over old results and separates unfinished from empty"
            <| fun () ->
                let state = initial () |> openPanel PanelKind.Search

                let item =
                    ClientAvatarFixture.item "old" ItemKind.User ItemState.Complete "old match" None

                let search entries cursor =
                    state
                    |> ClientConfigTestFixture.settlePanelRequests
                    |> PanelRouter.update (fun panel ->
                        { panel with
                            state =
                                PanelPage.Search
                                    { SearchState.init () with
                                        query = TextEditor "old"
                                        submittedQuery = "old"
                                        page =
                                            Some
                                                {
                                                    snapshot = None
                                                    entries = entries
                                                    cursor = cursor
                                                }
                                    }
                        })

                for entries in [ []; [ item ] ] do
                    let busy, _ = search entries None |> act (ClientAction.SearchHistory None)
                    shows "Searching…" busy
                    omits "Searching conversation…" busy
                    omits "No matching messages." busy

                let incomplete = search [] (Some "older")
                shows "Search incomplete." incomplete
                omits "No matching messages." incomplete
                shows "No matching messages." (search [] None)

            testCase "Search paginates only the submitted query and preserves newer in-flight reads"
            <| fun () ->
                let opened = initial () |> openPanel PanelKind.Search

                let edit value state =
                    apply (panelMessage (PanelMsg.Search(SearchMsg.Edit(TextEditor value))) state) state

                let reading, first = edit "alpha" opened |> act (ClientAction.SearchHistory None)
                let cursor = Some "alpha-cursor"

                let page id cursor =
                    ServerFrame.Reply(
                        id,
                        HostReply.History(
                            "root",
                            HistoryReply.Conversation
                                {
                                    messages = []
                                    tasks = []
                                    cursor = cursor
                                    snapshot = None
                                }
                        )
                    )

                let alpha = receive (page (requestId first) cursor) reading
                shows "More results" alpha
                let editing = edit " beta " alpha
                omits "More results" editing

                Expect.isEmpty
                    (snd (act (ClientAction.SearchHistory cursor) editing))
                    "old cursor ignored before submit"

                let loading, sent = act (ClientAction.SearchHistory None) editing
                omits "More results" loading
                let after, stale = act (ClientAction.SearchHistory cursor) loading
                Expect.isEmpty stale "old cursor ignored while searching"

                Expect.equal
                    (PanelRouter.activeRequest after after.panel.Value)
                    (Some(requestId sent))
                    "beta remains pending"

                let betaCursor = Some "beta-cursor"
                let beta = receive (page (requestId sent) betaCursor) after
                shows "More results" beta
                let _, more = act (ClientAction.SearchHistory betaCursor) beta

                match more with
                | [ ClientEffect.Send(Request.ReadHistory(_,
                                                          {
                                                              view = HistoryReadView.Conversation query
                                                          })) ] ->
                    Expect.equal
                        (query.query, query.cursor)
                        (Some "beta", betaCursor)
                        "cursor continues its submitted query"
                | _ -> failtestf "Expected next search page, got %O" more

            testCase "covered loading profile reissues its read after disconnect and reconnect"
            <| fun () ->
                let opened =
                    initial ()
                    |> PanelRouter.openPanel (
                        PanelPage.ProfileDetail(ProfileForm.Create(ProfileDetail.Loading "tester"))
                    )

                let reading, sent = ClientState.initializePanel opened.panel.Value opened
                let covered = openPanel PanelKind.Notice reading

                let online =
                    covered
                    |> event (ClientEvent.Disconnected "closed")
                    |> event ClientEvent.Reconnected

                let exposed, effects = act ClientAction.ClosePanel online

                let fresh =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Profile(id, ProfileRequest.Get name)) when name.value = "tester" ->
                            Some id
                        | _ -> None)

                Expect.notEqual fresh (requestId sent) "new request"

                Expect.equal
                    (PanelRouter.activeRequest exposed exposed.panel.Value)
                    (Some fresh)
                    "uncovered page owns new read"

            testCase "Hub opened offline requests Groups and filtered Sessions on reconnect"
            <| fun () ->
                let offline =
                    initial ()
                    |> event (ClientEvent.Disconnected "lost")
                    |> apply ClientAction.OpenHubGroups
                    |> set FormField.HubQuery "  review  "

                let _, effects = ClientTransition.update 0L ClientEvent.Reconnected offline

                Expect.isTrue
                    (effects
                     |> List.exists (function
                         | ClientEffect.Send(Request.Group(_, GroupRequest.List(Some "review", None))) -> true
                         | _ -> false))
                    "refreshes the Group list"

                let queries =
                    effects
                    |> List.choose (function
                        | ClientEffect.Send(Request.Sessions(_, query)) -> Some query
                        | _ -> None)

                Expect.contains
                    queries
                    { SessionsQuery.empty with
                        include_ended = true
                        query = Some "review"
                    }
                    "refreshes the first Sessions page with the active filter"

            testCase "Group editor offers only standalone open Root Sessions"
            <| fun () ->
                let editor =
                    initial ()
                    |> apply ClientAction.OpenHubGroups
                    |> apply (ClientAction.Group GroupAction.CreateGroup)

                let loading, effects =
                    act (ClientAction.Group(GroupAction.PickExisting None)) editor

                let entries =
                    [
                        root
                        { QueryResponseFixtures.snapshot "member" with
                            group_id = Some "other-group"
                        }
                        child
                        { QueryResponseFixtures.snapshot "closed" with
                            state = SessionRunState.Closed
                        }
                    ]
                    |> List.map (fun snapshot ->
                        {
                            snapshot = snapshot |> SessionSummary.ofDetail
                            activity = ""
                            priority = 0L
                            last_activity = 0L
                        })

                let loaded =
                    receive
                        (ServerFrame.Reply(requestId effects, HostReply.Sessions((SessionPage.create entries None))))
                        loading

                match loaded.panel.Value.state with
                | PanelPage.GroupEditor(GroupDetail.Edit local) ->
                    Expect.equal
                        (local.candidates.Entries |> List.map _.snapshot.session)
                        [ root.session ]
                        "eligible Sessions"
                | _ -> failtest "Expected group editor"

            testCase "successful Group preset list retry clears its feedback error"
            <| fun () ->
                let listPresets = act (ClientAction.Group GroupAction.ListPresets)
                let loading, effects = initial () |> apply ClientAction.OpenHubGroups |> listPresets
                let id = requestId effects
                let owner = ClientRequests.requestOwner loading.pending[id]
                let failed = refuse id loading
                Expect.equal failed.feedback.conditions[owner].text "read failed" "the refusal is active"

                let retrying, effects = listPresets failed

                let loaded =
                    receive
                        (ServerFrame.Reply(requestId effects, HostReply.GroupPreset(GroupPresetReply.Listed [ "team" ])))
                        retrying

                Expect.isFalse
                    (loaded.feedback.conditions.ContainsKey owner)
                    "the successful reply resolves the refusal"

            testCase "Group editor loads offline-expanded session candidates on reconnect"
            <| fun () ->
                let editor = GroupEditorModel.Empty(GroupEditorMode.Create GroupCreation.Empty)

                let offline =
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.GroupEditor(GroupDetail.Edit editor))
                    |> event (ClientEvent.Disconnected "lost")

                let expanded, effects =
                    act (ClientAction.Group(GroupAction.PickExisting None)) offline

                Expect.isEmpty effects "offline expansion"
                shows "Reconnect to load sessions." expanded
                let online, effects = ClientTransition.update 0L ClientEvent.Reconnected expanded

                let id =
                    effects
                    |> List.pick (function
                        | ClientEffect.Send(Request.Sessions(id, _)) when
                            online.pending[id].context = RequestContext.GroupCandidates false
                            ->
                            Some id
                        | _ -> None)

                let loaded =
                    receive (ServerFrame.Reply(id, HostReply.Sessions((SessionPage.create [] None)))) online

                match loaded.panel.Value.state with
                | PanelPage.GroupEditor(GroupDetail.Edit local) ->
                    Expect.equal local.candidates (GroupCandidates.Loaded([], None)) "an empty page is loaded"
                | _ -> failtest "Expected group editor"

                Expect.isEmpty (snd (ClientState.initializePanel loaded.panel.Value loaded)) "already loaded"

            testCase "rewind preparation replaces instructions for the unavailable action"
            <| fun () ->
                let preparing =
                    initial ()
                    |> PanelRouter.openPanel (PanelPage.Rewind RewindState.init)
                    |> apply (ClientAction.RewindPrompt "input")

                shows "Preparing…" preparing
                omits "Enter rewind" preparing

            testCase "answer submission only offers retry after a lost receipt"
            <| fun () ->
                let question =
                    {
                        id = "q"
                        kind = QuestionKind.Prompt
                        text = "Proceed?"
                        options = []
                    }

                let asked =
                    initial ()
                    |> receive (
                        ServerFrame.Event(
                            HostEvent.Session
                                { root with
                                    state = SessionRunState.Waiting
                                    question = Some question
                                }
                        )
                    )
                    |> openPanel PanelKind.Question

                let sent, effects = act (ClientAction.AnswerQuestion("root", "q", "yes")) asked
                let id = requestId effects
                shows "Submitting answer…" sent
                omits "Retry answer" sent
                let offline = event (ClientEvent.Disconnected "lost") sent
                shows "Answer awaiting confirmation" offline
                shows "Reconnect" offline
                let online = event ClientEvent.Reconnected offline
                shows "Retry answer" online
                let retried = apply (ClientAction.RetryPending id) online
                shows "Submitting answer…" retried
                omits "Retry answer" retried

            testCase "Status keeps the Host section through loading and refusal"
            <| fun () ->
                let loading = ClientState.create "/project" "draft" |> openPanel PanelKind.Status
                shows "Loading host status…" loading

                let failed =
                    refuse (PanelRouter.activeRequest loading loading.panel.Value).Value loading

                shows "Host status unavailable." failed
        ]
