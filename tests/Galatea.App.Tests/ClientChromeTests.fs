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
                            Expect.stringContains
                                (ClientChrome.status width current)
                                label
                                "launch mode stays in the status line"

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

                testCase "status colors distinguish fields and keep disconnection local to its label"
                <| fun _ ->
                    let current = state ()
                    let palette = TerminalTheme.createWithAppearance HighContrastDark None
                    let spans = ClientChrome.statusSpans palette 100 current

                    let field text =
                        spans |> List.find (fun span -> span.Text = text)

                    Expect.equal (field "working").Style.Foreground palette.Accent "activity uses the accent"
                    Expect.equal (field "fixture").Style.Foreground palette.Accent "model is distinct from path"
                    Expect.equal (field "/project").Style.Foreground palette.Muted "directory stays secondary"

                    let offline = { current with connected = false }
                    let spans = ClientChrome.statusSpans palette 100 offline
                    let label = spans |> List.find (fun span -> span.Text = "Disconnected")
                    let identity = spans |> List.find (fun span -> span.Text.Contains "#abcd-o")
                    Expect.equal label.Style.Foreground palette.Attention "connection problem has attention color"
                    Expect.equal identity.Style.Foreground palette.Foreground "identity keeps the primary foreground"
                    Expect.equal identity.Style.Attributes TextAttributes.None "identity does not use bold"

                    for width in [ 1; 2; 18; 38; 78 ] do
                        let spans = ClientChrome.statusSpans palette width offline
                        let text = spans |> List.map _.Text |> String.concat ""
                        Expect.equal text (ClientChrome.status width offline) "styled and plain presentations agree"
                        Expect.isLessThanOrEqual (TextWidth.measure text) width "styles do not change cell budget"
                testCase "optional status fields use distinct semantic colors"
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
                                )
                            interaction =
                                { original.interaction with
                                    preferences =
                                        { original.interaction.preferences with
                                            statusFields =
                                                [ StatusFieldKind.Model
                                                  StatusFieldKind.Reasoning
                                                  StatusFieldKind.Context
                                                  StatusFieldKind.Tokens
                                                  StatusFieldKind.Budget ] } } }

                    let palette = TerminalTheme.createWithAppearance HighContrastDark None
                    let spans = ClientChrome.statusSpans palette 180 current

                    let field text =
                        spans |> List.find (fun span -> span.Text = text)

                    Expect.equal (field "fixture").Style.Foreground palette.Accent "model uses accent"
                    Expect.equal (field "high").Style.Foreground palette.Muted "reasoning is secondary"

                    Expect.equal
                        (field "Context ~62%").Style.Foreground
                        palette.Foreground
                        "ordinary context is primary"

                    Expect.equal (field "4 tokens").Style.Foreground palette.Foreground "token usage is primary"
                    Expect.equal (field "100 left").Style.Foreground palette.Foreground "budget is primary"
                    Expect.equal (field "/project").Style.Foreground palette.Muted "directory is secondary"
                    Expect.equal (field "git:topic").Style.Foreground palette.Muted "branch is secondary"
                    Expect.equal (field " · ").Style.Foreground palette.Muted "separator is secondary"

                    let identity = spans |> List.find (fun span -> span.Text.Contains "#abcd-o")
                    Expect.equal identity.Style.Foreground palette.Foreground "identity uses primary foreground"
                    Expect.equal identity.Style.Attributes TextAttributes.None "identity uses ordinary weight"

                    Expect.all
                        spans
                        (fun span -> span.Style.Attributes = TextAttributes.None)
                        "status uses color, not bold"

                    for width in [ 18; 38; 80; 180 ] do
                        let spans = ClientChrome.statusSpans palette width current
                        let text = spans |> List.map _.Text |> String.concat ""
                        Expect.equal text (ClientChrome.status width current) "color does not change status text"
                        Expect.isLessThanOrEqual (TextWidth.measure text) width "colored status fits"
                testCase "context color follows its displayed percentage at 80 and 95"
                <| fun _ ->
                    let original = state ()
                    let palette = TerminalTheme.createWithAppearance HighContrastDark None

                    for estimated, displayed, color in
                        [ 790L, "Context ~79%", palette.Foreground
                          796L, "Context ~80%", palette.Attention
                          800L, "Context ~80%", palette.Attention
                          940L, "Context ~94%", palette.Attention
                          946L, "Context ~95%", palette.Error
                          950L, "Context ~95%", palette.Error ] do
                        let snapshot =
                            { original.sessions["abcd-one"] with
                                context =
                                    { estimated_tokens = Some estimated
                                      window_tokens = 1000L } }

                        let current =
                            { original with
                                sessions = original.sessions.Add("abcd-one", snapshot) }

                        let spans = ClientChrome.statusSpansWithActivity palette 120 true current
                        let context = spans |> List.find (fun span -> span.Text = displayed)
                        Expect.equal context.Style.Foreground color (sprintf "context at %d tokens" estimated)

                        Expect.equal
                            (spans |> List.map _.Text |> String.concat "")
                            (ClientChrome.statusWithActivity 120 true current)
                            "threshold styling keeps the displayed text"
                testCase "state labels keep their colors independently of context"
                <| fun _ ->
                    let original = state ()
                    let palette = TerminalTheme.createWithAppearance HighContrastDark None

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
                          "working", [], Some waiting, true, "Waiting", palette.Attention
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

                        let spans = ClientChrome.statusSpansWithActivity palette 120 true current

                        let field text =
                            spans |> List.find (fun span -> span.Text = text)

                        Expect.equal (field label).Style.Foreground color (label + " keeps its color")

                        Expect.equal
                            (field "Context ~96%").Style.Foreground
                            palette.Error
                            "critical context stays red independently"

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

                    let spans = ClientChrome.statusSpansWithActivity mono 120 true current

                    let field text =
                        spans |> List.find (fun span -> span.Text = text)

                    Expect.equal (field "Failed").Style.Foreground Default "monochrome state uses terminal foreground"

                    Expect.equal
                        (field "Context ~96%").Style.Foreground
                        Default
                        "monochrome context uses terminal foreground"

                    Expect.equal
                        (field "Failed").Style.Attributes
                        TextAttributes.None
                        "state text remains unbolded when color is disabled"

                    Expect.equal
                        (field "Context ~96%").Style.Attributes
                        TextAttributes.None
                        "critical context stays unbolded when color is disabled"
                testCase "attention survives narrow layouts and optional footer preferences"
                <| fun _ ->
                    let original = state ()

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
                                                    simpleSymbols = simple
                                                    statusFields = [] } } }

                            for width in [ 38; 78; 118 ] do
                                let line = ClientChrome.status width current
                                Expect.stringContains line "!2" "attention does not depend on color or optional fields"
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
                testCase "compact status retains target and disconnection and exposes last known details"
                <| fun _ ->
                    let disconnected = { state () with connected = false }

                    for width in [ 18; 38; 78; 118 ] do
                        let line = ClientChrome.status width disconnected
                        Expect.isLessThanOrEqual (TextWidth.measure line) width "fits the available columns"
                        Expect.stringContains line "#abcd-o" "target survives every supported compact width"

                        Expect.isTrue
                            (line.Contains "Offline" || line.Contains "Disconnected")
                            "connection remains visible"

                    Expect.stringContains
                        (ClientChrome.details disconnected)
                        "Last known execution: working"
                        "execution is not asserted current"
                testCase "long unicode paths fit without taking over supporting hints"
                <| fun _ ->
                    let initial = state ()

                    let updated =
                        { initial with
                            conversations =
                                initial.conversations.Add(
                                    "main",
                                    { initial.conversations["main"] with
                                        workdir = "/项目/" + System.String('界', 80) }
                                ) }

                    let line = ClientChrome.status 108 updated
                    Expect.isLessThanOrEqual (TextWidth.measure line) 108 "wide text fits cell budget"
                    Expect.stringContains line "#abcd-o" "directory does not displace target"

                    Expect.stringContains line "fixture" "shortened directory leaves room for model"

                    Expect.stringContains
                        (ClientChrome.details updated)
                        updated.conversations["main"].workdir
                        "full path is available in Status"
                testCase "target precedes activity and ordinary paths fit without overflow"
                <| fun _ ->
                    let current = state ()
                    let line = ClientChrome.status 80 current
                    Expect.isTrue (line.StartsWith("/project ·")) "actual directory leads context"
                    Expect.stringContains line "#abcd-o" "compact identity retains the distinguishing ID"
                    Expect.stringContains line "fixture" "model uses available context space"
                    Expect.stringContains line "working" "activity is available when main work is not visible"

                    Expect.isFalse
                        ((ClientChrome.statusWithActivity 80 true current).Contains "working")
                        "visible main activity does not repeat in the status"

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
                        (ClientChrome.status 80 idle |> fun text -> text.Contains "Idle")
                        "idle adds no status label"
                testCase "a draft is identified as a new conversation without a fabricated Session title"
                <| fun _ ->
                    let draft = ClientState.create "/project" "main"
                    Expect.stringContains (ClientChrome.status 78 draft) "New conversation" "new target is explicit"

                    Expect.isFalse
                        ((ClientChrome.status 78 draft).Contains "#main")
                        "selector is not presented as a backend Session"
                testCase "default fields include full model ID, reasoning, and known context percentage"
                <| fun _ ->
                    let original = state ()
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

                    Expect.equal
                        ClientPreferences.defaults.statusFields
                        [ StatusFieldKind.Model; StatusFieldKind.Reasoning; StatusFieldKind.Context ]
                        "the default footer shows current model metadata"

                    let wide = ClientChrome.statusWithActivity 160 true current
                    Expect.stringContains wide fullModel "the complete configured model ID is used"
                    Expect.stringContains wide "high" "the selected reasoning effort is shown"
                    Expect.stringContains wide "Context ~62%" "context is an approximate percentage"

                    let narrow = ClientChrome.statusWithActivity 80 true current
                    Expect.isLessThanOrEqual (TextWidth.measure narrow) 80 "fits ordinary terminal width"
                    Expect.stringContains narrow "Context ~62%" "context survives a narrow footer"
                    Expect.stringContains narrow fullModel "the full model ID fits this ordinary width"
                    Expect.isFalse (narrow.Contains " · working") "main activity stays in the conversation"
                    Expect.stringContains (ClientChrome.details current) fullModel "full ID is inspectable in Status"
                testCase "unknown context stays hidden and failures keep priority"
                <| fun _ ->
                    let original = state ()
                    let unknown = ClientChrome.statusWithActivity 80 true original
                    Expect.isFalse (unknown.Contains "Context") "unknown estimate creates no percentage"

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
                        ((ClientChrome.statusWithActivity 80 true zeroWindow).Contains "Context")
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

                    let line = ClientChrome.statusWithActivity 38 true failed
                    Expect.stringContains line "Failed" "failure is visible at compact width"
                    Expect.stringContains line "Context ~62%" "context remains visible with the failure"
                    Expect.isLessThanOrEqual (TextWidth.measure line) 38 "fits the row"
                    Expect.isFalse (line.Contains "Context ~6…") "the numeric value is never clipped"
                testCase "saved optional field order controls the rendered order"
                <| fun _ ->
                    let original = state ()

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
                                )
                            interaction =
                                { original.interaction with
                                    preferences =
                                        { original.interaction.preferences with
                                            statusFields =
                                                [ StatusFieldKind.Context
                                                  StatusFieldKind.Model
                                                  StatusFieldKind.Reasoning ] } } }

                    let line = ClientChrome.statusWithActivity 120 true current

                    Expect.isTrue
                        (line.IndexOf("Context ~62%") < line.IndexOf("fixture"))
                        "moving Context first changes footer order"

                    Expect.isTrue (line.IndexOf("fixture") < line.IndexOf("high")) "remaining saved order follows"

                    let ended =
                        { current with
                            sessions =
                                current.sessions.Add(
                                    "abcd-one",
                                    { current.sessions["abcd-one"] with
                                        state = SessionRunState.Ended }
                                ) }

                    Expect.stringContains
                        (ClientChrome.statusWithActivity 80 true ended)
                        "Ended"
                        "ended state remains explicit when activity is visible"
                testCase "long title and path do not displace a full model at 80 columns"
                <| fun _ ->
                    let original = state ()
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

                    let line = ClientChrome.statusWithActivity 80 true current
                    Expect.isTrue (line.StartsWith("…/project ·")) "directory stays first and keeps basename"
                    Expect.stringContains line "#abcd-o" "title abbreviation keeps Session identity"
                    Expect.stringContains line fullModel "full model ID has priority over the branch"
                    Expect.isLessThanOrEqual (TextWidth.measure line) 80 "all fields fit"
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

                    let line = ClientChrome.statusWithActivity 100 true current
                    Expect.isTrue (line.StartsWith("/project · git:topic ·")) "path and branch are distinct"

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
