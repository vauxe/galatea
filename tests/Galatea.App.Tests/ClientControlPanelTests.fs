module Galatea.App.ClientControlPanelTests

open System
open System.Collections.Concurrent
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Galatea.Protocol
open Galatea.Terminal
open Galatea.Tui
open Galatea.App.TerminalInteractionTests

let private goal =
    { revision = 7L
      state = GoalRunState.Waiting
      objective = "Ship the report"

      reason = "Waiting for approval"
      evidence = [ RecordId.create "report-record" ] }

let private session id parent =
    { session = id
      selector = id
      title = Some "Report"
      preview = ""
      parent = parent
      state = SessionRunState.Idle
      goal = Some goal
      binding =
        { model = "fixture"
          reasoning_effort = None
          workdir = "/report"
          tools = [ "file.read" ]
          read_scope = [ "/report" ]
          write_scope = [] }
      question = None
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
      target = (CallTargetView.Tool "check")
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
        activePanel = Some 1L
        viewSequence = 1L
        panels =
            created.panels.Add(
                1L,
                { saveOnClose = true
                  view = PanelViewState.Empty
                  viewIdentity = 0L
                  owner = created.selected
                  tree = DirectoryTree.empty
                  searchSource = None
                  name = panelName
                  request = None
                  data = None
                  notice = None }
            ) }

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
                            activePanel = Some current.settingsView }
                    else
                        current

                let reader =
                    if displayed.panel.IsNone && displayed.workView = ClientWorkView.Conversation then
                        ClientState.readerPanel displayed
                        |> Option.map (fun panel -> { panel with name = PanelKind.Reader })
                    else
                        None

                panels.Render(displayed, ?panel = reader, width = columns, height = lines))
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

let private click (presentation: TestPresentation) token key =
    let bounds = presentation.WaitForBounds(key, token).GetAwaiter().GetResult()

    let x, y = bounds.X + 1, bounds.Y + 1
    presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)

let private focusEditor (presentation: TestPresentation) token key =
    click presentation token key
    presentation.WaitForFocusedMetric(key, token).GetAwaiter().GetResult()

// Synchronous terminal assertions must leave pool workers available for the UI continuations they await.
let private panelCase name verify =
    testCaseAsync
        name
        (async {
            do!
                Task.Factory.StartNew(
                    Action verify,
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                )
                |> Async.AwaitTask
        })

