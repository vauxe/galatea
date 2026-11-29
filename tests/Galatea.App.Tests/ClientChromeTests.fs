module Galatea.App.ClientChromeTests

open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private statusText state =
    StatusPanel.sections state
    |> List.collect snd
    |> List.map (fun (name, value) -> name + ": " + value.text)
    |> String.concat "\n"

let private session id title =
    { session = id
      selector = id
      title = Some title
      preview = ""
      parent = None
      state = SessionRunState.Running
      stepping = true
      binding =
        { provider = None
          model = "fixture"
          reasoning_effort = None
          workdir = "/project"
          tools = []
          permission_mode = SessionPermissionMode.Ask }
      question = None
      root = id
      profile = None
      workspace_write = None
      head = None
      budget_limit = None
      instance = "fixture"
      tokens_charged = 4L
      context =
        { estimated_tokens = None
          window_tokens = 1000L } }

let private state () =
    let initial = ClientState.create "/project" "main"

    { initial with
        connected = true
        nowMs = 4000L
        turnTimings = Map.ofList [ "abcd-one", { startedMs = 0L; stepStartedMs = 0L } ]
        sessions =
            Map.ofList
                [ "abcd-one", session "abcd-one" "Fix login"
                  "abcd-two", session "abcd-two" "Fix login" ]
        conversations =
            initial.conversations.Add(
                "main",
                ((initial.conversations["main"])
                 |> ConversationState.bind ("abcd-one")
                 |> ConversationState.modelChoice (BindingChoice.Inherited(Some "fixture")))
            ) }

let private spanText (spans: Span list) =
    spans |> List.map _.Text |> String.concat ""

