module Galatea.App.ClientControlPanelTests

open System
open System.Collections.Concurrent
open System.Text.Json
open System.Threading
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private goal =
    { revision = 7L
      state = "waiting"
      objective = "Ship the report"

      reason = "Waiting for approval"
      evidence = [ "report-record" ] }

let private session id parent =
    { session = id
      selector = id
      title = Some "Report"
      preview = ""
      parent = parent
      state = "idle"
      goal = Some goal
      binding =
        { model = "fixture"
          reasoning_effort = None
          workdir = "/report"
          tools = [ "file.read" ]
          read_scope = [ "/report" ]
          write_scope = [] }
      budget_owner = "root"
      budget_limit = Some 1000L
      balance = Some 400L
      instance = "fixture"
      revision = 0L
      history_position = 0L
      active_calls = []
      tokens_charged = 600L
      blocked_calls = []
      running_calls = 0
      context =
        { estimated_tokens = Some 123L
          window_tokens = 4096L } }

let private call state =
    { session = "root"
      call = "approval-call"
      target = "check"
      state = state
      sequence = 10L

      arguments = None
      result = None
      problem = Some "Requires operator result" }

let private initial panelName =
    let created = ClientState.create "/report" "draft"
    let selected = session "root" None

    { created with
        connected = true
        sessions = Map.ofList [ selected.session, selected ]
        conversations =
            created.conversations.Add(
                "draft",
                { created.conversations["draft"] with
                    session = Some selected.session
                    workdir = selected.binding.workdir }
            )
        panel =
            Some
                { name = panelName
                  request = None
                  data = None
                  notice = None } }

let private inspectSized columns lines state verify =
    let mutable current = state
    let mutable invalidate = ignore
    let effects = ConcurrentQueue<ClientEffect>()

    let act action =
        let next, emitted =
            ClientTransition.update columns lines (ClientEvent.Act action) current

        current <- next
        emitted |> List.iter effects.Enqueue
        invalidate ()

    let panels =
        TerminalPanels
            { target = "draft"
              current = (fun () -> current)
              dispatch = act
              append = (fun _ _ -> ())
              palette = (fun () -> TerminalTheme.create None)
              reconnect = ignore
              openLink = ignore
              revealResult = ignore }

    let presentation = TestPresentation(columns, lines)
    use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

    let app, running =
        startView
            presentation
            (fun () ->
                let displayed =
                    if current.panel.IsNone && current.workView = ClientWorkView.Settings then
                        { current with
                            panel = Some current.settings }
                    else
                        current

                panels.Render(displayed, width = columns, height = lines))
            cancellation.Token

    invalidate <- app.Invalidate

    try
        verify
            presentation
            cancellation.Token
            act
            (fun next ->
                current <- next
                invalidate ())
            (fun () -> current, effects.ToArray() |> Array.toList)
    finally
        stopView app running

let private inspect state verify = inspectSized 110 32 state verify

let private shown (presentation: TestPresentation) (token: CancellationToken) value =
    presentation.WaitFor(value, token).GetAwaiter().GetResult()

let private absent (presentation: TestPresentation) (token: CancellationToken) value =
    presentation.WaitForAbsent(value, token).GetAwaiter().GetResult()

let private click (presentation: TestPresentation) key =
    let bounds =
        presentation.Bounds key
        |> Option.defaultWith (fun () -> failwith ("Missing control: " + key))

    let x, y = bounds.X + 1, bounds.Y + 1
    presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