let tests =
    testList
        "client control panels"
        [ testList
              "unit"
              [ panelCase "a stopped Session keeps Resume available"
                <| fun _ ->
                    let state = initial PanelKind.Resume

                    let stopped =
                        { state.sessions["root"] with
                            state = SessionRunState.Stopped
                            goal = None }

                    let state =
                        { state with
                            sessions = state.sessions.Add("root", stopped) }

                    Expect.isNone
                        (CommandAvailability.reason state (ClientAction.OpenPanel PanelKind.Resume))
                        "stopping differs from idle"
                panelCase "Preferences key editor stages changes without altering the composer"
                <| fun _ ->
                    let initialState = initial PanelKind.Preferences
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
                                    editors =
                                        initialState.interaction.editors.Add((EditorKey.Message "draft"), composer)
                                    completions =
                                        initialState.interaction.completions.Add(
                                            (EditorKey.Message "draft"),
                                            completion
                                        )
                                    historyPositions =
                                        initialState.interaction.historyPositions.Add(
                                            (EditorKey.Message "draft"),
                                            history
                                        ) } }

                    inspectSized 110 72 state (fun presentation token _ _ snapshot ->
                        shown presentation token "Key bindings (comma-separated keys)"
                        click presentation token "preferences:list"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> (fst (snapshot ())).interaction.preferenceAction = firstAction),
                                TimeSpan.FromSeconds 2.
                            ))
                            "first key action is selected"

                        focusEditor presentation token "preferences:entry:keys"
                        presentation.Push "F9"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    (fst (snapshot ())).interaction.editors.TryFind EditorKey.PreferenceKeys
                                    |> Option.exists (fun editor -> editor.Text = "F9")),
                                TimeSpan.FromSeconds 2.
                            ))
                            "key editor receives text"

                        click presentation token "preferences:button:Apply keys"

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

                        presentation.TabToMetric("preferences:list", token)
                        presentation.Push "\u001b[H\u001b[B\r"

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () ->
                                    let current, _ = snapshot ()

                                    current.interaction.preferenceAction = secondAction
                                    && (current.interaction.editors.TryFind EditorKey.PreferenceKeys
                                        |> Option.exists (fun editor -> editor.Text = ""))),
                                TimeSpan.FromSeconds 2.
                            ))
                            "switching options loads the second action's keys"

                        click presentation token "preferences:button:Discard changes"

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
                            (obj.ReferenceEquals(current.interaction.editors[(EditorKey.Message "draft")], composer))
                            "composer editor is untouched"

                        Expect.isTrue
                            (obj.ReferenceEquals(
                                current.interaction.completions[(EditorKey.Message "draft")],
                                completion
                            ))
                            "composer completion is untouched"

                        Expect.equal
                            current.interaction.historyPositions[(EditorKey.Message "draft")]
                            history
                            "history is untouched")

                panelCase "waiting goal is presented as Session attention"
                <| fun _ ->
                    let state = initial PanelKind.Sessions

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

                panelCase "Goal shows recorded definition and preserves a prefilled edit"
                <| fun _ ->
                    inspect (initial PanelKind.Goal) (fun presentation token act _ _ ->
                        shown presentation token "Ship the report"
                        shown presentation token "Observations"
                        shown presentation token "Waiting for approval"
                        shown presentation token "Open evidence"
                        act ClientAction.BeginGoalEdit
                        shown presentation token "Objective")

                panelCase "Goal apply submits the complete definition and reviews a changed revision"
                <| fun _ ->
                    let editing, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act ClientAction.BeginGoalEdit)
                            (initial PanelKind.Goal)

                    let model = ClientState.panelModel editing

                    Expect.equal
                        model.fields[PanelField.GoalObjective].Text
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
                        (ClientTransition.update 120 40) (ClientEvent.Act ClientAction.ApplyGoalEdit) changed

                    Expect.isEmpty held "first apply after a live revision change only requests review"
                    Expect.isTrue ((ClientState.panelModel review).goalEdit.NeedsReview(Some 8L)) "review is explicit"

                    let reviewed, _ =
                        (ClientTransition.update 120 40) (ClientEvent.Act ClientAction.ReviewGoalEdit) review

                    let _, effects =
                        (ClientTransition.update 120 40) (ClientEvent.Act ClientAction.ApplyGoalEdit) reviewed

                    let payload =
                        effects
                        |> List.choose (function
                            | ClientEffect.Send(ControlRequest(_, body)) -> Some body
                            | _ -> None)
                        |> List.exactlyOne

                    Expect.equal (ClientJson.text "objective" payload) goal.objective "draft objective survives review"

                    Expect.isFalse (fst (payload.TryGetProperty "deadline")) "no Goal deadline"

                panelCase "child Budget names the shared owner and has no child mutation"
                <| fun _ ->
                    let state = initial PanelKind.Budget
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

                panelCase "Tools names host availability without claiming a model offer"
                <| fun _ ->
                    let entry: CapabilityEntry =
                        { id = "tool:file.read"
                          kind = CapabilityKind.Tool
                          name = "file.read"
                          description = "Read a file"
                          source = Some "built-in"
                          contract_key = Some "file.read"
                          selected = Some true
                          available = Some false
                          activation = None
                          reason = Some "Scope denied"
                          shortened = false }

                    let state = initial PanelKind.Tools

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
                                        status = CapabilityStatus.Ready
                                        notice = None } ] }

                    inspect state (fun presentation token _ _ _ ->
                        shown presentation token "Selected tools: file.read"
                        shown presentation token "file.read · selected · unavailable"
                        shown presentation token "request offer.")

                panelCase "a pending panel response does not move the controls below the title"
                <| fun _ ->
                    let settled = initial PanelKind.Settings

                    let pending =
                        { settled with
                            panels =
                                settled.panels
                                |> Map.change
                                    settled.activePanel.Value
                                    (Option.map (fun panel ->
                                        { panel with
                                            request = Some "settings-get" })) }

                    inspect pending (fun presentation token _ replace _ ->
                        shown presentation token "Loading"

                        let tabRow () =
                            presentation.Bounds "settings:button:Interface" |> Option.map _.Y

                        let loadingY = tabRow ()
                        Expect.isSome loadingY "the tabs render while the request is pending"
                        replace settled
                        absent presentation token "Loading"
                        Expect.equal (tabRow ()) loadingY "the response leaves each control in place")
                panelCase "setup and settings share field text, cursor and undo without staging cursor movement"
                <| fun () ->
                    let state =
                        initial PanelKind.Setup
                        |> ClientPanels.update 1L (fun panel ->
                            { panel with
                                data = Some(ClientPanelData.Settings SettingsFixtures.defaults) })

                    inspectSized 110 50 state (fun presentation token act _ snapshot ->
                        shown presentation token "model:"
                        focusEditor presentation token "setup:entry:model"
                        presentation.Push "\u001b[H"

                        let focused () =
                            let state, _ = snapshot ()
                            (ClientState.panelModel state).fields.TryFind(PanelField.Default SettingField.Model)

                        Expect.isTrue
                            (SpinWait.SpinUntil(
                                (fun () -> focused () |> Option.exists (fun editor -> editor.Cursor = 0)),
                                2000
                            ))
                            "cursor moved"

                        let before, _ = snapshot ()

                        Expect.isNone
                            (ClientState.panelModel before).defaultsDraft
                            "focus and cursor movement stage no write"

                        presentation.Push "next-"
                        shown presentation token "next-echo"
                        let edited, _ = snapshot ()

                        let field =
                            (ClientState.panelModel edited).fields[PanelField.Default SettingField.Model]

                        Expect.equal
                            (ClientState.panelModel edited).defaultValues
                            (Map.ofList [ SettingField.Model, "next-echo" ])
                            "only edited text is submitted"

                        act ClientAction.OpenSettings

                        act (
                            ClientAction.UpdatePanel(
                                "draft",
                                TerminalPanelAction.SetSettingsScope SettingsScope.Defaults
                            )
                        )

                        act (
                            ClientAction.UpdatePanel(
                                "draft",
                                TerminalPanelAction.SelectDefaultField(SettingField.Model, "server", "later")
                            )
                        )

                        shown presentation token "next-echo"
                        let selected, _ = snapshot ()

                        let returned =
                            (ClientState.panelModel selected).fields[PanelField.Default SettingField.Model]

                        Expect.equal returned.Cursor field.Cursor "switching editors preserves cursor"
                        Expect.equal (returned.Undo()).Text "echo" "undo retains the original edit history"

                        Expect.equal
                            (ClientState.panelModel selected).defaultsDraft.Value.version
                            SettingsFixtures.defaults.version
                            "switching does not rebase edits")

                panelCase "model choices keep Session scope after editing defaults"
                <| fun () ->
                    let state = initial PanelKind.Model

                    let state =
                        { state with
                            panelModels =
                                Map.ofList
                                    [ "draft",
                                      { TerminalPanelModel.empty with
                                          settingsScope = SettingsScope.Defaults } ] }

                    inspect state (fun presentation token _ _ snapshot ->
                        shown presentation token "Model:"
                        focusEditor presentation token "model:entry:Model"
                        presentation.Push "\u001b[Hnew-"
                        shown presentation token "new-"
                        click presentation token "model:button:Use in this Session"

                        let submitted () =
                            let _, effects = snapshot ()

                            effects
                            |> List.tryPick (function
                                | ClientEffect.Send(Request.Control(_, ControlRequest.Bind(_, binding))) ->
                                    binding.model
                                | _ -> None)

                        Expect.isTrue
                            (SpinWait.SpinUntil((fun () -> submitted().IsSome), 2000))
                            "Apply sends the visible edited model"

                        Expect.isTrue
                            (submitted().Value.StartsWith("new-", StringComparison.Ordinal))
                            "the prior defaults scope cannot hide the candidate")

                panelCase "reader actions submit the byte offset belonging to the displayed file"
                <| fun () ->
                    for file, offset in [ "/report/a.txt", 2L; "/report/b.txt", 5L ] do
                        let state = initial PanelKind.ReaderActions

                        let page =
                            { path = file
                              version = "v1"
                              text = Some "0123456789"
                              rangeStart = 0L
                              rangeEnd = 10L
                              totalBytes = 10L
                              comparison = None
                              mediaType = Some "text/plain"
                              lineStart = Some 1L }

                        let reader =
                            { kind = PanelKind.Files
                              path = file
                              request = None
                              data = Some((WorkspaceReply.Preview >> ClientPanelData.Workspace) page)
                              notice = None }

                        let model =
                            { TerminalPanelModel.empty with
                                fields =
                                    Map.ofList
                                        [ PanelField.ByteOffset "/report/a.txt", TextEditor "2"
                                          PanelField.ByteOffset "/report/b.txt", TextEditor "5" ] }

                        let view =
                            { state.conversations["draft"] with
                                reader = Some reader
                                readerVisible = true }

                        let state =
                            { state with
                                panelModels = Map.ofList [ "draft", model ]
                                conversations = state.conversations.Add("draft", view) }

                        inspectSized 110 50 state (fun presentation token _ _ snapshot ->
                            shown presentation token "Go to byte"
                            click presentation token "reader-actions:button:Go"

                            let submitted =
                                SpinWait.SpinUntil(
                                    (fun () ->
                                        let _, effects = snapshot ()

                                        effects
                                        |> List.exists (function
                                            | ClientEffect.Send(Request.Workspace(_,
                                                                                  { action = WorkspaceAction.Preview(path,
                                                                                                                     PreviewPosition.Offset position,
                                                                                                                     _) })) ->
                                                path = file && position = offset
                                            | _ -> false)),
                                    TimeSpan.FromSeconds 2.
                                )

                            Expect.isTrue
                                submitted
                                "navigation uses the displayed file and its independent draft offset")

                panelCase "settings and connection setup submit the reviewed draft version"
                <| fun _ ->
                    for panelName, buttonName in [ PanelKind.Settings, "Apply"; PanelKind.Setup, "Save defaults" ] do
                        let state = initial panelName

                        let settings =
                            { SettingsFixtures.defaults with
                                version = "v2" }

                        let model =
                            { TerminalPanelModel.empty with
                                settingsScope = SettingsScope.Defaults }
                            |> TerminalPanelModel.update (
                                TerminalPanelAction.SelectDefaultField(SettingField.Model, "my-edit", "v1")
                            )

                        let state =
                            { state with
                                panels =
                                    state.panels
                                    |> Map.change
                                        state.activePanel.Value
                                        (Option.map (fun panel ->
                                            { panel with
                                                data = Some(ClientPanelData.Settings settings) }))
                                panelModels = Map.ofList [ "draft", model ] }

                        inspectSized 110 50 state (fun presentation token _ _ snapshot ->
                            shown presentation token "Saved model: echo"
                            shown presentation token buttonName
                            click presentation token (panelName.key + ":button:" + buttonName)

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

                            presentation
                                .WaitForNoBounds(panelName.key + ":button:" + buttonName, token)
                                .GetAwaiter()
                                .GetResult()

                            Expect.isNone
                                (presentation.Bounds(panelName.key + ":button:" + buttonName))
                                "the form shows its pending save instead of another save button")
                panelCase "Tools Edit access opens current Session settings and Apply binds this Session"
                <| fun _ ->
                    let state = initial PanelKind.Tools

                    let state =
                        { state with
                            panelModels =
                                Map.ofList
                                    [ "draft",
                                      { TerminalPanelModel.empty with
                                          settingsScope = SettingsScope.Defaults } ] }

                    inspect state (fun presentation token act _ snapshot ->
                        shown presentation token "Edit access"
                        click presentation token "tools:button:Edit access"
                        shown presentation token "Current Session. Changes are refused"

                        let opened, _ = snapshot ()

                        Expect.equal
                            (ClientState.panelModel opened).settingsScope
                            SettingsScope.Session
                            "scope is reset"

                        act (
                            ClientAction.UpdatePanel(
                                "draft",
                                TerminalPanelAction.SelectSessionField(SettingField.ReadScope, "/report\n/shared")
                            )
                        )

                        shown presentation token "read_scope:"
                        click presentation token "settings:button:Apply"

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

                panelCase "Archived Session panels show unavailable details and request exact metadata"
                <| fun _ ->
                    for panelName, unavailableText, falseClaim in
                        [ PanelKind.Status, "Session details are unavailable", "Local conversation draft"
                          PanelKind.Goal, "Goal information is unavailable", "No goal is recorded"
                          PanelKind.Budget, "Budget information is unavailable", "local draft"
                          PanelKind.Tools, "Session tool binding is unavailable", "Local conversation draft" ] do
                        let archived =
                            { initial panelName with
                                sessions = Map.empty }

                        inspect archived (fun presentation token _ _ snapshot ->
                            shown presentation token unavailableText
                            absent presentation token falseClaim
                            shown presentation token "Refresh Session details"
                            click presentation token (panelName.key + ":button:Refresh Session details")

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

                            Expect.isTrue requested (panelName.key + " refreshes exact archived metadata"))

                panelCase "Notice offers return to the retained newer editor after restore"
                <| fun _ ->
                    let recovered =
                        { target = "draft"
                          text = "failed message"
                          references = []
                          editor = TextEditor("failed message")
                          admission = AdmissionState.Refused }

                    let state = initial PanelKind.Notice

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
                                    editors =
                                        state.interaction.editors.Add((EditorKey.Message "draft"), recovered.editor) } }

                    inspect state (fun presentation token _ _ snapshot ->
                        shown presentation token "Return to newer draft"
                        click presentation token "recovered.return:request-1"
                        absent presentation token "Return to newer draft"

                        let returned, _ = snapshot ()

                        Expect.equal
                            returned.interaction.editors[(EditorKey.Message "draft")].Text
                            "newer message"
                            "return restores editor")

                panelCase "Confirmed admission keeps copy but hides duplicate restore"
                <| fun _ ->
                    let recovered =
                        { target = "draft"
                          text = "already accepted"
                          references = []
                          editor = TextEditor("already accepted")
                          admission = AdmissionState.Accepted }

                    let state =
                        { initial PanelKind.Notice with
                            recoveredDrafts = Map.ofList [ "request-1", recovered ] }

                    inspect state (fun presentation token _ _ _ ->
                        shown presentation token "Copy recovered message"
                        absent presentation token "Restore recovered message")

                panelCase "Archived attention row opens a source view while Session details load"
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

                    let state = initial PanelKind.Sessions

                    let state =
                        { state with
                            sessions = Map.empty
                            panels =
                                state.panels.Add(
                                    state.activePanel.Value,
                                    { state.panel.Value with
                                        view =
                                            { state.panel.Value.view with
                                                focusedSessionId = Some "root" }
                                        data =
                                            Some(
                                                ClientPanelData.Sessions
                                                    { entries = [ QueryResponseFixtures.entry row ]
                                                      cursor = None }
                                            ) }
                                ) }

                    inspect state (fun presentation token _ _ snapshot ->
                        shown presentation token "Open attention reason"
                        click presentation token "sessions:button:Open attention reason"
                        shown presentation token "Session details are loading"

                        let opened, effects = snapshot ()
                        Expect.equal opened.panel.Value.name PanelKind.Status "known attention leads to Status source"

                        Expect.isTrue
                            (effects
                             |> List.exists (function
                                 | ClientEffect.Send(Request.Sessions(_, body)) -> body.session_id = Some "root"
                                 | _ -> false))
                            "the retained Session metadata is loaded")


                panelCase "unknown outcomes remain inspectable without result replacement controls"
                <| fun _ ->
                    let state = initial PanelKind.Call

                    let model =
                        { TerminalPanelModel.empty with
                            selectedCall = "approval-call" }

                    let state =
                        { state with
                            calls = Map.ofList [ "approval-call", call CallRunState.Blocked ]
                            panelModels = Map.ofList [ "draft", model ] }

                    inspect state (fun presentation token _ replace _ ->
                        absent presentation token "Resolution evidence"
                        absent presentation token "Mark failed"

                        replace
                            { state with
                                calls = Map.ofList [ "approval-call", call (CallRunState.Other "completed") ] }

                        absent presentation token "Mark failed")

                panelCase "Call source remains actionable when only the Session blocker ID is cached"
                <| fun _ ->
                    let state = initial PanelKind.Call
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
