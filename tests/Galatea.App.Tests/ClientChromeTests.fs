module Galatea.App.ClientChromeTests

open System.Collections.Immutable
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private statusText state =
    StatusPanel.sections (TerminalTheme.createForBackground None) state
    |> List.collect snd
    |> List.map (fun (name, value) -> name + ": " + value.text)
    |> String.concat "\n"

let private session id title =
    {
        group_id = None
        session = id
        selector = id
        title = Some title
        preview = ""
        parent = None
        state = SessionRunState.Running
        stepping = true
        binding =
            {
                provider = None
                model = "fixture"
                reasoning_effort = None
                tools = []
                permission_mode = SessionPermissionMode.Ask
            }
        todos = None
        question = None
        root = id
        profile = None
        workspace = WorkspaceSnapshot.Dir("/project", SnapshotAccess.ReadWrite)
        head = None
        budget_limit = None
        revision = 0L
        instance = "fixture"
        tokens_charged = 4L
        context =
            {
                estimated_tokens = None
                window_tokens = 1000L
            }
    }

let private state () =
    let initial = ClientState.create "/project" "main"

    { initial with
        connection = ConnectionState.Connected
        nowMs = 4000L
        turnTimings = Map.ofList [ "abcd-one", { startedMs = 0L; stepStartedMs = 0L } ]
        sessions =
            QueryResponseFixtures.cached
                [
                    "abcd-one", session "abcd-one" "Fix login"
                    "abcd-two", session "abcd-two" "Fix login"
                ]
        conversations =
            initial.conversations.Add("main", ConversationState.bind "abcd-one" initial.conversations["main"])
    }

let private spanText (spans: Span list) =
    spans |> List.map _.Text |> String.concat ""

