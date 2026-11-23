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
        { model = "fixture"
          reasoning_effort = None
          workdir = "/project"
          tools = []
          permission_mode = SessionPermissionMode.Default }
      question = None
      root = id
      head = None
      budget_limit = None
      instance = "fixture"
      tokens_charged = 4L
      owner_host = None
      context =
        { estimated_tokens = None
          window_tokens = 1000L } }

let private state () =
    let initial = ClientState.create "/project" "main"

    { initial with
        connected = true
        sessions =
            Map.ofList
                [ "abcd-one", session "abcd-one" "Fix login"
                  "abcd-two", session "abcd-two" "Fix login" ]
        conversations =
            initial.conversations.Add(
                "main",
                { initial.conversations["main"] with
                    session = Some "abcd-one"
                    modelChoice = BindingChoice.Inherited(Some "fixture") }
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
                                    { missing.conversations["main"] with
                                        session = None }
                                ) }

                    Expect.equal (ClientChrome.execution draft) "Shell running" "new draft has no backend work"

                testCase "host mode stays out of Status and the horizon"
                <| fun () ->
                    let initial, _ =
                        state ()
                        |> (ClientTransition.update) (
                            ClientEvent.Act(
                                ClientAction.SetEditor((EditorKey.Message "main"), TextEditor "unsent draft")
                            )
                        )

                    for mode in [ HostMode.Standalone; HostMode.Shared ] do
                        let current, effects =
                            initial
                            |> (ClientTransition.update) (
                                ClientEvent.Received(Notification.Host { instance = "fixture"; mode = mode })
                            )

                        Expect.isEmpty effects "host metadata never submits work"

                        Expect.equal
                            current.interaction.editors
                            initial.interaction.editors
                            "mode updates retain drafts"

                        for width in [ 32; 80; 120 ] do
                            let horizon =
                                ClientChrome.horizonSpans (TerminalTheme.createForBackground None) width 0 false current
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
                            |> (ClientTransition.update) (
                                ClientEvent.Received(Notification.Host { instance = "old"; mode = mode })
                            )

                        Expect.equal stale.host current.host "a stale host cannot replace current ownership"

                        let reconnecting, _ = current |> (ClientTransition.update) ClientEvent.Reconnected

                        Expect.isNone reconnecting.host "reconnection waits for fresh host metadata"

                        let refreshed, _ =
                            reconnecting
                            |> (ClientTransition.update) (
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

                    let horizon = ClientChrome.horizonSpans palette 100 0 true current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text = text)

                    Expect.isTrue
                        ((horizon
                          |> List.exists (fun span ->
                              span.Text.Contains "Working" && span.Style.Foreground = palette.Accent)))
                        "live activity in horizon uses accent"

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"

                    let offline = { current with connected = false }
                    let offlineHorizon = ClientChrome.horizonSpans palette 100 0 false offline
                    let label = field offlineHorizon "Offline"
                    Expect.equal label.Style.Foreground palette.Attention "connection problem has attention color"

                    for width in [ 1; 2; 18; 38; 78 ] do
                        let text = ClientChrome.horizonSpans palette width 0 false offline |> spanText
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

                    let horizon = ClientChrome.horizonSpans palette 180 0 false current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text = text)

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"
                    Expect.equal (field horizon "effort high").Style.Foreground palette.Muted "reasoning is secondary"
                    Expect.equal (field horizon "62%").Style.Foreground palette.Muted "ordinary context is secondary"
                    Expect.equal (field horizon " · ").Style.Foreground palette.Muted "separator is secondary"

                    Expect.stringContains
                        (ClientBottomPane.supporting 80 current).text
                        "project · ⌥ topic"
                        "workspace and branch appear below the composer"

                    Expect.all
                        horizon
                        (fun span -> span.Style.Attributes = TextAttributes.None)
                        "passive horizon fields use ordinary weight"

                    for width in [ 18; 38; 80; 180 ] do
                        Expect.isLessThanOrEqual
                            (ClientChrome.horizonSpans palette width 0 false current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored horizon fits with no context estimate"

                        Expect.isLessThanOrEqual
                            (ClientChrome.horizonSpans palette width 0 false current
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

                        let spans = ClientChrome.horizonSpans palette 120 0 false current
                        let context = spans |> List.find (fun span -> span.Text = displayed)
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

                        let horizon = ClientChrome.horizonSpans palette 120 0 false current

                        let badge = horizon |> List.find (fun span -> span.Text = label)
                        let pct = horizon |> List.find (fun span -> span.Text = "96%")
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
                            let line = ClientChrome.horizonSpans palette width 0 false current |> spanText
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
                                    { initial.conversations["draft"] with
                                        session = Some "archived"
                                        workdir = "" }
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
                                    { original.conversations["main"] with
                                        session = Some "abcd-two" }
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
                                    { initial.conversations["main"] with
                                        session = Some firstId }
                                ) }

                    let second =
                        { first with
                            conversations =
                                first.conversations.Add(
                                    "main",
                                    { first.conversations["main"] with
                                        session = Some secondId }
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
                        let line = ClientChrome.horizonSpans palette width 0 false disconnected |> spanText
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

                    let footer = (ClientBottomPane.supporting 108 updated).text
                    let horizon = ClientChrome.horizonSpans palette 108 0 false updated |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure footer) 106 "workspace label fits the footer"

                    Expect.stringContains horizon "fixture" "horizon retains active model"

                    Expect.stringContains
                        (statusText updated)
                        updated.conversations["main"].workdir
                        "full path is available in Status"
                testCase "horizon omits idle label and suppress redundant live activity"
                <| fun _ ->
                    let current = state ()

                    let palette = TerminalTheme.createForBackground None

                    let shownHorizon = ClientChrome.horizonSpans palette 80 0 true current |> spanText
                    let quietHorizon = ClientChrome.horizonSpans palette 80 0 false current |> spanText
                    Expect.stringContains quietHorizon "fixture" "model uses horizon space"
                    Expect.stringContains shownHorizon "Working" "activity appears when main work is not visible"

                    Expect.isFalse
                        (quietHorizon.Contains "Working")
                        "visible main activity does not repeat in the horizon"

                    let idle =
                        { current with
                            sessions =
                                current.sessions.Add(
                                    "abcd-one",
                                    { current.sessions["abcd-one"] with
                                        state = SessionRunState.Idle }
                                ) }

                    Expect.isFalse
                        (ClientChrome.horizonSpans palette 80 0 false idle
                         |> spanText
                         |> fun text -> text.Contains "Idle")
                        "idle adds no execution label"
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

                        let line = ClientChrome.horizonSpans palette 80 0 false current |> spanText

                        Expect.isFalse
                            (line.Contains "New session" || line.Contains "New conversation")
                            "default titles are omitted"

                        Expect.equal
                            (line.Contains "Active project")
                            (title = Some "Active project")
                            "custom title fits"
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

                    let wide = ClientChrome.horizonSpans palette 160 0 false current |> spanText
                    Expect.stringContains wide "high" "the selected reasoning effort is shown"
                    Expect.stringContains wide "62%" "context is an approximate percentage"

                    let narrow = ClientChrome.horizonSpans palette 80 0 false current |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure narrow) 80 "fits ordinary terminal width"
                    Expect.stringContains narrow "62%" "context survives an ordinary horizon"
                    Expect.isFalse (narrow.Contains "working") "main activity stays in the conversation"
                    Expect.stringContains (statusText current) fullModel "full ID is inspectable in Status"
                testCase "unknown context stays hidden and known context fits compact rows"
                <| fun _ ->
                    let original = state ()

                    let palette = TerminalTheme.createForBackground None

                    let unknown = ClientChrome.horizonSpans palette 80 0 false original |> spanText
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
                        ((ClientChrome.horizonSpans palette 80 0 false zeroWindow |> spanText).Contains "%")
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

                    let horizon = ClientChrome.horizonSpans palette 38 0 false known |> spanText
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

                    let line = ClientChrome.horizonSpans palette 120 0 false current |> spanText
                    Expect.isTrue (line.IndexOf("fixture") < line.IndexOf("effort high")) "model precedes reasoning"
                    Expect.isTrue (line.IndexOf("effort high") < line.IndexOf("62%")) "reasoning precedes context"

                    let closed =
                        { current with
                            sessions =
                                current.sessions.Add(
                                    "abcd-one",
                                    { current.sessions["abcd-one"] with
                                        state = SessionRunState.Closed }
                                ) }

                    Expect.stringContains
                        (ClientChrome.horizonSpans palette 80 0 false closed |> spanText)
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
                        [ SessionPermissionMode.Default, "default"
                          SessionPermissionMode.AcceptEdits, "accept edits"
                          SessionPermissionMode.Plan, "plan"
                          SessionPermissionMode.Auto, "auto"
                          SessionPermissionMode.Bypass, "bypass permissions" ] do
                        let footer = ClientBottomPane.supporting 120 (withMode mode)
                        Expect.stringContains footer.text label "permission mode has a footer label"

                testCase "a Session another host runs is marked read-only with its owner"
                <| fun _ ->
                    let palette = TerminalTheme.createForBackground None
                    let initial = state ()

                    let elsewhere =
                        { initial with
                            sessions =
                                initial.sessions.Add(
                                    "abcd-one",
                                    { initial.sessions["abcd-one"] with
                                        state = SessionRunState.Idle
                                        owner_host = Some "0123abcd" }
                                ) }

                    Expect.stringContains
                        (ClientChrome.horizonSpans palette 100 0 false elsewhere |> spanText)
                        "Read-only"
                        "the horizon marks the Session"

                    Expect.stringContains
                        (ClientChrome.horizonSpans palette 50 0 false elsewhere |> spanText)
                        "Read-only"
                        "compact horizons keep a short mark"

                    Expect.stringContains (statusText elsewhere) "Owner: host 0123abcd" "details name the owner"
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

                    let horizon = ClientChrome.horizonSpans palette 80 0 false current |> spanText
                    Expect.stringContains horizon "Investigate a" "horizon abbreviates the title"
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

                    let line = (ClientBottomPane.supporting 100 current).text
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