let tests =
    testList
        "client chrome"
        [ testList
              "unit"
              [ testCase "shell activity preserves missing backend state"
                <| fun () ->
                    let initial = state ()

                    let running =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        shellRunning = Some "shell" }
                                ) }

                    Expect.equal
                        (ClientChrome.execution running)
                        "Shell running; running"
                        "agent activity remains visible"

                    let reader = (running.interaction.reader running.readerKey).Scroll(-1)

                    Expect.stringStarts
                        (ClientChrome.latestLabel 0 reader { running with connected = false })
                        "⠋ ↓"
                        "an offline local shell still runs behind the reader"

                    let missing = { running with sessions = Map.empty }

                    Expect.equal
                        (ClientChrome.execution missing)
                        "Shell running; Unavailable"
                        "missing established Session is not idle"

                    let draft =
                        { missing with
                            conversations =
                                missing.conversations.Add(
                                    "main",
                                    ConversationState.unbind missing.conversations["main"]
                                ) }

                    Expect.equal (ClientChrome.execution draft) "Shell running" "new draft has no backend work"

                testCase "host mode stays out of Status and the horizon"
                <| fun () ->
                    let initial, _ =
                        state ()
                        |> (ClientTransition.update 0L) (
                            ClientEvent.Act(
                                ClientAction.SetEditor((EditorKey.Message "main"), TextEditor "unsent draft")
                            )
                        )

                    for mode in [ HostMode.Standalone; HostMode.Shared ] do
                        let current, effects =
                            initial
                            |> (ClientTransition.update 0L) (
                                ClientEvent.Received(Notification.Host { instance = "fixture"; mode = mode })
                            )

                        Expect.isEmpty effects "host metadata never submits work"

                        Expect.equal
                            current.interaction.editors
                            initial.interaction.editors
                            "mode updates retain drafts"

                        for width in [ 32; 80; 120 ] do
                            let horizon =
                                ClientChrome.horizonSpans (TerminalTheme.createForBackground None) width 0 current
                                |> List.map _.Text
                                |> String.concat ""

                            for hidden in [ "Standalone"; "Shared" ] do
                                Expect.isFalse (horizon.Contains hidden) "launch mode stays out of the horizon"

                        let quit =
                            ClientCommands.registry
                            |> List.find (fun command -> command.action = ClientAction.Quit)

                        Expect.equal quit.purpose "Exit Galatea" "Quit has one label across host modes"

                        Expect.isFalse ((statusText current).Contains "Launch mode") "Status omits internal host mode"
                        Expect.isFalse ((statusText current).Contains "Quit") "Status omits exit help"

                        let stale, _ =
                            current
                            |> (ClientTransition.update 0L) (
                                ClientEvent.Received(Notification.Host { instance = "old"; mode = mode })
                            )

                        Expect.equal stale.host current.host "a stale host cannot replace current ownership"

                        let reconnecting, _ =
                            current |> (ClientTransition.update 0L) ClientEvent.Reconnected

                        Expect.isNone reconnecting.host "reconnection waits for fresh host metadata"

                        let refreshed, _ =
                            reconnecting
                            |> (ClientTransition.update 0L) (
                                ClientEvent.Received(Notification.Host { instance = "new"; mode = mode })
                            )

                        Expect.equal
                            (refreshed.host |> Option.map _.instance)
                            (Some "new")
                            "new connection establishes its own instance"

                testCase "horizon colors distinguish fields and keep disconnection local"
                <| fun _ ->
                    let current = state ()

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    let horizon = ClientChrome.horizonSpans palette 100 0 current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text.Trim() = text.Trim())

                    Expect.isFalse
                        ((spanText horizon).Contains "⠋")
                        "the horizon does not duplicate activity while following"

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"

                    let offline = { current with connected = false }
                    let offlineHorizon = ClientChrome.horizonSpans palette 100 0 offline
                    let label = field offlineHorizon "Offline"
                    Expect.equal label.Style.Foreground palette.Attention "connection problem has attention color"

                    for width in [ 1; 2; 18; 38; 78 ] do
                        let text = ClientChrome.horizonSpans palette width 0 offline |> spanText
                        Expect.isLessThanOrEqual (TextWidth.measure text) width "horizon respects cell budget"
                testCase "optional horizon fields use distinct semantic colors"
                <| fun _ ->
                    let original = state ()

                    let snapshot =
                        { original.sessions["abcd-one"] with
                            binding =
                                { original.sessions["abcd-one"].binding with
                                    reasoning_effort = Some "high" }
                            context =
                                { estimated_tokens = Some 620L
                                  window_tokens = 1000L } }

                    let current =
                        { original with
                            sessions = original.sessions.Add("abcd-one", snapshot)
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    { original.conversations["main"] with
                                        gitBranchCache = Some("/project", Some "abcd-one", Some "topic") }
                                ) }

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    let horizon = ClientChrome.horizonSpans palette 180 0 current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text.Trim() = text.Trim())

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"
                    Expect.equal (field horizon "high").Style.Foreground palette.Muted "reasoning is secondary"
                    Expect.equal (field horizon "62%").Style.Foreground palette.Muted "ordinary context is secondary"
                    Expect.equal (field horizon " · ").Style.Foreground palette.Muted "separator is secondary"

                    Expect.stringContains
                        (ClientBottomPane.supporting 80 current).context
                        "project · ⌥ topic"
                        "workspace and branch appear below the composer"

                    Expect.all
                        horizon
                        (fun span -> span.Style.Attributes = TextAttributes.None)
                        "passive horizon fields use ordinary weight"

                    for width in [ 18; 38; 80; 180 ] do
                        Expect.isLessThanOrEqual
                            (ClientChrome.horizonSpans palette width 0 current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored horizon fits with no context estimate"

                        Expect.isLessThanOrEqual
                            (ClientChrome.horizonSpans palette width 0 current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored horizon fits"
                testCase "horizon context gauge color follows thresholds at 70, 85, and 95"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    for estimated, displayed, color in
                        [ 690L, "69%", palette.Muted
                          700L, "70%", palette.Accent
                          840L, "84%", palette.Accent
                          850L, "85%", palette.Attention
                          940L, "94%", palette.Attention
                          950L, "95%", palette.Error ] do
                        let snapshot =
                            { original.sessions["abcd-one"] with
                                context =
                                    { estimated_tokens = Some estimated
                                      window_tokens = 1000L } }

                        let current =
                            { original with
                                sessions = original.sessions.Add("abcd-one", snapshot) }

                        let spans = ClientChrome.horizonSpans palette 120 0 current
                        let context = spans |> List.find (fun span -> span.Text.Trim() = displayed)
                        Expect.equal context.Style.Foreground color (sprintf "context at %d tokens" estimated)
                testCase "state labels keep their colors independently of context"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground (Some(18uy, 20uy, 26uy))

                    for stateName, _blockedCalls, connected, label, color in
                        [ "waiting", [], true, "Waiting for you", palette.Attention
                          "closed", [], true, "Closed", palette.Muted
                          "idle", [], false, "Offline", palette.Attention ] do
                        let snapshot =
                            { original.sessions["abcd-one"] with
                                state = (SessionRunState.tryOfKey stateName |> Option.get)
                                context =
                                    { estimated_tokens = Some 960L
                                      window_tokens = 1000L } }

                        let current =
                            { original with
                                connected = connected
                                sessions = original.sessions.Add("abcd-one", snapshot) }

                        let horizon = ClientChrome.horizonSpans palette 120 0 current

                        let badge = horizon |> List.find (fun span -> span.Text = label)
                        let pct = horizon |> List.find (fun span -> span.Text.Trim() = "96%")
                        Expect.equal badge.Style.Foreground color (label + " keeps its color")
                        Expect.equal pct.Style.Foreground palette.Error "critical context stays red independently"
                testCase "horizon fits while Status exposes recorded charges"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    for connected in [ true; false ] do
                        let current =
                            { original with
                                connected = connected
                                attention = Set.ofList [ "abcd-one"; "abcd-two" ] }

                        for width in [ 38; 78; 118 ] do
                            let line = ClientChrome.horizonSpans palette width 0 current |> spanText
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
                            connected = true
                            conversations =
                                initial.conversations.Add(
                                    "draft",
                                    ({ initial.conversations["draft"] with
                                        workdir = "" }
                                     |> ConversationState.bind ("archived"))
                                ) }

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
                                ) }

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
                                Map.ofList
                                    [ firstId, session firstId "Same title"
                                      secondId, session secondId "Same title" ]
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    ((initial.conversations["main"]) |> ConversationState.bind (firstId))
                                ) }

                    let second =
                        { first with
                            conversations =
                                first.conversations.Add(
                                    "main",
                                    ((first.conversations["main"]) |> ConversationState.bind (secondId))
                                ) }

                    Expect.notEqual
                        (ClientChrome.identity 8 first)
                        (ClientChrome.identity 8 second)
                        "clipping never removes the distinguishing suffix"

                    Expect.stringContains (statusText first) firstId "full backend identity remains inspectable"
                testCase "compact horizon retains disconnection and Status exposes last known details"
                <| fun _ ->
                    let disconnected = { state () with connected = false }

                    let palette = TerminalTheme.createForBackground None

                    for width in [ 18; 38; 78; 118 ] do
                        let line = ClientChrome.horizonSpans palette width 0 disconnected |> spanText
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
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        workdir = "/项目/" + System.String('界', 80) }
                                ) }

                    let footer = (ClientBottomPane.supporting 108 updated).context
                    let horizon = ClientChrome.horizonSpans palette 108 0 updated |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure footer) 106 "workspace label fits the footer"

                    Expect.stringContains horizon "fixture" "horizon retains active model"

                    Expect.stringContains
                        (statusText updated)
                        updated.conversations["main"].workdir
                        "full path is available in Status"
                testCase "waiting uses the current model step and the scrolled horizon owns background activity"
                <| fun _ ->
                    let initial = state ()

                    let step reasoning after text state =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Received(Notification.Delta("abcd-one", after, reasoning, text)))
                            state
                        |> fst

                    let waiting (state: ClientSnapshot) =
                        let reader = state.interaction.reader state.readerKey
                        let tip = ClientChrome.transcriptTip reader state
                        let height = (ConversationView.layout false tip.IsSome 80 10 reader).height
                        tip |> Option.filter (fun _ -> height < 10)

                    Expect.equal (waiting initial) (Some "Waiting for model…") "no active block or assistant body yet"
                    Expect.isNone (waiting (step true None "trace" initial)) "reasoning owns the pulse"
                    Expect.isNone (waiting (step false None "reply" initial)) "assistant body hides waiting"

                    let withReply = step false None "reply" initial

                    let message =
                        HistoryResponseFixtures.assistant "abcd-one" "previous" None 1L "reply" []

                    let settled =
                        ClientTransition.update 4100L (ClientEvent.Received(Notification.Message message)) withReply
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
                        ClientTransition.update 4200L (ClientEvent.Act(ClientAction.SetReader(key, reader))) settled
                        |> fst

                    Expect.isNone (waiting scrolled) "scrolled readers have no waiting row"

                    Expect.stringContains
                        (ClientChrome.horizonSpans (TerminalTheme.createForBackground None) 80 0 scrolled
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
                                Notification.Delta("abcd-one", None, true, String.replicate 16 "trace\n")
                            ))
                            initial
                        |> fst

                    let collapsed = streamed.interaction.reader streamed.readerKey
                    let activity = collapsed.Entries |> List.find TranscriptPresentation.isSpinning
                    let expanded = collapsed.SetEntries [ { activity with expanded = true } ]
                    let tip = ClientChrome.transcriptTip expanded streamed
                    Expect.isSome tip "activity supplies a fallback tip"

                    let collapsed = ConversationView.layout false tip.IsSome 80 6 collapsed
                    Expect.equal collapsed.active (Some activity.id) "the collapsed title owns the pulse"
                    Expect.equal collapsed.height 6 "the visible title leaves the whole viewport for the transcript"

                    let expanded = ConversationView.layout false tip.IsSome 80 6 expanded
                    Expect.isNone expanded.active "the expanded title has scrolled above the viewport"
                    Expect.equal expanded.height 5 "an offscreen title reserves a tip row"
                    Expect.isNone (expanded.reader.HitTest(5, expanded.height)) "the tip row has no transcript hit"

                testCase "streaming prose leaves the bottom row free when reasoning scrolls offscreen"
                <| fun () ->
                    let delta reasoning text =
                        ClientTransition.update
                            4000L
                            (ClientEvent.Received(Notification.Delta("abcd-one", None, reasoning, text)))
                        >> fst

                    let reasoning = state () |> delta true "trace"
                    let brief = reasoning |> delta false "First line"
                    let reader = brief.interaction.reader brief.readerKey
                    let visible = ClientChrome.conversationLayout brief 80 12 reader
                    Expect.isSome visible.active "the visible active header still has an inline spinner"

                    let streamed =
                        brief |> delta false (System.String.Concat(List.replicate 20 "\n\nMore prose"))

                    let reader = streamed.interaction.reader streamed.readerKey

                    Expect.isTrue
                        (reader.Entries |> List.exists TranscriptPresentation.isSpinning)
                        "reasoning is still active"

                    Expect.isNone (ClientChrome.transcriptTip reader streamed) "prose suppresses the fallback tip"

                    let viewport = ClientChrome.conversationLayout streamed 80 6 reader
                    Expect.isNone viewport.active "reasoning header is above the live viewport"
                    Expect.isFalse viewport.bottomTip "no reserved bottom row"
                    Expect.equal viewport.height 6 "prose keeps the full viewport"

                    Expect.stringContains
                        (Array.last viewport.reader.VisibleRows).text
                        "More prose"
                        "prose fills the last row"

                testCase "the horizon omits default Session titles"
                <| fun _ ->
                    let original = state ()
                    let palette = TerminalTheme.createForBackground None

                    for title in
                        [ None
                          Some " "
                          Some "New session"
                          Some "New conversation"
                          Some "Active project" ] do
                        let session =
                            { original.sessions["abcd-one"] with
                                title = title }

                        let current =
                            { original with
                                sessions = original.sessions.Add(session.session, session) }

                        let line = ClientChrome.horizonSpans palette 80 0 current |> spanText

                        Expect.isFalse
                            (line.Contains "New session" || line.Contains "New conversation")
                            "default titles are omitted"

                        Expect.equal
                            (line.Contains "Active project")
                            (title = Some "Active project")
                            "custom identity appears when telemetry leaves room"

                        if title = Some "Active project" then
                            Expect.stringContains
                                (ClientChrome.identity 80 current)
                                "Active project"
                                "custom identity remains available"
                testCase
                    "horizon renders model, reasoning effort, and context percentage while details expose full model ID"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let fullModel = "vendor/gpt-6-luna-2026-09-29"

                    let snapshot =
                        { original.sessions["abcd-one"] with
                            binding =
                                { original.sessions["abcd-one"].binding with
                                    model = fullModel
                                    reasoning_effort = Some "high" }
                            context =
                                { estimated_tokens = Some 620L
                                  window_tokens = 1000L } }

                    let current =
                        { original with
                            sessions = original.sessions.Add("abcd-one", snapshot) }

                    let wide = ClientChrome.horizonSpans palette 160 0 current |> spanText
                    Expect.stringContains wide "high" "the selected reasoning effort is shown"
                    Expect.stringContains wide "62%" "context is an approximate percentage"

                    let narrow = ClientChrome.horizonSpans palette 80 0 current |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure narrow) 80 "fits ordinary terminal width"
                    Expect.stringContains narrow "62%" "context survives an ordinary horizon"
                    Expect.isFalse (narrow.Contains "working") "main activity stays in the conversation"
                    Expect.stringContains (statusText current) fullModel "full ID is inspectable in Status"
                testCase "unknown context stays hidden and known context fits compact rows"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let unknown = ClientChrome.horizonSpans palette 80 0 original |> spanText
                    Expect.isFalse (unknown.Contains "%") "unknown estimate creates no percentage"

                    let zeroWindow =
                        { original with
                            sessions =
                                original.sessions.Add(
                                    "abcd-one",
                                    { original.sessions["abcd-one"] with
                                        context =
                                            { estimated_tokens = Some 620L
                                              window_tokens = 0L } }
                                ) }

                    Expect.isFalse
                        ((ClientChrome.horizonSpans palette 80 0 zeroWindow |> spanText).Contains "%")
                        "a zero window never creates a percentage"

                    let known =
                        { original with
                            sessions =
                                original.sessions.Add(
                                    "abcd-one",
                                    { original.sessions["abcd-one"] with
                                        context =
                                            { estimated_tokens = Some 620L
                                              window_tokens = 1000L } }
                                ) }

                    let horizon = ClientChrome.horizonSpans palette 38 0 known |> spanText
                    Expect.stringContains horizon "62%" "known context is visible at compact width"
                    Expect.isLessThanOrEqual (TextWidth.measure horizon) 38 "horizon fits the row"
                testCase "model, reasoning, and context render in a fixed order in horizon"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let current =
                        { original with
                            sessions =
                                original.sessions.Add(
                                    "abcd-one",
                                    { original.sessions["abcd-one"] with
                                        context =
                                            { estimated_tokens = Some 620L
                                              window_tokens = 1000L }
                                        binding =
                                            { original.sessions["abcd-one"].binding with
                                                reasoning_effort = Some "high" } }
                                ) }

                    let line = ClientChrome.horizonSpans palette 120 0 current |> spanText
                    Expect.isTrue (line.IndexOf("fixture") < line.IndexOf("high")) "model precedes reasoning"
                    Expect.isTrue (line.IndexOf("high") < line.IndexOf("62%")) "reasoning precedes context"

                    let closed =
                        { current with
                            sessions =
                                current.sessions.Add(
                                    "abcd-one",
                                    { current.sessions["abcd-one"] with
                                        state = SessionRunState.Closed }
                                ) }

                    Expect.stringContains
                        (ClientChrome.horizonSpans palette 80 0 closed |> spanText)
                        "Closed"
                        "closed state remains explicit in the horizon"
                testCase "permission modes are labeled in the idle footer"
                <| fun _ ->
                    let initial = state ()

                    let withMode mode =
                        { initial with
                            sessions =
                                initial.sessions.Add(
                                    "abcd-one",
                                    { initial.sessions["abcd-one"] with
                                        binding =
                                            { initial.sessions["abcd-one"].binding with
                                                permission_mode = mode } }
                                ) }

                    for mode, label in
                        [ SessionPermissionMode.Ask, "ask"
                          SessionPermissionMode.Auto, "auto"
                          SessionPermissionMode.Bypass, "bypass permissions" ] do
                        let footer = ClientBottomPane.supporting 120 (withMode mode)
                        Expect.stringContains footer.context label "permission mode has a footer label"

                testCase "long title and path keep session identity and fit within 80 columns"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let fullModel = "vendor/gpt-6-luna-2026-09-29"

                    let current =
                        { original with
                            sessions =
                                original.sessions.Add(
                                    "abcd-one",
                                    { original.sessions["abcd-one"] with
                                        title = Some "Investigate a very long project issue"
                                        binding =
                                            { original.sessions["abcd-one"].binding with
                                                model = fullModel
                                                reasoning_effort = Some "high" }
                                        context =
                                            { estimated_tokens = Some 620L
                                              window_tokens = 1000L } }
                                )
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    { original.conversations["main"] with
                                        workdir = "/very/long/nested/project"
                                        gitBranchCache =
                                            Some("/very/long/nested/project", Some "abcd-one", Some "topic") }
                                ) }

                    let horizon = ClientChrome.horizonSpans palette 80 0 current |> spanText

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
                                        gitBranchCache = Some("/project", Some "abcd-one", Some "topic") }
                                ) }

                    let line = (ClientBottomPane.supporting 100 current).context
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
                        "middle collapses and preserves basename" ] ]