let private existingTests =
    [
        testList
            "unit"
            [
                testCase "shell activity preserves missing backend state"
                <| fun () ->
                    let initial = state ()

                    let running =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        shellRunning = Some "shell"
                                    }
                                )
                        }

                    Expect.equal
                        (ClientChrome.execution running)
                        "Shell running; running"
                        "agent activity remains visible"

                    let reader = (running.interaction.reader running.readerKey).Scroll(-1)

                    Expect.stringStarts
                        (ClientChrome.latestLabel
                            0
                            reader
                            { running with
                                connection = ConnectionState.Disconnected
                            })
                        "⠋ ↓"
                        "an offline local shell still runs behind the reader"

                    let missing =
                        { running with
                            sessions = SessionIndex.Empty
                        }

                    Expect.equal
                        (ClientChrome.execution missing)
                        "Shell running; Unavailable"
                        "missing established Session is not idle"

                    let draft =
                        { missing with
                            conversations =
                                missing.conversations.Add(
                                    "main",
                                    { missing.conversations["main"] with
                                        binding = (ClientConversations.fresh "/client").binding
                                    }
                                )
                        }

                    Expect.equal (ClientChrome.execution draft) "Shell running" "new draft has no backend work"

                testCase "Status shows the selected Worktree and the latest host facts for each tool"
                <| fun () ->
                    let initial = state ()
                    let current = (initial.sessions.detail "abcd-one").Value

                    let session =
                        { current with
                            workspace =
                                WorkspaceSnapshot.Worktree(
                                    "/candidate",
                                    "wt-a",
                                    "/repo",
                                    "commit",
                                    SnapshotWorktreeState.Sealed,
                                    Some "A candidate.fs",
                                    SnapshotAccess.ReadWrite
                                )
                        }

                    let task id name facts =
                        { HistoryResponseFixtures.task session.session id id name TaskRunState.Running with
                            facts = Some facts
                        }

                    let records =
                        SessionRecords.addTasks
                            [ task "verify" "shell" (TaskFactsSnapshot.Shell(Some 1, false)) ]
                            SessionRecords.empty

                    let text =
                        statusText
                            { initial with
                                sessions = initial.sessions.observe DetailSource.Read (session)
                                records = Map.ofList [ session.session, records ]
                            }

                    for row in
                        [
                            "Workspace: Worktree · read_write · sealed"
                            "Diff summary: A candidate.fs"
                            "shell · exit_code: 1"
                            "shell · timed_out: false"
                        ] do
                        Expect.stringContains text row "host data visible"

                testCase "host identity preserves drafts and follows the connected instance"
                <| fun () ->
                    let initial, _ =
                        state ()
                        |> (ClientTransition.update 0L) (
                            ClientEvent.Act(
                                ClientAction.SetEditor((EditorKey.Message "main"), TextEditor "unsent draft")
                            )
                        )

                    let current, effects =
                        initial
                        |> (ClientTransition.update 0L) (
                            ClientEvent.Received(ServerFrame.Event(HostEvent.Host { instance = "fixture" }))
                        )

                    Expect.isEmpty effects "host metadata never submits work"

                    Expect.equal current.interaction.editors initial.interaction.editors "greetings retain drafts"

                    let stale, _ =
                        current
                        |> (ClientTransition.update 0L) (
                            ClientEvent.Received(ServerFrame.Event(HostEvent.Host { instance = "old" }))
                        )

                    Expect.equal stale.host current.host "a stale host cannot replace current ownership"

                    let reconnecting, _ =
                        current |> (ClientTransition.update 0L) ClientEvent.Reconnected

                    Expect.isNone reconnecting.host "reconnection waits for fresh host metadata"

                    let refreshed, _ =
                        reconnecting
                        |> (ClientTransition.update 0L) (
                            ClientEvent.Received(ServerFrame.Event(HostEvent.Host { instance = "new" }))
                        )

                    Expect.equal
                        (refreshed.host |> Option.map _.instance)
                        (Some "new")
                        "new connection establishes its own instance"

                testCase "horizon colors distinguish fields and keep disconnection local"
                <| fun _ ->
                    let current = state ()

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    let horizon = BottomChrome.horizonSpans palette 100 0 current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text.Trim() = text.Trim())

                    Expect.isFalse
                        ((spanText horizon).Contains "⠋")
                        "the horizon does not duplicate activity while following"

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"

                    let offline =
                        { current with
                            connection = ConnectionState.Disconnected
                        }

                    let offlineHorizon = BottomChrome.horizonSpans palette 100 0 offline
                    let label = field offlineHorizon "Offline"
                    Expect.equal label.Style.Foreground palette.Attention "connection problem has attention color"

                    for width in [ 1; 2; 18; 38; 78 ] do
                        let text = BottomChrome.horizonSpans palette width 0 offline |> spanText
                        Expect.isLessThanOrEqual (TextWidth.measure text) width "horizon respects cell budget"
                testCase "optional horizon fields use distinct semantic colors"
                <| fun _ ->
                    let original = state ()

                    let snapshot =
                        { (original.sessions.detail "abcd-one").Value with
                            binding =
                                { (original.sessions.detail "abcd-one").Value.binding with
                                    reasoning_effort = Some "high"
                                }
                            context =
                                {
                                    estimated_tokens = Some 620L
                                    window_tokens = 1000L
                                }
                        }

                    let current =
                        { original with
                            sessions = original.sessions.observe DetailSource.Read (snapshot)
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    { original.conversations["main"] with
                                        gitBranchCache =
                                            Some
                                                {
                                                    directory = "/project"
                                                    session = Some "abcd-one"
                                                    branch = Some "topic"
                                                }
                                    }
                                )
                        }

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    let horizon = BottomChrome.horizonSpans palette 180 0 current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text.Trim() = text.Trim())

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"

                    Expect.equal
                        (field horizon "high").Style
                        (TerminalTheme.reasoningEffortStyle palette "high")
                        "active reasoning effort"

                    Expect.equal
                        (field horizon "62%").Style.Foreground
                        palette.Gauge
                        "ordinary context uses the normal gauge"

                    Expect.equal (field horizon " · ").Style.Foreground palette.Muted "separator is secondary"

                    Expect.stringContains
                        (BottomChrome.supporting 80 current).context
                        "project · ⌥ topic"
                        "workspace and branch appear below the composer"

                    Expect.all
                        horizon
                        (fun span -> span.Style.Attributes = TextAttributes.None)
                        "passive horizon fields use ordinary weight"

                    for width in [ 18; 38; 80; 180 ] do
                        Expect.isLessThanOrEqual
                            (BottomChrome.horizonSpans palette width 0 current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored horizon fits with no context estimate"

                        Expect.isLessThanOrEqual
                            (BottomChrome.horizonSpans palette width 0 current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored horizon fits"
                testCase "horizon context gauge color follows thresholds at 85 and 95"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    for estimated, displayed, color in
                        [
                            690L, "69%", palette.Gauge
                            700L, "70%", palette.Gauge
                            840L, "84%", palette.Gauge
                            850L, "85%", palette.GaugeWarning
                            940L, "94%", palette.GaugeWarning
                            950L, "95%", palette.GaugeError
                        ] do
                        let snapshot =
                            { (original.sessions.detail "abcd-one").Value with
                                context =
                                    {
                                        estimated_tokens = Some estimated
                                        window_tokens = 1000L
                                    }
                            }

                        let current =
                            { original with
                                sessions = original.sessions.observe DetailSource.Read (snapshot)
                            }

                        let spans = BottomChrome.horizonSpans palette 120 0 current
                        let context = spans |> List.find (fun span -> span.Text.Trim() = displayed)
                        Expect.equal context.Style.Foreground color (sprintf "context at %d tokens" estimated)
                testCase "state labels keep their colors independently of context"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    for stateName, connected, label, color in
                        [
                            "waiting", true, "Waiting for you", palette.Attention
                            "closed", true, "Closed", palette.Muted
                            "idle", false, "Offline", palette.Attention
                        ] do
                        let snapshot =
                            { (original.sessions.detail "abcd-one").Value with
                                state = (SessionRunState.tryOfKey stateName |> Option.get)
                                context =
                                    {
                                        estimated_tokens = Some 960L
                                        window_tokens = 1000L
                                    }
                            }

                        let current =
                            { original with
                                connection =
                                    (if connected then
                                         ConnectionState.Connected
                                     else
                                         ConnectionState.Disconnected)
                                sessions = original.sessions.observe DetailSource.Read (snapshot)
                            }

                        let horizon = BottomChrome.horizonSpans palette 120 0 current

                        let badge = horizon |> List.find (fun span -> span.Text = label)
                        let pct = horizon |> List.find (fun span -> span.Text.Trim() = "96%")
                        Expect.equal badge.Style.Foreground color (label + " keeps its color")
                        Expect.equal pct.Style.Foreground palette.GaugeError "critical context stays red independently"
                testCase "horizon fits while Status exposes recorded charges"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    for connected in [ true; false ] do
                        let current =
                            { original with
                                connection =
                                    (if connected then
                                         ConnectionState.Connected
                                     else
                                         ConnectionState.Disconnected)
                            }

                        for width in [ 38; 78; 118 ] do
                            let line = BottomChrome.horizonSpans palette width 0 current |> spanText
                            Expect.isLessThanOrEqual (TextWidth.measure line) width "fits terminal cells"

                        Expect.stringContains
                            (statusText current)
                            "fixture"
                            "Status is independent of footer preferences"

                        Expect.stringContains
                            (statusText current)
                            "Charged tokens: 4"
                            "status shows recorded token charges"
                testCase "uncached retained Session is never described as an unadmitted draft"
                <| fun _ ->
                    let initial = ClientState.create "/client" "draft"

                    let selected =
                        { initial with
                            connection = ConnectionState.Connected
                            conversations =
                                initial.conversations.Add(
                                    "draft",
                                    (ConversationState.bind "archived" initial.conversations["draft"])
                                )
                        }

                    let details = statusText selected
                    Expect.stringContains details "Session: archived" "retains selected identity"
                    Expect.stringContains details "Directory: Unavailable" "does not claim client directory"
                    Expect.isFalse (details.Contains "Execution") "execution needs a snapshot"
                    Expect.isFalse (details.Contains "Local draft") "missing metadata is not a local draft"
                testCase "directory abbreviation preserves the final component"
                <| fun _ ->
                    Expect.equal (ClientChrome.directory 16 "/very/long/parent/project") "…/project" "basename survives"
                testCase "duplicate titles have distinct stable identities"
                <| fun _ ->
                    let original = state ()
                    let first = ClientChrome.identity 25 original

                    let second =
                        { original with
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    ((original.conversations["main"]) |> ConversationState.bind ("abcd-two"))
                                )
                        }

                    Expect.notEqual
                        first
                        (ClientChrome.identity 25 second)
                        "same labels still identify distinct targets"

                    Expect.stringContains first "#abcd-o" "prefix grows past collision"
                    Expect.equal (ClientChrome.identity 25 original) first "identity is deterministic"
                testCase "long shared Session prefixes remain distinguishable in compact status"
                <| fun _ ->
                    let initial = state ()
                    let firstId = System.String('a', 40) + "1"
                    let secondId = System.String('a', 40) + "2"

                    let first =
                        { initial with
                            sessions =
                                QueryResponseFixtures.cached
                                    [
                                        firstId, session firstId "Same title"
                                        secondId, session secondId "Same title"
                                    ]
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ((initial.conversations["main"]) |> ConversationState.bind (firstId))
                                )
                        }

                    let second =
                        { first with
                            conversations =
                                first.conversations.Add(
                                    "main",
                                    ((first.conversations["main"]) |> ConversationState.bind (secondId))
                                )
                        }

                    Expect.notEqual
                        (ClientChrome.identity 8 first)
                        (ClientChrome.identity 8 second)
                        "clipping never removes the distinguishing suffix"

                    Expect.stringContains (statusText first) firstId "full backend identity remains inspectable"
                testCase "compact horizon retains disconnection and Status exposes last known details"
                <| fun _ ->
                    let disconnected =
                        { state () with
                            connection = ConnectionState.Disconnected
                        }

                    let palette = TerminalTheme.createForBackground None

                    for width in [ 18; 38; 78; 118 ] do
                        let line = BottomChrome.horizonSpans palette width 0 disconnected |> spanText
                        Expect.isLessThanOrEqual (TextWidth.measure line) width "fits the available columns"

                        Expect.stringContains line "Offline" "connection remains visible"

                    Expect.stringContains
                        (statusText disconnected)
                        "Last known execution: running"
                        "execution is not asserted current"
                testCase "long unicode paths fit without displacing target or horizon metrics"
                <| fun _ ->
                    let initial = state ()

                    let palette = TerminalTheme.createForBackground None

                    let updated =
                        { initial with
                            sessions =
                                initial.sessions.observe
                                    DetailSource.Read
                                    { initial.sessions.detail("abcd-one").Value with
                                        workspace =
                                            WorkspaceSnapshot.Dir(
                                                "/项目/" + System.String('界', 80),
                                                SnapshotAccess.ReadWrite
                                            )
                                    }
                        }

                    let footer = (BottomChrome.supporting 108 updated).context
                    let horizon = BottomChrome.horizonSpans palette 108 0 updated |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure footer) 106 "workspace label fits the footer"

                    Expect.stringContains horizon "fixture" "horizon retains active model"

                    Expect.stringContains
                        (statusText updated)
                        (updated.conversations["main"].Workdir(updated.sessions))
                        "full path is available in Status"
                testCase "waiting uses the current model step and the scrolled horizon owns background activity"
                <| fun _ ->
                    let initial = state ()

                    let step reasoning after text state =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Received(
                                ServerFrame.Event(HostEvent.Delta("abcd-one", after, reasoning, text))
                            ))
                            state
                        |> fst

                    let waiting (state: ClientSnapshot) =
                        let reader = state.interaction.reader state.readerKey
                        let tip = TranscriptPane.transcriptTip reader state
                        let height = (ConversationView.layout false tip.IsSome 80 10 reader).height
                        tip |> Option.filter (fun _ -> height < 10)

                    Expect.equal (waiting initial) (Some "Waiting for model…") "no active block or assistant body yet"
                    let current = (initial.sessions.detail "abcd-one").Value

                    let initial =
                        { initial with
                            sessions =
                                initial.sessions.observe
                                    DetailSource.Read
                                    ({ current with
                                        binding =
                                            { current.binding with
                                                provider = Some "custom-provider"
                                            }
                                    })
                        }

                    let delayed = ClientTransition.update 13000L ClientEvent.Tick initial |> fst

                    Expect.equal (waiting delayed) (Some "Waiting on custom-provider…") "long upstream delay"

                    let emptyDelta = step false None "" initial
                    let emptyDelta = ClientTransition.update 13000L ClientEvent.Tick emptyDelta |> fst

                    Expect.equal (waiting emptyDelta) (Some "Waiting on custom-provider…") "an empty delta is not text"

                    Expect.isNone (waiting (step true None "trace" initial)) "reasoning owns the pulse"
                    Expect.isNone (waiting (step false None "reply" initial)) "assistant body hides waiting"

                    let withReply = step false None "reply" initial
                    let delayedReply = ClientTransition.update 14000L ClientEvent.Tick withReply |> fst
                    Expect.isNone (waiting delayedReply) "assistant text replaces the waiting row after a long delay"

                    let message =
                        HistoryResponseFixtures.assistant "abcd-one" "previous" None 1L "reply" []

                    let settled =
                        ClientTransition.update
                            4100L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Message message)))
                            withReply
                        |> fst

                    Expect.equal
                        (waiting settled)
                        (Some "Waiting for model…")
                        "previous assistant text does not hide a later wait"

                    Expect.isNone
                        (waiting (step false (Some "previous") "next reply" settled))
                        "new body ends the new wait"

                    let key = initial.readerKey
                    let reader = (settled.interaction.reader key).Scroll(-1)

                    let scrolled =
                        ClientTransition.commitPreparedReaders (Map.ofList [ key, reader ]) settled

                    Expect.isNone (waiting scrolled) "scrolled readers have no waiting row"

                    Expect.stringContains
                        (BottomChrome.horizonSpans (TerminalTheme.createForBackground None) 80 0 scrolled
                         |> spanText)
                        "⠋ ↓"
                        "the single pulse moves to the return landmark"

                testCase "an offscreen activity title hands its pulse back to the transcript tip"
                <| fun () ->
                    let initial = state ()

                    let streamed =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Received(
                                ServerFrame.Event(
                                    HostEvent.Delta("abcd-one", None, true, String.replicate 16 "trace\n")
                                )
                            ))
                            initial
                        |> fst

                    let collapsed = streamed.interaction.reader streamed.readerKey
                    let activity = collapsed.Entries |> List.find TranscriptPresentation.isSpinning
                    let expanded = collapsed.SetEntries [ { activity with expanded = true } ]
                    let tip = TranscriptPane.transcriptTip expanded streamed
                    Expect.isSome tip "activity supplies a fallback tip"

                    let collapsed = ConversationView.layout false tip.IsSome 80 6 collapsed
                    Expect.equal collapsed.active (Some activity.id) "the collapsed title owns the pulse"
                    Expect.equal collapsed.height 6 "the visible title leaves the whole viewport for the transcript"

                    let expanded = ConversationView.layout false tip.IsSome 80 6 expanded
                    Expect.isNone expanded.active "the expanded title has scrolled above the viewport"
                    Expect.equal expanded.height 5 "an offscreen title reserves a tip row"
                    Expect.isNone (expanded.reader.HitTest(5, expanded.height)) "the tip row has no transcript hit"

                testCase "pulse cadence follows visible spinners and a single static wait deadline"
                <| fun () ->
                    let waiting = state ()

                    let viewport key =
                        if key = "conversation" then
                            Some
                                {
                                    X = 0
                                    Y = 0
                                    Width = 80
                                    Height = 10
                                }
                        else
                            None

                    let interval state =
                        TranscriptPane.pulseInterval state viewport

                    Expect.equal (interval { waiting with nowMs = 0L }) 12000 "sleep until the wait changes"

                    let almost = { waiting with nowMs = 11900L }
                    Expect.equal (interval almost) 100 "the wait may be exactly one spinner interval"

                    let palette = TerminalTheme.createForBackground None

                    let cells =
                        TranscriptPane.render palette ignore 1 false almost 80 10 id
                        |> ClientAvatarFixture.draw 80 10

                    Expect.isTrue
                        (Array.init cells.Height cells.RowText
                         |> Array.exists (fun row ->
                             row.Contains("⠋ Waiting for model…", System.StringComparison.Ordinal)))
                        "the static tip ignores the current braille animation frame"

                    Expect.equal (interval { waiting with nowMs = 12000L }) 0 "upstream wait needs no more redraws"

                    let streaming =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("abcd-one", None, true, "trace"))))
                            waiting
                        |> fst

                    Expect.equal (interval streaming) 100 "visible reasoning animates"

                    let hidden =
                        { streaming with
                            interaction =
                                { streaming.interaction with
                                    avatar =
                                        Some
                                            { AvatarInteraction.initial with
                                                uiHidden = true
                                            }
                                }
                        }

                    Expect.equal (interval hidden) 0 "hidden UI has no spinner"

                    let covered, _ =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Act(ClientAction.OpenPanel PanelKind.Status))
                            streaming

                    Expect.equal (interval covered) 0 "covering panels suppress the conversation pulse"

                testCase "streaming prose leaves the bottom row free when reasoning scrolls offscreen"
                <| fun () ->
                    let delta reasoning text =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Received(ServerFrame.Event(HostEvent.Delta("abcd-one", None, reasoning, text))))
                        >> fst

                    let reasoning = state () |> delta true "trace"
                    let brief = reasoning |> delta false "First line"
                    let reader = brief.interaction.reader brief.readerKey
                    let visible = TranscriptPane.conversationLayout brief 80 12 reader
                    Expect.isSome visible.active "the visible active header still has an inline spinner"

                    let streamed =
                        brief |> delta false (System.String.Concat(List.replicate 20 "\n\nMore prose"))

                    let reader = streamed.interaction.reader streamed.readerKey

                    Expect.isTrue
                        (reader.Entries |> List.exists TranscriptPresentation.isSpinning)
                        "reasoning is still active"

                    Expect.isNone (TranscriptPane.transcriptTip reader streamed) "prose suppresses the fallback tip"

                    let viewport = TranscriptPane.conversationLayout streamed 80 6 reader
                    Expect.isNone viewport.active "reasoning header is above the live viewport"
                    Expect.isFalse viewport.bottomTip "no reserved bottom row"
                    Expect.equal viewport.height 6 "prose keeps the full viewport"

                    let prepared =
                        ClientTransition.commitReaders
                            (streamed.interaction.readers.Add(streamed.readerKey, viewport.reader))
                            streamed

                    let bounds key =
                        if key = "conversation" then
                            Some { X = 0; Y = 0; Width = 80; Height = 6 }
                        else
                            None

                    Expect.equal
                        (TranscriptPane.pulseInterval prepared bounds)
                        0
                        "prose with offscreen activity has no pulse"

                    Expect.stringContains
                        (Array.last viewport.reader.VisibleRows).text
                        "More prose"
                        "prose fills the last row"

                testCase "the horizon omits default Session titles"
                <| fun _ ->
                    let original = state ()
                    let palette = TerminalTheme.createForBackground None

                    for title in
                        [
                            None
                            Some " "
                            Some "New session"
                            Some "New conversation"
                            Some "Active project"
                        ] do
                        let session =
                            { (original.sessions.detail "abcd-one").Value with
                                title = title
                            }

                        let current =
                            { original with
                                sessions = original.sessions.observe DetailSource.Read (session)
                            }

                        let line = BottomChrome.horizonSpans palette 80 0 current |> spanText

                        Expect.isFalse
                            (line.Contains "New session" || line.Contains "New conversation")
                            "default titles are omitted"

                        Expect.equal
                            (line.Contains "Active project")
                            (title = Some "Active project")
                            "custom identity appears when telemetry leaves group"

                        if title = Some "Active project" then
                            Expect.stringContains
                                (ClientChrome.identity 80 current)
                                "Active project"
                                "custom identity remains available"
                testCase "draft status prefers the host window after rotation at the same key path"
                <| fun () ->
                    let initial = ClientState.create "/project" "draft"

                    let config =
                        Config.parse
                            """{"providers":{"router":{"kind":"openai-compat","key_file":"/keys/router"}},"model":{"provider":"router","model":"custom"}}"""
                        |> Result.defaultWith failtest

                    let defaults = SettingsFixtures.defaults

                    let saved =
                        { defaults.saved.Value with
                            provider = "router"
                            model = "custom"
                            context_window = 128_000L
                        }

                    let project =
                        {
                            workdir = "/project"
                            provider = "router"
                            model = "custom"
                            context_window = Some 128_000L
                            reasoning_effort = None
                        }

                    for overrideModel in [ None; Some project ] do
                        let settings =
                            { defaults with
                                config = config.document
                                saved = Some saved
                                project = overrideModel
                            }

                        let stale: Galatea.App.Common.AvailableModel =
                            {
                                slug = "custom"
                                display_name = "Custom"
                                context_window = Some 512_000L
                                reasoning_levels = None
                                default_reasoning_level = None
                            }

                        let state =
                            initial
                            |> ClientState.applySettings settings
                            |> ClientState.cacheModels (Some settings) "router" [ stale ]

                        let state =
                            { state with
                                projectDefaults = Some("/project", Ok overrideModel)
                            }

                        let draft = ClientConversations.fresh "/project"

                        Expect.stringContains
                            (statusText
                                { state with
                                    conversations = state.conversations.Add("draft", draft)
                                })
                            "Context window: 120k tokens"
                            "host-resolved 128000 minus 8192"

                testCase "draft status subtracts output for project and picker models at million scale"
                <| fun () ->
                    let initial = ClientState.create "/project" "draft"
                    let settings = SettingsFixtures.defaults

                    let config =
                        Config.parse
                            """{"providers":{"deep":{"kind":"openai-compat","base_url":"https://api.deepseek.com/v1","key_env":"KEY"},"openai":{"kind":"openai","key_env":"KEY"}},"model":{"provider":"openai","model":"echo","context_window":32768,"max_tokens":4096}}"""
                        |> Result.defaultWith failtest

                    let settings =
                        { settings with
                            config = config.document
                            project =
                                Some
                                    {
                                        workdir = "/project"
                                        model = "deepseek-flash"
                                        provider = "deep"
                                        reasoning_effort = None
                                        context_window = Some 1_048_576L
                                    }
                        }

                    let current =
                        { ClientState.applySettings settings initial with
                            projectDefaults = Some("/project", Ok settings.project)
                        }

                    let project = ClientConversations.fresh "/project"

                    let render draft =
                        statusText
                            { current with
                                conversations = current.conversations.Add("draft", draft)
                            }

                    Expect.stringContains (render project) "Context window: 1.0M tokens" "project uses usable window"

                    let changed =
                        project
                        |> ConversationState.editDraft (fun draft ->
                            { draft with
                                model = Some "deepseek-reasoner"
                            })

                    Expect.stringContains
                        (render changed)
                        "Context window: 123k tokens"
                        "picker resolves a smaller model"

                    let saved =
                        changed
                        |> ConversationState.editDraft (fun draft -> { draft with provider = Some "openai" })

                    Expect.stringContains
                        (render saved)
                        "Context window: 29k tokens"
                        "destination inherits explicit window and output"

                    for total in [ 1_048_576L; 1_040_384L ] do
                        Expect.equal (ClientChrome.formatTokens total) "1.0M" "chrome"

                testCase
                    "horizon renders model, reasoning effort, and context percentage while details expose full model ID"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let fullModel = "vendor/gpt-6-luna-2026-09-29"

                    let snapshot =
                        { (original.sessions.detail "abcd-one").Value with
                            binding =
                                { (original.sessions.detail "abcd-one").Value.binding with
                                    model = fullModel
                                    reasoning_effort = Some "high"
                                }
                            context =
                                {
                                    estimated_tokens = Some 620L
                                    window_tokens = 1000L
                                }
                        }

                    let current =
                        { original with
                            sessions = original.sessions.observe DetailSource.Read (snapshot)
                        }

                    let wide = BottomChrome.horizonSpans palette 160 0 current |> spanText
                    Expect.stringContains wide "high" "the selected reasoning effort is shown"
                    Expect.stringContains wide "62%" "context is an approximate percentage"

                    let narrow = BottomChrome.horizonSpans palette 80 0 current |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure narrow) 80 "fits ordinary terminal width"
                    Expect.stringContains narrow "62%" "context survives an ordinary horizon"
                    Expect.isFalse (narrow.Contains "working") "main activity stays in the conversation"
                    Expect.stringContains (statusText current) fullModel "full ID is inspectable in Status"
                testCase "unknown context stays hidden and known context fits compact rows"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let unknown = BottomChrome.horizonSpans palette 80 0 original |> spanText
                    Expect.isFalse (unknown.Contains "%") "unknown estimate creates no percentage"

                    let zeroWindow =
                        { original with
                            sessions =
                                original.sessions.observe
                                    DetailSource.Read
                                    ({ (original.sessions.detail "abcd-one").Value with
                                        context =
                                            {
                                                estimated_tokens = Some 620L
                                                window_tokens = 0L
                                            }
                                    })
                        }

                    Expect.isFalse
                        ((BottomChrome.horizonSpans palette 80 0 zeroWindow |> spanText).Contains "%")
                        "a zero window never creates a percentage"

                    let known =
                        { original with
                            sessions =
                                original.sessions.observe
                                    DetailSource.Read
                                    ({ (original.sessions.detail "abcd-one").Value with
                                        context =
                                            {
                                                estimated_tokens = Some 620L
                                                window_tokens = 1000L
                                            }
                                    })
                        }

                    let horizon = BottomChrome.horizonSpans palette 38 0 known |> spanText
                    Expect.stringContains horizon "62%" "known context is visible at compact width"
                    Expect.isLessThanOrEqual (TextWidth.measure horizon) 38 "horizon fits the row"
                testCase "model, reasoning, and context render in a fixed order in horizon"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let current =
                        { original with
                            sessions =
                                original.sessions.observe
                                    DetailSource.Read
                                    ({ (original.sessions.detail "abcd-one").Value with
                                        context =
                                            {
                                                estimated_tokens = Some 620L
                                                window_tokens = 1000L
                                            }
                                        binding =
                                            { (original.sessions.detail "abcd-one").Value.binding with
                                                reasoning_effort = Some "high"
                                            }
                                    })
                        }

                    let line = BottomChrome.horizonSpans palette 120 0 current |> spanText
                    Expect.isTrue (line.IndexOf("fixture") < line.IndexOf("high")) "model precedes reasoning"
                    Expect.isTrue (line.IndexOf("high") < line.IndexOf("62%")) "reasoning precedes context"

                    let closed =
                        { current with
                            sessions =
                                current.sessions.observe
                                    DetailSource.Read
                                    ({ (current.sessions.detail "abcd-one").Value with
                                        state = SessionRunState.Closed
                                    })
                        }

                    Expect.stringContains
                        (BottomChrome.horizonSpans palette 80 0 closed |> spanText)
                        "Closed"
                        "closed state remains explicit in the horizon"
                testCase "permission modes are labeled in the idle footer"
                <| fun _ ->
                    let initial = state ()

                    let withMode mode =
                        { initial with
                            sessions =
                                initial.sessions.observe
                                    DetailSource.Read
                                    ({ (initial.sessions.detail "abcd-one").Value with
                                        binding =
                                            { (initial.sessions.detail "abcd-one").Value.binding with
                                                permission_mode = mode
                                            }
                                    })
                        }

                    for mode, label in
                        [
                            SessionPermissionMode.Ask, "ask"
                            SessionPermissionMode.Auto, "auto"
                            SessionPermissionMode.Plan, "plan"
                            SessionPermissionMode.Bypass, "bypass"
                        ] do
                        let footer = BottomChrome.supporting 120 (withMode mode)
                        Expect.stringContains footer.context label "permission mode has a footer label"
                        let palette = TerminalTheme.createForBackground None
                        let spans = BottomChrome.datumSpans palette 40 (withMode mode)
                        let modeSpan = spans |> List.find (fun span -> span.Text = label)

                        Expect.equal
                            modeSpan.Style.Foreground
                            (ClientChrome.permissionStyle palette mode |> snd)
                            "mode has its own semantic color"

                        let horizon = BottomChrome.horizonSpans palette 120 0 (withMode mode) |> spanText
                        Expect.isFalse (horizon.Contains "Plan · read-only") "horizon has no Plan badge"

                testCase "long title and path keep session identity and fit within 80 columns"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let fullModel = "vendor/gpt-6-luna-2026-09-29"

                    let current =
                        { original with
                            sessions =
                                original.sessions.observe
                                    DetailSource.Read
                                    ({ (original.sessions.detail "abcd-one").Value with
                                        title = Some "Investigate a very long project issue"
                                        workspace =
                                            WorkspaceSnapshot.Dir("/very/long/nested/project", SnapshotAccess.ReadWrite)
                                        binding =
                                            { (original.sessions.detail "abcd-one").Value.binding with
                                                model = fullModel
                                                reasoning_effort = Some "high"
                                            }
                                        context =
                                            {
                                                estimated_tokens = Some 620L
                                                window_tokens = 1000L
                                            }
                                    })
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    { original.conversations["main"] with
                                        gitBranchCache =
                                            Some
                                                {
                                                    directory = "/very/long/nested/project"
                                                    session = Some "abcd-one"
                                                    branch = Some "topic"
                                                }
                                    }
                                )
                        }

                    let horizon = BottomChrome.horizonSpans palette 80 0 current |> spanText

                    Expect.stringContains
                        (statusText current)
                        "Investigate a very long project issue"
                        "Status retains the full title"

                    Expect.stringContains horizon "vendor/gpt-6-lu" "horizon displays active model"
                    Expect.isLessThanOrEqual (TextWidth.measure horizon) 80 "horizon fits"
                testCase "git branch is a separate field after the actual directory"
                <| fun _ ->
                    let original = state ()

                    let current =
                        { original with
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    { original.conversations["main"] with
                                        gitBranchCache =
                                            Some
                                                {
                                                    directory = "/project"
                                                    session = Some "abcd-one"
                                                    branch = Some "topic"
                                                }
                                    }
                                )
                        }

                    let line = (BottomChrome.supporting 100 current).context
                    Expect.stringContains line "project · ⌥ topic" "path and branch are distinct"

                    Expect.stringContains (statusText current) "Git branch: topic" "full Status exposes the branch"
                testCase "home abbreviation uses a path boundary and keeps basename"
                <| fun _ ->
                    let home =
                        System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)

                    Expect.equal (ClientChrome.directory 80 (home + "/project")) "~/project" "home is abbreviated"

                    Expect.equal
                        (ClientChrome.directory 80 (home + "mate/project"))
                        (home + "mate/project")
                        "a sibling prefix is not home"

                    Expect.equal
                        (ClientChrome.directory 12 (home + "/deep/parent/project"))
                        "…/project"
                        "middle collapses and preserves basename"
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
            "chrome presentation/unit"
            [
                testCase "all permission modes share prompt and datum colors without a horizon badge"
                <| fun () ->
                    for mode, label, color in
                        [
                            SessionPermissionMode.Auto, "auto", palette.Accent
                            SessionPermissionMode.Ask, "ask", palette.SecondaryAccent
                            SessionPermissionMode.Plan, "plan", palette.Attention
                            SessionPermissionMode.Bypass, "bypass", palette.Error
                        ] do
                        for runState, stepping in
                            [
                                SessionRunState.Idle, false
                                SessionRunState.Running, false
                                SessionRunState.Running, true
                            ] do
                            for width in [ 20; 40; 80; 100; 120 ] do
                                let state =
                                    ready ()
                                    |> note (
                                        ServerFrame.Event(
                                            HostEvent.Session
                                                { session with
                                                    state = runState
                                                    stepping = stepping
                                                    binding =
                                                        { session.binding with
                                                            permission_mode = mode
                                                        }
                                                }
                                        )
                                    )

                                let buffer, tree = render width 40 false state
                                let editor = bounds ComposerControl.Editor.key tree
                                let datum = bounds "footer.supporting" tree
                                let horizon = bounds "composer:horizon" tree
                                let line = buffer.RowText datum.Y
                                Expect.stringContains line label "mode survives narrow widths"
                                Expect.equal buffer[editor.X, editor.Y].Text "❯" "normal prompt glyph"
                                Expect.equal buffer[editor.X, editor.Y].Style.Foreground color "prompt semantic color"
                                let x = line.IndexOf(label, StringComparison.Ordinal)
                                Expect.equal buffer[x, datum.Y].Style.Foreground color "datum matches prompt"

                                Expect.isFalse
                                    ((buffer.RowText horizon.Y).Contains "Plan · read-only")
                                    "Plan has no duplicate top badge"
                testCase "delegated task previews only appear for active children while parent chips persist"
                <| fun () ->
                    let child =
                        { session with
                            session = "child"
                            selector = "child"
                            parent = Some session.session
                            title = None
                            preview = "Inspect ownership bug"
                            state = SessionRunState.Running
                        }

                    for runState in [ SessionRunState.Running; SessionRunState.Waiting ] do
                        let state =
                            ready ()
                            |> note (ServerFrame.Event(HostEvent.Session { child with state = runState }))

                        let buffer, tree = render 120 40 false state
                        let chip = bounds "strip.child:child" tree
                        let line = buffer.RowText chip.Y

                        Expect.stringContains
                            line
                            "Inspect ownersh"
                            "delegated prompt excerpt comes from backend preview"

                        Expect.isFalse (line.Contains "New session") "preview replaces empty title fallback"

                        let idle =
                            state
                            |> note (
                                ServerFrame.Event(
                                    HostEvent.Session
                                        { child with
                                            state = SessionRunState.Idle
                                        }
                                )
                            )

                        let _, tree = render 120 40 false idle

                        Expect.isNone
                            (UiLayout.tryFind (fun node -> node.Element.Key = "strip.child:child") tree)
                            "idle child leaves strip"

                        Expect.isEmpty (ClientChrome.childSessions idle) "horizon uses the same active set"

                    for runState in [ SessionRunState.Idle; SessionRunState.Closed ] do
                        let state =
                            ready ()
                            |> note (ServerFrame.Event(HostEvent.Session { child with state = runState }))
                            |> act (ClientAction.SelectSession "child")

                        let _, tree = render 120 40 false state
                        bounds "strip.parent" tree |> ignore
                testCase "list selection uses an accent cursor and bold text with quiet headings"
                <| fun () ->
                    let list =
                        Ui.listBox
                            {
                                Items = [ "Section"; "Choice" ] |> ImmutableArray.CreateRange
                                SectionHeaders = set[0]
                                Dividers = Set.empty
                                ActivateOnClick = true
                                StyledRanges = Map.empty
                                ValueColumns = ImmutableArray.Empty
                                ActiveWhenUnfocused = false
                                ViewKey = None
                                Selected = 1
                                OnFocus = ignore
                                OnActivate = ignore
                            }
                        |> Ui.key "list"

                    let ansi =
                        TerminalTheme.createForCapabilities
                            { TerminalCapabilities.Unknown with
                                Background = Some(18uy, 20uy, 26uy)
                                Output =
                                    { TerminalCapabilities.Unknown.Output with
                                        ColorDepth = Palette16
                                    }
                            }

                    for palette in [ palette; TerminalTheme.createForBackground None; ansi ] do
                        let rect = { X = 0; Y = 0; Width = 30; Height = 2 }
                        let tree = UiLayout.arrange UiViewState.Empty "list" list rect rect
                        let buffer = CellBuffer(30, 2)

                        UiDraw.draw
                            (TerminalTheme.theme palette)
                            UiViewState.Empty
                            "list"
                            (HashSet<Arranged>(HashIdentity.Reference))
                            ValueNone
                            Style.Default
                            buffer
                            tree
                        |> ignore

                        Expect.equal
                            buffer[2, 0].Style.Foreground
                            palette.SectionHeader
                            "section headings use the header role"

                        Expect.isTrue
                            ((buffer[2, 0].Style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                            "headings retain typographic weight"

                        Expect.equal buffer[0, 1].Text "❯" "crisp cursor"

                        Expect.equal
                            buffer[0, 1].Style.Foreground
                            palette.SecondaryAccent
                            "cursor carries the identity accent"

                        Expect.equal
                            buffer[2, 1].Style.Foreground
                            palette.Foreground
                            "selected text uses the foreground"

                        Expect.isTrue
                            ((buffer[2, 1].Style.Attributes &&& TextAttributes.Bold = TextAttributes.Bold))
                            "selection uses weight"

                        if palette.SelectionTint = Color.Default then
                            Expect.equal
                                buffer[2, 1].Style.Background
                                Color.Default
                                "ANSI selection stays on native canvas"

                            Expect.isTrue
                                ((buffer[2, 1].Style.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))
                                "ANSI selection has an inverse-text fallback"

                            Expect.isFalse
                                ((buffer[29, 1].Style.Attributes &&& TextAttributes.Reverse = TextAttributes.Reverse))
                                "fallback never inverts the whole row"
                        else
                            Expect.notEqual
                                buffer[2, 1].Style.Background
                                palette.Selection
                                "OSC 11 selection uses a subtle tint"
                testCase "native composer and its symmetric hairlines keep terminal background"
                <| fun () ->
                    let state = ready ()
                    let buffer, tree = render 100 24 false state
                    let editor = bounds ComposerControl.Editor.key tree
                    Expect.equal (bounds "composer:horizon" tree).Y (editor.Y - 1) "top frame hugs editor"

                    Expect.equal
                        (bounds "footer.supporting" tree).Y
                        (editor.Y + editor.Height)
                        "datum closes immediately below"

                    Expect.stringStarts
                        (buffer.RowText editor.Y)
                        "❯ Message Galatea"
                        "placeholder starts at the prompt width"

                    for y in editor.Y - 1 .. editor.Y + editor.Height do
                        for x in 0..99 do
                            Expect.equal buffer[x, y].Style.Background Color.Default "native canvas stays native"
                testCase "context gauge thresholds and compact telemetry fill the horizon"
                <| fun () ->
                    let horizon ratio =
                        ready ()
                        |> note (
                            ServerFrame.Event(
                                HostEvent.Session
                                    { session with
                                        context =
                                            { session.context with
                                                estimated_tokens = Some ratio
                                            }
                                    }
                            )
                        )
                        |> BottomChrome.horizonSpans palette 100 0

                    for tokens, color in
                        [
                            84000L, palette.Gauge
                            85000L, palette.GaugeWarning
                            95000L, palette.GaugeError
                        ] do
                        let spans = horizon tokens

                        Expect.equal
                            (spans |> List.find (fun span -> span.Text.Contains "▰")).Style.Foreground
                            color
                            "gauge pressure threshold"

                        Expect.equal (spansText spans |> TextWidth.measure) 100 "full-width optical instrument"

                    for tokens, percent in [ 9000L, "9%"; 99000L, "99%"; 100000L, "100%" ] do
                        let spans = horizon tokens
                        Expect.stringContains (spansText spans) (" · " + percent + " · ") "compact percentage"
                        Expect.equal (spansText spans |> TextWidth.measure) 100 "the track still fills the row"

                    Expect.stringContains
                        (horizon 18000L |> spansText)
                        " · 12k tok"
                        "unbudgeted tokens follow a single separator"
                testCase "empty draft retains the landing hero under slash and omni overlays"
                <| fun () ->
                    let initial = ClientState.create "/project" "draft"

                    for shown in
                        [
                            initial |> act ClientAction.ToggleOmniPalette
                            initial
                            |> act (ClientAction.SetEditor(EditorKey.Message "draft", TextEditor "/"))
                        ] do
                        let _, tree = render 100 40 false shown

                        let rec conversation (node: Arranged) =
                            if node.Element.Key = "conversation" then
                                Some node
                            else
                                node.Children |> List.tryPick conversation

                        let node =
                            conversation tree
                            |> Option.defaultWith (fun () -> failtest "missing conversation")

                        let buffer = CellBuffer(100, 40)

                        match node.Element.Node with
                        | Canvas spec -> spec.Draw(Painter(buffer, node.Bounds, node.Bounds))
                        | _ -> failtest "expected the landing canvas"

                        let screen =
                            [ for y in 0 .. buffer.Height - 1 -> buffer.RowText y ] |> String.concat "\n"

                        Expect.stringContains
                            screen
                            "/ commands · @ files · ! shell · ? shortcuts"
                            "current landing hints survive overlays"

                        Expect.isFalse (screen.Contains "@ reference") "obsolete sigil hints are absent"
            ]


module private ContextBar =

    open System
    open System.Collections.Generic
    open System.IO
    open System.Text.Json.Nodes
    open Expecto
    open Galatea.App.Common
    open Galatea.Protocol
    open Galatea.Terminal
    open Galatea.Tui

    open Galatea.App.ClientPanelScreenTestFixture

    let tests =
        testList
            "context bar/unit"
            [
                testCase "Context bar segments fill the window, distinguish six portions, and reserve output"
                <| fun () ->
                    let value =
                        { QueryResponseFixtures.context with
                            context_window = 200000L
                            usable_window = 184000L
                            reserved_output = 16000L
                            estimated_input = 92000L
                            system_instructions_tokens = 10000L
                            builtin_tools_tokens = 20000L
                            mcp_tools_tokens = 0L
                            user_tokens = 30000L
                            assistant_tokens = 10000L
                            summary_and_notices_tokens = 0L
                            tool_results_tokens = 22000L
                        }

                    let segments = ContextPanel.segments 100 value
                    Expect.equal (List.sumBy snd segments) 100 "fills exactly one window"

                    Expect.equal
                        (List.map fst segments)
                        [ '▓'; '█'; '▒'; '▥'; '░'; '╳' ]
                        "categories have distinct glyphs"

                    Expect.equal (segments |> List.last |> snd) 8 "reserved output is distinct from free usable space"

                    let state =
                        initial ()
                        |> ClientConversations.change "draft" (fun view ->
                            (view |> ConversationState.bind ("context-session")))
                        |> PanelRouter.openPanel (PanelPage.Context(Some value))

                    let actions = ResizeArray<ClientAction>()
                    let screen, tree = frame 110 32 actions.Add state
                    Expect.stringContains screen "reserved output" "visual legend"
                    Expect.stringContains screen "(92k / 184k usable)" "header uses compact tokens"
                    Expect.isFalse (screen.Contains "[Compact]") "compact is in the keybar"
                    Expect.isFalse (screen.Contains "[Tools]") "tools is in the keybar"
                    let lines = screen.Split('\n')
                    let breakdown = lines |> Array.findIndex (fun line -> line.Contains "Breakdown")
                    let spend = lines |> Array.findIndex (fun line -> line.Contains "Session spend")
                    Expect.isLessThan breakdown spend "spend follows breakdown vertically"
                    Expect.stringContains screen "cache" "cache summary in title"

                    let bindings = configured (find (state.panel.Value.ControlKey "scroll") tree)

                    for key in [ "c"; "t" ] do
                        bindings.TryFind(KeyChord.tryParse key |> Option.get)
                        |> Option.get
                        |> fun action -> action ()

                    let flattened =
                        actions
                        |> Seq.collect (function
                            | ClientAction.PanelGesture(_, actions) -> actions
                            | action -> [ action ])
                        |> Seq.toList

                    Expect.contains
                        flattened
                        (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.Context ContextMsg.Compact))
                        "c compacts directly"

                    Expect.contains
                        flattened
                        (ClientAction.PanelMessage(state.panel.Value.scope, PanelMsg.Context ContextMsg.BrowseTools))
                        "t opens tools directly"
            ]


let tests =
    testList "client chrome" (existingTests @ [ Presentation.tests; ContextBar.tests ])