let tests =
    testList
        "client control panels"
        [ testList
              "unit"
              [ testCase "a stopped Session keeps Resume available"
                <| fun _ ->
                    let state = initial "resume"

                    let stopped =
                        { state.sessions["root"] with
                            state = "stopped"
                            goal = None }

                    let state =
                        { state with
                            sessions = state.sessions.Add("root", stopped) }

                    Expect.isNone
                        (CommandAvailability.reason state (ClientAction.OpenPanel "resume"))
                        "stopping differs from idle"
                testCase "Preferences key editor stages changes without altering the composer"
                <| fun _ ->
                    let initialState = initial "preferences"
                    let composer = TextEditor "unsent draft"
                    let completion = CommandCompletion()
                    let history = [| "older draft" |], 0
                    let firstAction = ClientPreferences.actions[0].id
                    let secondAction = ClientPreferences.actions[1].id

                    let state =
                        { initialState with
                            workView = ClientWorkView.Settings
                            interaction =
                                { initialState.interaction with
                                    editors = initialState.interaction.editors.Add("draft:message", composer)
                                    completions = initialState.interaction.completions.Add("draft:message", completion)
                                    historyPositions =
                                        initialState.interaction.historyPositions.Add("draft:message", history) } }

                    inspectSized 110 72 state (fun presentation token _ _ snapshot ->
                        shown presentation token "Key bindings (comma-separated keys)"
                        click presentation "preferences:list"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> (fst (snapshot ())).interaction.preferenceAction = firstAction),
                                TimeSpan.FromSeconds 2.
                            ))
                            "first key action is selected"

                        click presentation "preferences:entry:keys"
                        presentation.Push "F9"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    (fst (snapshot ())).interaction.editors.TryFind "$preferences.keys"
                                    |> Option.exists (fun editor -> editor.Text = "F9")),
                                TimeSpan.FromSeconds 2.
                            ))
                            "key editor receives text"

                        click presentation "preferences:button:Apply keys"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    let current, _ = snapshot ()

                                    current.interaction.preferencesDraft
                                    |> Option.exists (fun draft ->
                                        ClientPreferences.bindingsFor draft firstAction = [ "F9" ])),
                                TimeSpan.FromSeconds 2.
                            ))
                            "Apply keys stages the selected binding"

                        let bounds = presentation.Bounds "preferences:list" |> Option.get
                        let x, y = bounds.X + 1, bounds.Y + 2
                        presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    let current, _ = snapshot ()

                                    current.interaction.preferenceAction = secondAction
                                    && (current.interaction.editors.TryFind "$preferences.keys"
                                        |> Option.exists (fun editor -> editor.Text = ""))),
                                TimeSpan.FromSeconds 2.
                            ))
                            "switching options loads the second action's keys"

                        click presentation "preferences:button:Discard changes"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> (fst (snapshot ())).interaction.preferencesDraft.IsNone),
                                TimeSpan.FromSeconds 2.
                            ))
                            "Discard clears staged bindings"

                        let current, _ = snapshot ()

                        Expect.equal
                            current.interaction.preferences
                            state.interaction.preferences
                            "effective keys stay unchanged"

                        Expect.isTrue
                            (obj.ReferenceEquals(current.interaction.editors["draft:message"], composer))
                            "composer editor is untouched"

                        Expect.isTrue
                            (obj.ReferenceEquals(current.interaction.completions["draft:message"], completion))
                            "composer completion is untouched"

                        Expect.equal
                            current.interaction.historyPositions["draft:message"]
                            history
                            "history is untouched")

                testCase "waiting goal is presented as Session attention"
                <| fun _ ->
                    let state = initial "sessions"

                    let entry =
                        JsonSerializer.SerializeToElement
                            {| session = "root"
                               parent = ""
                               selector = "root"
                               title = "Report"
                               preview = ""
                               state = "idle"
                               priority = 2
                               last_activity = 1
                               binding = {| workdir = "/report" |} |}

                    let row =
                        SessionListPresentation.rows state [ QueryResponseFixtures.entry entry ] Set.empty
                        |> List.head

                    Expect.stringContains row.label "Goal waiting" "recorded waiting state outranks idle"

                testCase "Goal shows recorded definition and preserves a prefilled edit"
                <| fun _ ->
                    inspect (initial "goal") (fun presentation token act _ _ ->
                        shown presentation token "Ship the report"
                        shown presentation token "Observations"
                        shown presentation token "Waiting for approval"
                        shown presentation token "Open evidence"
                        act ClientAction.BeginGoalEdit
                        shown presentation token "Objective")

                testCase "Goal apply submits the complete definition and reviews a changed revision"
                <| fun _ ->
                    let editing, _ =
                        ClientState.update (ClientEvent.Act ClientAction.BeginGoalEdit) (initial "goal")

                    let model = ClientState.panelModel editing

                    Expect.equal
                        model.fieldDrafts[("draft", "goal", "", "Objective")]
                        goal.objective
                        "the edit begins with the current objective"

                    let changedGoal =
                        { goal with
                            revision = 8L
                            objective = "Updated elsewhere" }

                    let selected = editing.sessions["root"]

                    let changed =
                        { editing with
                            sessions =
                                editing.sessions.Add(
                                    "root",
                                    { selected with
                                        goal = Some changedGoal }
                                ) }

                    let review, held =
                        ClientState.update (ClientEvent.Act ClientAction.ApplyGoalEdit) changed

                    Expect.isEmpty held "first apply after a live revision change only requests review"
                    Expect.isTrue ((ClientState.panelModel review).goalEdit.NeedsReview(Some 8L)) "review is explicit"

                    let reviewed, _ =
                        ClientState.update (ClientEvent.Act ClientAction.ReviewGoalEdit) review

                    let _, effects =
                        ClientState.update (ClientEvent.Act ClientAction.ApplyGoalEdit) reviewed

                    let payload =
                        effects
                        |> List.choose (function
                            | ClientEffect.Send(ControlRequest(_, body)) -> Some body
                            | _ -> None)
                        |> List.exactlyOne

                    Expect.equal (ClientJson.text "objective" payload) goal.objective "draft objective survives review"

                    Expect.isFalse (fst (payload.TryGetProperty "deadline")) "no Goal deadline"

                testCase "child Budget names the shared owner and has no child mutation"
                <| fun _ ->
                    let state = initial "budget"
                    let child = session "child" (Some "root")

                    let state =
                        { state with
                            sessions = state.sessions.Add(child.session, child)
                            conversations =
                                state.conversations.Add(
                                    "draft",
                                    { state.conversations["draft"] with
                                        session = Some child.session }
                                ) }

                    inspect state (fun presentation token _ _ _ ->
                        shown presentation token "Budget owner: root"
                        shown presentation token "shared root budget"
                        shown presentation token "Open root budget"
                        absent presentation token "Apply new total")

                testCase "Tools names host availability without claiming a model offer"
                <| fun _ ->
                    let entry: CapabilityEntry =
                        { id = "tool:file.read"
                          kind = "tool"
                          name = "file.read"
                          description = "Read a file"
                          source = Some "built-in"
                          contract_key = Some "file.read"
                          selected = Some true
                          available = Some false
                          activation = None
                          reason = Some "Scope denied"
                          shortened = false }

                    let state = initial "tools"

                    let state =
                        { state with
                            capabilities =
                                Map.ofList
                                    [ "draft",
                                      { query = ""
                                        entries = [ entry ]
                                        cursor = None
                                        version = "v1"
                                        sessionId = "root"
                                        status = "ready"
                                        notice = None } ] }

                    inspect state (fun presentation token _ _ _ ->
                        shown presentation token "Selected tools: file.read"
                        shown presentation token "file.read · selected · unavailable"
                        shown presentation token "request offer.")

                testCase "a pending panel response does not move the controls below the title"
                <| fun _ ->
                    let settled = initial "settings"

                    let pending =
                        { settled with
                            panel =
                                settled.panel
                                |> Option.map (fun panel ->
                                    { panel with
                                        request = Some "settings-get" }) }

                    inspect pending (fun presentation token _ replace _ ->
                        shown presentation token "Loading"

                        let tabRow () =
                            presentation.Bounds "settings:button:Interface" |> Option.map _.Y

                        let loadingY = tabRow ()
                        Expect.isSome loadingY "the tabs render while the request is pending"
                        replace settled
                        absent presentation token "Loading"
                        Expect.equal (tabRow ()) loadingY "the response leaves each control in place")
                testCase "settings and connection setup submit the reviewed draft version"
                <| fun _ ->
                    for panelName, buttonName in [ "settings", "Apply"; "setup", "Save defaults" ] do
                        let state = initial panelName

                        let settings =
                            { SettingsFixtures.defaults with
                                version = "v2" }

                        let model =
                            { TerminalPanelModel.empty with
                                settingsScope = "Defaults" }
                            |> TerminalPanelModel.update (
                                TerminalPanelAction.SelectDefaultField("model", "my-edit", "v1")
                            )

                        let state =
                            { state with
                                panel =
                                    state.panel
                                    |> Option.map (fun panel ->
                                        { panel with
                                            data = Some(ClientPanelData.Settings settings) })
                                panelModels = Map.ofList [ "draft", model ] }

                        inspectSized 110 50 state (fun presentation token _ _ snapshot ->
                            shown presentation token "Saved model: echo"
                            shown presentation token buttonName
                            click presentation (panelName + ":button:" + buttonName)

                            let submitted =
                                SpinWait.SpinUntil(
                                    (fun () ->
                                        snapshot ()
                                        |> snd
                                        |> List.exists (function
                                            | ClientEffect.Send(Request.Settings(_, SettingsRequest.SetDefaults _)) ->
                                                true
                                            | _ -> false)),
                                    TimeSpan.FromSeconds 2.
                                )

                            Expect.isTrue submitted "the form submits through client state"

                            let request =
                                snapshot ()
                                |> snd
                                |> List.pick (function
                                    | ClientEffect.Send(Request.Settings(_, request)) -> Some request
                                    | _ -> None)

                            Expect.equal
                                request
                                (SettingsRequest.SetDefaults("v1", [ SettingEdit.Model(Some "my-edit") ]))
                                "both forms preserve the old version and submit only the draft"

                            shown presentation token "Saving defaults. New edits remain in the draft."

                            Expect.isNone
                                (presentation.Bounds(panelName + ":button:" + buttonName))
                                "the form shows its pending save instead of another save button")
                testCase "Tools Edit access opens current Session settings and Apply binds this Session"
                <| fun _ ->
                    let state = initial "tools"

                    let state =
                        { state with
                            panelModels =
                                Map.ofList
                                    [ "draft",
                                      { TerminalPanelModel.empty with
                                          settingsScope = "Defaults" } ] }

                    inspect state (fun presentation token act _ snapshot ->
                        shown presentation token "Edit access"
                        click presentation "tools:button:Edit access"
                        shown presentation token "Current Session. Changes are refused"

                        let opened, _ = snapshot ()
                        Expect.equal (ClientState.panelModel opened).settingsScope "Session" "scope is reset"

                        act (
                            ClientAction.UpdatePanel(
                                "draft",
                                TerminalPanelAction.SelectSessionField(
                                    ("draft", "settings", "Session", "read_scope"),
                                    "read_scope",
                                    "/report\n/shared"
                                )
                            )
                        )

                        shown presentation token "read_scope:"
                        click presentation "settings:button:Apply"

                        let submitted =
                            SpinWait.SpinUntil(
                                (fun () ->
                                    let _, effects = snapshot ()

                                    effects
                                    |> List.exists (function
                                        | ClientEffect.Send(ControlRequest(_, body)) ->
                                            ClientJson.text "control" body = "bind"
                                        | _ -> false)),
                                TimeSpan.FromSeconds 2.
                            )

                        Expect.isTrue submitted "Apply dispatches a binding request"

                        let _, emitted = snapshot ()

                        let binding =
                            emitted
                            |> List.choose (function
                                | ClientEffect.Send(ControlRequest(_, body)) when
                                    ClientJson.text "control" body = "bind"
                                    ->
                                    Some body
                                | _ -> None)
                            |> List.exactlyOne

                        Expect.equal (ClientJson.text "session" binding) "root" "Apply targets the selected Session"

                        Expect.equal
                            (ClientJson.array "read_scope" binding |> List.map _.GetString())
                            [ "/report"; "/shared" ]
                            "Apply submits the access scope")

                testCase "Archived Session panels show unavailable details and request exact metadata"
                <| fun _ ->
                    for panelName, unavailableText, falseClaim in
                        [ "status", "Session details are unavailable", "Local conversation draft"
                          "goal", "Goal information is unavailable", "No goal is recorded"
                          "budget", "Budget information is unavailable", "local draft"
                          "tools", "Session tool binding is unavailable", "Local conversation draft" ] do
                        let archived =
                            { initial panelName with
                                sessions = Map.empty }

                        inspect archived (fun presentation token _ _ snapshot ->
                            shown presentation token unavailableText
                            absent presentation token falseClaim
                            shown presentation token "Refresh Session details"
                            click presentation (panelName + ":button:Refresh Session details")

                            let requested =
                                SpinWait.SpinUntil(
                                    (fun () ->
                                        let _, effects = snapshot ()

                                        effects
                                        |> List.exists (function
                                            | ClientEffect.Send(Request.Sessions(_, body)) ->
                                                body.session_id = Some "root"
                                            | _ -> false)),
                                    TimeSpan.FromSeconds 2.
                                )

                            Expect.isTrue requested (panelName + " refreshes exact archived metadata"))

                testCase "Notice offers return to the retained newer editor after restore"
                <| fun _ ->
                    let recovered =
                        { target = "draft"
                          text = "failed message"
                          references = []
                          editor = TextEditor("failed message")
                          admission = "rejected" }

                    let state = initial "notice"

                    let state =
                        { state with
                            retainedNewerDrafts =
                                Map.ofList
                                    [ "request-1",
                                      { recovered = recovered
                                        editor = TextEditor("newer message")
                                        references = [] } ]
                            interaction =
                                { state.interaction with
                                    editors = state.interaction.editors.Add("draft:message", recovered.editor) } }

                    inspect state (fun presentation token _ _ snapshot ->
                        shown presentation token "Return to newer draft"
                        click presentation "recovered.return:request-1"
                        absent presentation token "Return to newer draft"

                        let returned, _ = snapshot ()

                        Expect.equal
                            returned.interaction.editors["draft:message"].Text
                            "newer message"
                            "return restores editor")

                testCase "Confirmed admission keeps copy but hides duplicate restore"
                <| fun _ ->
                    let recovered =
                        { target = "draft"
                          text = "already accepted"
                          references = []
                          editor = TextEditor("already accepted")
                          admission = "accepted" }

                    let state =
                        { initial "notice" with
                            recoveredDrafts = Map.ofList [ "request-1", recovered ] }

                    inspect state (fun presentation token _ _ _ ->
                        shown presentation token "Copy recovered message"
                        absent presentation token "Restore recovered message")

                testCase "Archived attention row opens a source view while Session details load"
                <| fun _ ->
                    let row =
                        JsonSerializer.SerializeToElement
                            {| session = "root"
                               parent = ""
                               selector = "root"
                               title = "Report"
                               preview = ""
                               state = "ended"
                               priority = 0
                               activity = "Needs resolution: check"
                               last_activity = 1
                               binding = {| workdir = "/report" |} |}

                    let state = initial "sessions"

                    let state =
                        { state with
                            sessions = Map.empty
                            panelModels =
                                Map.ofList
                                    [ "draft",
                                      { TerminalPanelModel.empty with
                                          sessionRows = Map.ofList [ "root", QueryResponseFixtures.entry row ]
                                          focusedSessionId = Some "root" } ] }

                    inspect state (fun presentation token _ _ snapshot ->
                        shown presentation token "Open attention reason"
                        click presentation "sessions:button:Open attention reason"
                        shown presentation token "Session details are loading"

                        let opened, effects = snapshot ()
                        Expect.equal opened.panel.Value.name "status" "known attention leads to Status source"

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Sessions(_, body)) -> body.session_id = Some "root"
                                 | _ -> false))
                            "the retained Session metadata is loaded")


                testCase "unknown outcomes remain inspectable without result replacement controls"
                <| fun _ ->
                    let state = initial "call"

                    let model =
                        { TerminalPanelModel.empty with
                            selectedCall = "approval-call" }

                    let state =
                        { state with
                            calls = Map.ofList [ "approval-call", call "blocked" ]
                            panelModels = Map.ofList [ "draft", model ] }

                    inspect state (fun presentation token _ replace _ ->
                        absent presentation token "Resolution evidence"
                        absent presentation token "Mark failed"

                        replace
                            { state with
                                calls = Map.ofList [ "approval-call", call "completed" ] }

                        absent presentation token "Mark failed")

                testCase "Call source remains actionable when only the Session blocker ID is cached"
                <| fun _ ->
                    let state = initial "call"
                    let selected = state.sessions["root"]

                    let state =
                        { state with
                            sessions =
                                state.sessions.Add(
                                    "root",
                                    { selected with
                                        blocked_calls = [ "approval-call" ] }
                                )
                            panelModels =
                                Map.ofList
                                    [ "draft",
                                      { TerminalPanelModel.empty with
                                          selectedCall = "approval-call" } ] }

                    inspect state (fun presentation token _ _ _ ->
                        shown presentation token "blocked (Session snapshot)"
                        absent presentation token "Resolution evidence"
                        absent presentation token "Mark failed") ] ]
