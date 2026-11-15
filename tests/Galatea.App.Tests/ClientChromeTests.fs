module Galatea.App.ClientChromeTests

open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui

let private session id title =
    { session = id
      selector = id
      title = Some title
      preview = ""
      parent = None
      state = SessionRunState.Working
      goal = None
      binding =
        { model = "fixture"
          reasoning_effort = None
          workdir = "/project"
          tools = [] }
      question = None
      budget_owner = id
      budget_limit = None
      balance = None
      instance = "fixture"
      revision = 0L
      history_position = 0L
      path_position = 0L
      active_calls = []
      tokens_charged = 4L
      blocked_calls = []
      running_calls = 1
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
                        "Shell running; working"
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

                testCase "host mode and quit scope remain visible without changing local input"
                <| fun () ->
                    let initial, _ =
                        state ()
                        |> (ClientTransition.update 120 40) (
                            ClientEvent.Act(
                                ClientAction.SetEditor((EditorKey.Message "main"), TextEditor "unsent draft")
                            )
                        )

                    for mode, label, purpose in
                        [ HostMode.Standalone, "Standalone", "Stop this agent and all its Sessions"
                          HostMode.Shared, "Shared", "Disconnect; shared agent work continues" ] do
                        let current, effects =
                            initial
                            |> (ClientTransition.update 120 40) (
                                ClientEvent.Received(Notification.Host { instance = "fixture"; mode = mode })
                            )

                        Expect.isEmpty effects "host metadata never submits work"

                        Expect.equal
                            current.interaction.editors
                            initial.interaction.editors
                            "mode updates retain drafts"

                        for width in [ 32; 80; 120 ] do
                            let ribbon =
                                ClientChrome.topRibbonSpans
                                    (TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None)
                                    width
                                    current
                                |> List.map _.Text
                                |> String.concat ""

                            Expect.stringContains ribbon label "launch mode stays in the top ribbon"

                        let quit =
                            ClientCommands.forState current
                            |> List.find (fun command -> command.action = ClientAction.Quit)

                        Expect.equal quit.purpose purpose "quit explains its actual host scope"

                        Expect.stringContains
                            (ClientChrome.details current)
                            ("Launch mode: " + label)
                            "status details name the mode"

                        let stale, _ =
                            current
                            |> (ClientTransition.update 120 40) (
                                ClientEvent.Received(Notification.Host { instance = "old"; mode = mode })
                            )

                        Expect.equal stale.host current.host "a stale host cannot replace current ownership"

                        let reconnecting, _ =
                            current |> (ClientTransition.update 120 40) ClientEvent.Reconnected

                        Expect.isNone reconnecting.host "reconnection waits for fresh host metadata"

                        let refreshed, _ =
                            reconnecting
                            |> (ClientTransition.update 120 40) (
                                ClientEvent.Received(Notification.Host { instance = "new"; mode = mode })
                            )

                        Expect.equal
                            (refreshed.host |> Option.map _.instance)
                            (Some "new")
                            "new connection establishes its own instance"

                testCase "top ribbon and horizon colors distinguish fields and keep disconnection local"
                <| fun _ ->
                    let current = state ()

                    let palette =
                        TerminalTheme.createForPreferences
                            { ClientPreferences.defaults with
                                appearance = HighContrastDark }
                            TrueColor
                            None

                    let ribbon = ClientChrome.topRibbonSpans palette 100 current
                    let horizon = ClientChrome.horizonSpans palette 100 0 true current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text = text)

                    Expect.isTrue
                        ((horizon
                          |> List.exists (fun span ->
                              span.Text.Contains "Working" && span.Style.Foreground = palette.Accent)))
                        "live activity in horizon uses accent"

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"
                    Expect.equal (field ribbon "/project").Style.Foreground palette.Muted "directory stays secondary"

                    let offline = { current with connected = false }
                    let offlineRibbon = ClientChrome.topRibbonSpans palette 100 offline
                    let label = field offlineRibbon "Disconnected"
                    let identity = offlineRibbon |> List.find (fun span -> span.Text.Contains "#abcd-o")
                    Expect.equal label.Style.Foreground palette.Attention "connection problem has attention color"
                    Expect.equal identity.Style.Foreground palette.Foreground "identity keeps the primary foreground"
                    Expect.equal identity.Style.Attributes TextAttributes.None "identity does not use bold"

                    for width in [ 1; 2; 18; 38; 78 ] do
                        let text = ClientChrome.topRibbonSpans palette width offline |> spanText
                        Expect.isLessThanOrEqual (TextWidth.measure text) width "top ribbon respects cell budget"
                testCase "optional horizon and ribbon fields use distinct semantic colors"
                <| fun _ ->
                    let original = state ()

                    let snapshot =
                        { original.sessions["abcd-one"] with
                            binding =
                                { original.sessions["abcd-one"].binding with
                                    reasoning_effort = Some "high" }
                            balance = Some 100L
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

                    let palette =
                        TerminalTheme.createForPreferences
                            { ClientPreferences.defaults with
                                appearance = HighContrastDark }
                            TrueColor
                            None

                    let horizon = ClientChrome.horizonSpans palette 180 0 false current
                    let ribbon = ClientChrome.topRibbonSpans palette 180 current

                    let field list (text: string) =
                        list |> List.find (fun (span: Span) -> span.Text = text)

                    Expect.equal (field horizon "fixture").Style.Foreground palette.Accent "model uses accent"
                    Expect.equal (field horizon "effort high").Style.Foreground palette.Muted "reasoning is secondary"
                    Expect.equal (field horizon "62%").Style.Foreground palette.Muted "ordinary context is secondary"
                    Expect.equal (field horizon " · ").Style.Foreground palette.Muted "separator is secondary"

                    Expect.equal (field ribbon "/project").Style.Foreground palette.Muted "directory is secondary"
                    Expect.equal (field ribbon "⌥ topic").Style.Foreground palette.Muted "branch is secondary"

                    let identity = ribbon |> List.find (fun span -> span.Text.Contains "#abcd-o")
                    Expect.equal identity.Style.Foreground palette.Foreground "identity uses primary foreground"
                    Expect.equal identity.Style.Attributes TextAttributes.None "identity uses ordinary weight"

                    Expect.all
                        (ribbon @ horizon)
                        (fun span -> span.Style.Attributes = TextAttributes.None)
                        "chrome uses color, not bold"

                    for width in [ 18; 38; 80; 180 ] do
                        Expect.isLessThanOrEqual
                            (ClientChrome.topRibbonSpans palette width current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored ribbon fits"

                        Expect.isLessThanOrEqual
                            (ClientChrome.horizonSpans palette width 0 false current
                             |> spanText
                             |> TextWidth.measure)
                            width
                            "colored horizon fits"
                testCase "horizon context gauge color follows thresholds at 70, 85, and 95"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences
                            { ClientPreferences.defaults with
                                appearance = HighContrastDark }
                            TrueColor
                            None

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

                    let palette =
                        TerminalTheme.createForPreferences
                            { ClientPreferences.defaults with
                                appearance = HighContrastDark }
                            TrueColor
                            None

                    let waiting =
                        { revision = 1L
                          state = GoalRunState.Waiting
                          objective = "Wait"

                          reason = ""
                          evidence = [] }

                    for stateName, blockedCalls, goal, connected, label, color in
                        [ "failed", [], None, true, "Failed", palette.Error
                          "paused", [], None, true, "Paused", palette.Attention
                          "stopped", [], None, true, "Stopped", palette.Attention
                          "working", [ "call-one" ], None, true, "Blocked", palette.Attention
                          "working", [], Some waiting, true, "◎ Wait", palette.Attention
                          "failed", [], None, false, "Disconnected", palette.Attention ] do
                        let snapshot =
                            { original.sessions["abcd-one"] with
                                state = SessionRunState.ofKey stateName
                                blocked_calls = blockedCalls
                                goal = goal
                                context =
                                    { estimated_tokens = Some 960L
                                      window_tokens = 1000L } }

                        let current =
                            { original with
                                connected = connected
                                sessions = original.sessions.Add("abcd-one", snapshot) }

                        let ribbon = ClientChrome.topRibbonSpans palette 120 current
                        let horizon = ClientChrome.horizonSpans palette 120 0 false current

                        let badge = ribbon |> List.find (fun span -> span.Text = label)
                        let pct = horizon |> List.find (fun span -> span.Text = "96%")
                        Expect.equal badge.Style.Foreground color (label + " keeps its color")
                        Expect.equal pct.Style.Foreground palette.Error "critical context stays red independently"

                    let mono =
                        { original.interaction.preferences with
                            colorEnabled = false }
                        |> fun preferences -> TerminalTheme.createForPreferences preferences TrueColor None

                    let snapshot =
                        { original.sessions["abcd-one"] with
                            state = SessionRunState.Failed
                            context =
                                { estimated_tokens = Some 960L
                                  window_tokens = 1000L } }

                    let current =
                        { original with
                            sessions = original.sessions.Add("abcd-one", snapshot) }

                    let monoRibbon = ClientChrome.topRibbonSpans mono 120 current
                    let monoHorizon = ClientChrome.horizonSpans mono 120 0 false current

                    let failedSpan = monoRibbon |> List.find (fun span -> span.Text = "Failed")
                    let pctSpan = monoHorizon |> List.find (fun span -> span.Text = "96%")
                    Expect.equal failedSpan.Style.Foreground Default "monochrome state uses terminal foreground"
                    Expect.equal pctSpan.Style.Foreground Default "monochrome context uses terminal foreground"

                    Expect.equal
                        failedSpan.Style.Attributes
                        TextAttributes.None
                        "state text remains unbolded when color is disabled"

                    Expect.equal
                        pctSpan.Style.Attributes
                        TextAttributes.None
                        "critical context stays unbolded when color is disabled"
                testCase "top ribbon and details expose failure details and root budget owner"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

                    for connected in [ true; false ] do
                        for simple in [ true; false ] do
                            let current =
                                { original with
                                    connected = connected
                                    attention = Set.ofList [ "abcd-one"; "abcd-two" ]
                                    interaction =
                                        { original.interaction with
                                            preferences =
                                                { original.interaction.preferences with
                                                    simpleSymbols = simple } } }

                            for width in [ 38; 78; 118 ] do
                                let line = ClientChrome.topRibbonSpans palette width current |> spanText
                                Expect.isLessThanOrEqual (TextWidth.measure line) width "fits terminal cells"

                            Expect.stringContains
                                (ClientChrome.details current)
                                "fixture"
                                "Status is independent of footer preferences"

                            Expect.stringContains
                                (ClientChrome.details current)
                                "Budget owner: abcd-one"
                                "root ownership is explicit"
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

                    let details = ClientChrome.details selected
                    Expect.stringContains details "Session: archived" "retains selected identity"
                    Expect.stringContains details "Directory: Unavailable" "does not claim client directory"
                    Expect.stringContains details "Execution: Unavailable" "unknown is not idle"
                    Expect.isFalse (details.Contains "Local draft") "missing metadata is not a local draft"
                testCase "missing budget metadata remains unavailable"
                <| fun _ ->
                    let original = state ()

                    let missing =
                        { original.sessions["abcd-one"] with
                            budget_owner = Unchecked.defaultof<string>
                            balance = Some 0L
                            history_position = 0L
                            path_position = 0L
                            active_calls = []
                            tokens_charged = 500L }

                    let current =
                        { original with
                            sessions = original.sessions.Add("abcd-one", missing) }

                    let details = ClientChrome.details current
                    Expect.stringContains details "Budget owner: Unavailable" "missing metadata is explicit"

                    Expect.stringContains
                        details
                        "Total token budget: Unavailable"
                        "charges and remaining balance never fabricate a total"
                testCase "directory abbreviation preserves the final component"
                <| fun _ ->
                    Expect.equal
                        (ClientChrome.directory false 16 "/very/long/parent/project")
                        "…/project"
                        "basename survives"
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

                    Expect.stringContains
                        (ClientChrome.details first)
                        firstId
                        "full backend identity remains inspectable"
                testCase "compact ribbon retains target and disconnection and exposes last known details"
                <| fun _ ->
                    let disconnected = { state () with connected = false }

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

                    for width in [ 18; 38; 78; 118 ] do
                        let line = ClientChrome.topRibbonSpans palette width disconnected |> spanText
                        Expect.isLessThanOrEqual (TextWidth.measure line) width "fits the available columns"
                        Expect.stringContains line "#abcd-o" "target survives every supported compact width"

                        Expect.isTrue
                            (line.Contains "Offline" || line.Contains "Disconnected")
                            "connection remains visible"

                    Expect.stringContains
                        (ClientChrome.details disconnected)
                        "Last known execution: working"
                        "execution is not asserted current"
                testCase "long unicode paths fit without displacing target or horizon metrics"
                <| fun _ ->
                    let initial = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

                    let updated =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        workdir = "/项目/" + System.String('界', 80) }
                                ) }

                    let ribbon = ClientChrome.topRibbonSpans palette 108 updated |> spanText
                    let horizon = ClientChrome.horizonSpans palette 108 0 false updated |> spanText
                    Expect.isLessThanOrEqual (TextWidth.measure ribbon) 108 "wide ribbon fits cell budget"
                    Expect.stringContains ribbon "#abcd-o" "directory does not displace target"

                    Expect.stringContains horizon "fixture" "horizon retains active model"

                    Expect.stringContains
                        (ClientChrome.details updated)
                        updated.conversations["main"].workdir
                        "full path is available in Status"
                testCase "ribbon and horizon omit idle label and suppress redundant live activity"
                <| fun _ ->
                    let current = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

                    let ribbon = ClientChrome.topRibbonSpans palette 80 current |> spanText
                    let shownHorizon = ClientChrome.horizonSpans palette 80 0 true current |> spanText
                    let quietHorizon = ClientChrome.horizonSpans palette 80 0 false current |> spanText
                    Expect.stringContains ribbon "#abcd-o" "compact identity retains the distinguishing ID"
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
                                        state = SessionRunState.Idle
                                        running_calls = 0 }
                                ) }

                    Expect.isFalse
                        (ClientChrome.topRibbonSpans palette 80 idle
                         |> spanText
                         |> fun text -> text.Contains "Idle")
                        "idle adds no ribbon label"
                testCase "a draft is identified as a new conversation without a fabricated Session title"
                <| fun _ ->
                    let draft = ClientState.create "/project" "main"

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

                    let ribbon =
                        ClientChrome.topRibbonSpans palette 78 draft
                        |> List.map _.Text
                        |> String.concat ""

                    Expect.stringContains ribbon "New conversation" "new target is explicit"

                    Expect.isFalse (ribbon.Contains "#main") "selector is not presented as a backend Session"
                testCase
                    "horizon renders model, reasoning effort, and context percentage while details expose full model ID"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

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
                    Expect.stringContains (ClientChrome.details current) fullModel "full ID is inspectable in Status"
                testCase "unknown context stays hidden and failures keep priority"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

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

                    let failed =
                        { original with
                            sessions =
                                original.sessions.Add(
                                    "abcd-one",
                                    { original.sessions["abcd-one"] with
                                        state = SessionRunState.Failed
                                        context =
                                            { estimated_tokens = Some 620L
                                              window_tokens = 1000L } }
                                ) }

                    let ribbon = ClientChrome.topRibbonSpans palette 38 failed |> spanText
                    let horizon = ClientChrome.horizonSpans palette 38 0 false failed |> spanText
                    Expect.stringContains ribbon "Failed" "failure is visible at compact width"
                    Expect.stringContains horizon "62%" "context remains visible with the failure"
                    Expect.isLessThanOrEqual (TextWidth.measure ribbon) 38 "ribbon fits the row"
                    Expect.isLessThanOrEqual (TextWidth.measure horizon) 38 "horizon fits the row"
                testCase "model, reasoning, and context render in a fixed order in horizon"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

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

                    let ended =
                        { current with
                            sessions =
                                current.sessions.Add(
                                    "abcd-one",
                                    { current.sessions["abcd-one"] with
                                        state = SessionRunState.Ended }
                                ) }

                    Expect.stringContains
                        (ClientChrome.topRibbonSpans palette 80 ended |> spanText)
                        "Ended"
                        "ended state remains explicit in top ribbon"
                testCase "long title and path keep session identity and fit within 80 columns"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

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

                    let ribbon = ClientChrome.topRibbonSpans palette 80 current |> spanText
                    let horizon = ClientChrome.horizonSpans palette 80 0 false current |> spanText
                    Expect.stringContains ribbon "#abcd-o" "title abbreviation keeps Session identity"
                    Expect.stringContains horizon "vendor/gpt-6-lu" "horizon displays active model"
                    Expect.isLessThanOrEqual (TextWidth.measure ribbon) 80 "ribbon fits"
                    Expect.isLessThanOrEqual (TextWidth.measure horizon) 80 "horizon fits"
                testCase "git branch is a separate field after the actual directory"
                <| fun _ ->
                    let original = state ()

                    let palette =
                        TerminalTheme.createForPreferences ClientPreferences.defaults TrueColor None

                    let current =
                        { original with
                            conversations =
                                original.conversations.Add(
                                    "main",
                                    { original.conversations["main"] with
                                        gitBranchCache = Some("/project", Some "abcd-one", Some "topic") }
                                ) }

                    let line = ClientChrome.topRibbonSpans palette 100 current |> spanText
                    Expect.stringContains line "/project · ⌥ topic" "path and branch are distinct"

                    Expect.stringContains
                        (ClientChrome.details current)
                        "Git branch: topic"
                        "full Status exposes the branch"
                testCase "home abbreviation uses a path boundary and keeps basename"
                <| fun _ ->
                    let home =
                        System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)

                    Expect.equal (ClientChrome.directory false 80 (home + "/project")) "~/project" "home is abbreviated"

                    Expect.equal
                        (ClientChrome.directory false 80 (home + "mate/project"))
                        (home + "mate/project")
                        "a sibling prefix is not home"

                    Expect.equal
                        (ClientChrome.directory false 12 (home + "/deep/parent/project"))
                        "…/project"
                        "middle collapses and preserves basename" ] ]
