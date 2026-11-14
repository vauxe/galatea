module Galatea.App.ClientControlPanelTests

open System
open System.Collections.Concurrent
open System.Text.Json
open System.Threading
open Expecto
open Galatea.TestSupport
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
          tools = [ "file.read" ] }
      question = None
      budget_owner = "root"
      budget_limit = Some 1000L
      balance = Some 400L
      instance = "fixture"
      revision = 0L
      history_position = 0L
      path_position = 0L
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
      approval = None
      summary = None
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
                  state = PanelState.create panelName |> PanelState.withData (None)
                  request = None
                  notice = None }
            ) }

let private inspectSized columns lines state verify =
    task {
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
                            |> Option.map (fun panel ->
                                { panel with
                                    state = PanelState.Reader(panel.data |> Option.bind ClientPanelData.workspace) })
                        else
                            None

                    panels.Render(displayed, ?panel = reader, width = columns, height = lines))
                cancellation.Token

        invalidate <- app.Invalidate

        do!
            (Galatea.TestSupport.withAsyncCleanup
                (fun () ->
                    task {
                        return!
                            verify
                                presentation
                                cancellation.Token
                                act
                                (fun next ->
                                    current <- next
                                    invalidate ())
                                (fun () -> current, effects.ToArray() |> Array.toList)
                    })
                (fun () -> task { return! stopView app running }))
    }

let private inspect state verify =
    task { return! inspectSized 110 32 state verify }

let private shown (presentation: TestPresentation) (token: CancellationToken) value =
    task { return! presentation.WaitFor(value, token) }

let private absent (presentation: TestPresentation) (token: CancellationToken) value =
    task { return! presentation.WaitForAbsent(value, token) }

let private click (presentation: TestPresentation) token key =
    task {
        let! bounds = presentation.WaitForBounds(key, token)
        let x, y = bounds.X + 1, bounds.Y + 1
        return presentation.Push(sprintf "\u001b[<0;%d;%dM\u001b[<0;%d;%dm" x y x y)
    }

let private focusEditor (presentation: TestPresentation) token key =
    task {
        do! click presentation token key
        return! presentation.WaitForFocusedMetric(key, token)
    }

let tests =
    testList
        "client control panels"
        [ testList
              "unit"
              [ testCase "a stopped Session keeps Resume available"
                <| fun _ ->
                    let state = initial PanelKind.Status

                    let stopped =
                        { state.sessions["root"] with
                            state = SessionRunState.Stopped
                            goal = None }

                    let state =
                        { state with
                            sessions = state.sessions.Add("root", stopped) }

                    Expect.isNone
                        (CommandAvailability.reason state (ClientAction.ResumeAgent))
                        "stopping differs from idle"
                testCaseTask "Preferences drafts stage changes without altering the composer"
                <| fun () ->
                    task {
                        let initialState = initial PanelKind.Preferences
                        let composer = TextEditor "unsent draft"
                        let completion = CommandCompletion()
                        let history = [| "older draft" |], 0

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

                        do!
                            inspectSized 110 72 state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Symbols: Unicode"

                                            do! click presentation token "preferences:button:Symbols: Unicode"


                                            let! awaited1 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () ->
                                                        (fst (snapshot ())).interaction.preferencesDraft
                                                        |> Option.exists _.simpleSymbols),
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited1) "the symbol change is staged"

                                            do! click presentation token "preferences:button:Discard changes"


                                            let! awaited2 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () -> (fst (snapshot ())).interaction.preferencesDraft.IsNone),
                                                    TimeSpan.FromSeconds 2.
                                                )

                                            Expect.isTrue (awaited2) "Discard clears staged preferences"
                                            let current, _ = snapshot ()

                                            Expect.equal
                                                current.interaction.preferences
                                                state.interaction.preferences
                                                "effective preferences stay unchanged"

                                            Expect.isTrue
                                                (obj.ReferenceEquals(
                                                    current.interaction.editors[(EditorKey.Message "draft")],
                                                    composer
                                                ))
                                                "composer editor is untouched"

                                            Expect.isTrue
                                                (obj.ReferenceEquals(
                                                    current.interaction.completions[(EditorKey.Message "draft")],
                                                    completion
                                                ))
                                                "composer completion is untouched"

                                            return
                                                Expect.equal
                                                    current.interaction.historyPositions[(EditorKey.Message "draft")]
                                                    history
                                                    "history is untouched"
                                        }
                                })

                    }

                testCase "waiting goal is presented as Session attention"
                <| fun _ ->
                    let state = initial PanelKind.Sessions

                    let entry =
                        HostJson.serializeToElement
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

                testCaseTask "Goal shows recorded definition and preserves a prefilled edit"
                <| fun () ->
                    task {
                        do!
                            inspect (initial PanelKind.Goal) (fun presentation token act _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Ship the report"
                                            do! shown presentation token "Observations"
                                            do! shown presentation token "Waiting for approval"
                                            do! shown presentation token "Open evidence"
                                            act ClientAction.BeginGoalEdit
                                            return! shown presentation token "Objective"
                                        }
                                })

                    }

                testCase "Goal apply submits the complete definition and reviews a changed revision"
                <| fun _ ->
                    let editing, _ =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act ClientAction.BeginGoalEdit)
                            (initial PanelKind.Goal)

                    Expect.equal
                        (ClientState.panelEditor PanelField.GoalObjective "" editing).Text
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
                    Expect.isTrue ((ClientState.panelState review).goalEdit.NeedsReview(Some 8L)) "review is explicit"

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

                testCaseTask "child Budget names the shared owner and has no child mutation"
                <| fun () ->
                    task {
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

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Budget owner: root"
                                            do! shown presentation token "shared root budget"
                                            do! shown presentation token "Open root budget"
                                            return! absent presentation token "Apply new total"
                                        }
                                })

                    }

                testCaseTask "Tools names host availability without claiming a model offer"
                <| fun () ->
                    task {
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

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Selected tools: file.read"

                                            do! shown presentation token "file.read · selected · unavailable"

                                            return! shown presentation token "request offer."
                                        }
                                })

                    }

                testCaseTask "a pending panel response does not move the controls below the title"
                <| fun () ->
                    task {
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

                        do!
                            inspect pending (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Loading"

                                            let tabRow () =
                                                presentation.Bounds "settings:button:Interface" |> Option.map _.Y

                                            let! loadingBounds =
                                                presentation.WaitForBounds("settings:button:Interface", token)

                                            let loadingY = Some loadingBounds.Y
                                            replace settled
                                            do! absent presentation token "Loading"

                                            return
                                                Expect.equal
                                                    (tabRow ())
                                                    loadingY
                                                    "the response leaves each control in place"
                                        }
                                })

                    }
                testCaseTask "setup and settings share field text, cursor and undo without staging cursor movement"
                <| fun () ->
                    task {
                        let state =
                            initial PanelKind.Setup
                            |> ClientPanels.update
                                1L
                                (ClientPanel.withData (Some(ClientPanelData.Settings SettingsFixtures.defaults)))

                        do!
                            inspectSized 110 50 state (fun presentation token act _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "model:"
                                            do! focusEditor presentation token "setup:entry:model"
                                            presentation.Push "\u001b[H"

                                            let focused () =
                                                let state, _ = snapshot ()

                                                state.interaction.editors.TryFind(
                                                    EditorKey.Panel(
                                                        state.selected,
                                                        PanelField.Default SettingField.Model
                                                    )
                                                )

                                            let! awaited3 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () ->
                                                        focused () |> Option.exists (fun editor -> editor.Cursor = 0)),
                                                    2000
                                                )

                                            Expect.isTrue (awaited3) "cursor moved"
                                            let before, _ = snapshot ()

                                            Expect.isNone
                                                (ClientState.panelState before).settings.defaultsDraft
                                                "focus and cursor movement stage no write"

                                            presentation.Push "next-"
                                            do! shown presentation token "next-echo"
                                            let edited, _ = snapshot ()

                                            let field =
                                                (ClientState.panelEditor
                                                    (PanelField.Default SettingField.Model)
                                                    ""
                                                    edited)

                                            Expect.equal
                                                (ClientState.panelDefaultValues edited)
                                                (Map.ofList [ SettingField.Model, "next-echo" ])
                                                "only edited text is submitted"

                                            act ClientAction.OpenSettings

                                            act (
                                                ClientAction.UpdatePanel(
                                                    PanelOwner.Conversation("draft"),
                                                    PanelAction.SetSettingsScope SettingsScope.Defaults
                                                )
                                            )

                                            act (
                                                ClientAction.UpdatePanel(
                                                    PanelOwner.Conversation("draft"),
                                                    PanelAction.SelectDefaultField(
                                                        SettingField.Model,
                                                        "server",
                                                        "later"
                                                    )
                                                )
                                            )

                                            do! shown presentation token "next-echo"
                                            let selected, _ = snapshot ()

                                            let returned =
                                                (ClientState.panelEditor
                                                    (PanelField.Default SettingField.Model)
                                                    ""
                                                    selected)

                                            Expect.equal
                                                returned.Cursor
                                                field.Cursor
                                                "switching editors preserves cursor"

                                            Expect.equal
                                                (returned.Undo()).Text
                                                "echo"
                                                "undo retains the original edit history"

                                            return
                                                Expect.equal
                                                    (ClientState.panelState selected)
                                                        .settings.defaultsDraft.Value.version
                                                    SettingsFixtures.defaults.version
                                                    "switching does not rebase edits"
                                        }
                                })

                    }

                testCaseTask "model choices keep Session scope after editing defaults"
                <| fun () ->
                    task {
                        let state = initial PanelKind.Model

                        let state =
                            { state with
                                panelStates =
                                    Map.ofList
                                        [ "draft",
                                          { ConversationPanelState.empty with
                                              settings =
                                                  { SettingsPanelDraftState.empty with
                                                      scope = SettingsScope.Defaults } } ] }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Model:"
                                            do! focusEditor presentation token "model:entry:Model"
                                            presentation.Push "\u001b[Hnew-"
                                            do! shown presentation token "new-"

                                            do! click presentation token "model:button:Use in this Session"


                                            let submitted () =
                                                let _, effects = snapshot ()

                                                effects
                                                |> List.tryPick (function
                                                    | ClientEffect.Send(Request.Control(_,
                                                                                        ControlRequest.Bind(_, binding))) ->
                                                        binding.model
                                                    | _ -> None)

                                            let! awaited4 =
                                                Galatea.TestSupport.TestWait.Until(
                                                    (fun () -> submitted().IsSome),
                                                    2000
                                                )

                                            Expect.isTrue (awaited4) "Apply sends the visible edited model"

                                            return
                                                Expect.isTrue
                                                    (submitted().Value.StartsWith("new-", StringComparison.Ordinal))
                                                    "the prior defaults scope cannot hide the candidate"
                                        }
                                })

                    }

                testCaseTask "reader actions submit the byte offset belonging to the displayed file"
                <| fun () ->
                    task {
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

                            let model = ConversationPanelState.empty

                            let state =
                                state
                                |> ClientEditors.setPanelText "draft" (PanelField.ByteOffset "/report/a.txt") "2"
                                |> ClientEditors.setPanelText "draft" (PanelField.ByteOffset "/report/b.txt") "5"

                            let view =
                                { state.conversations["draft"] with
                                    reader = Some reader
                                    readerVisible = true }

                            let state =
                                { state with
                                    panelStates = Map.ofList [ "draft", model ]
                                    conversations = state.conversations.Add("draft", view) }

                            do!
                                inspectSized 110 50 state (fun presentation token _ _ snapshot ->
                                    task {
                                        return!
                                            task {
                                                do! shown presentation token "Go to byte"
                                                do! click presentation token "reader-actions:button:Go"

                                                let! submitted =
                                                    Galatea.TestSupport.TestWait.Until(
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


                                                return
                                                    Expect.isTrue
                                                        submitted
                                                        "navigation uses the displayed file and its independent draft offset"
                                            }
                                    })

                    }

                testCaseTask "settings and connection setup submit the reviewed draft version"
                <| fun () ->
                    task {
                        for panelName, buttonName in [ PanelKind.Settings, "Apply"; PanelKind.Setup, "Save defaults" ] do
                            let state = initial panelName

                            let settings =
                                { SettingsFixtures.defaults with
                                    version = "v2" }

                            let model =
                                { ConversationPanelState.empty with
                                    settings =
                                        { SettingsPanelDraftState.empty with
                                            scope = SettingsScope.Defaults } }


                            let state =
                                { state with
                                    panels =
                                        state.panels
                                        |> Map.change
                                            state.activePanel.Value
                                            (Option.map (ClientPanel.withData (Some(ClientPanelData.Settings settings))))
                                    panelStates = Map.ofList [ "draft", model ] }
                                |> ClientPanelUpdate.update
                                    (PanelOwner.Conversation "draft")
                                    (PanelAction.SelectDefaultField(SettingField.Model, "my-edit", "v1"))

                            do!
                                inspectSized 110 50 state (fun presentation token _ _ snapshot ->
                                    task {
                                        return!
                                            task {
                                                do! shown presentation token "Saved model: echo"
                                                do! shown presentation token buttonName

                                                do! click presentation token (panelName.key + ":button:" + buttonName)


                                                let! submitted =
                                                    Galatea.TestSupport.TestWait.Until(
                                                        (fun () ->
                                                            snapshot ()
                                                            |> snd
                                                            |> List.exists (function
                                                                | ClientEffect.Send(Request.Settings(_,
                                                                                                     SettingsRequest.SetDefaults _)) ->
                                                                    true
                                                                | _ -> false)),
                                                        TimeSpan.FromSeconds 2.
                                                    )

                                                Expect.isTrue submitted "the form submits through client state"

                                                let request =
                                                    snapshot ()
                                                    |> snd
                                                    |> List.pick (function
                                                        | ClientEffect.Send(Request.Settings(_, request)) ->
                                                            Some request
                                                        | _ -> None)

                                                Expect.equal
                                                    request
                                                    (SettingsRequest.SetDefaults(
                                                        "v1",
                                                        [ SettingEdit.Model(Some "my-edit") ]
                                                    ))
                                                    "both forms preserve the old version and submit only the draft"

                                                do!
                                                    shown
                                                        presentation
                                                        token
                                                        "Saving defaults. New edits remain in the draft."


                                                do!
                                                    presentation.WaitForNoBounds(
                                                        panelName.key + ":button:" + buttonName,
                                                        token
                                                    )


                                                return
                                                    Expect.isNone
                                                        (presentation.Bounds(panelName.key + ":button:" + buttonName))
                                                        "the form shows its pending save instead of another save button"
                                            }
                                    })

                    }
                testCaseTask "Tools Edit access opens current Session settings and Apply binds this Session"
                <| fun () ->
                    task {
                        let state = initial PanelKind.Tools

                        let state =
                            { state with
                                panelStates =
                                    Map.ofList
                                        [ "draft",
                                          { ConversationPanelState.empty with
                                              settings =
                                                  { SettingsPanelDraftState.empty with
                                                      scope = SettingsScope.Defaults } } ] }

                        do!
                            inspect state (fun presentation token act _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Edit access"
                                            do! click presentation token "tools:button:Edit access"

                                            do! shown presentation token "Current Session. Changes are refused"

                                            let opened, _ = snapshot ()

                                            Expect.equal
                                                (ClientState.panelState opened).settings.scope
                                                SettingsScope.Session
                                                "scope is reset"

                                            act (
                                                ClientAction.UpdatePanel(
                                                    PanelOwner.Conversation("draft"),
                                                    PanelAction.SelectSessionField(SettingField.Tools, "shell\nopen")
                                                )
                                            )

                                            do! shown presentation token "tools:"
                                            do! click presentation token "settings:button:Apply"

                                            let! submitted =
                                                Galatea.TestSupport.TestWait.Until(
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

                                            Expect.equal
                                                (ClientJson.text "session" binding)
                                                "root"
                                                "Apply targets the selected Session"

                                            return
                                                Expect.equal
                                                    (ClientJson.array "tools" binding |> List.map _.GetString())
                                                    [ "shell"; "open" ]
                                                    "Apply submits the access scope"
                                        }
                                })

                    }

                testCaseTask "Archived Session panels show unavailable details and request exact metadata"
                <| fun () ->
                    task {
                        for panelName, unavailableText, falseClaim in
                            [ PanelKind.Status, "Session details are unavailable", "Local conversation draft"
                              PanelKind.Goal, "Goal information is unavailable", "No goal is recorded"
                              PanelKind.Budget, "Budget information is unavailable", "local draft"
                              PanelKind.Tools, "Session tool binding is unavailable", "Local conversation draft" ] do
                            let archived =
                                { initial panelName with
                                    sessions = Map.empty }

                            do!
                                inspect archived (fun presentation token _ _ snapshot ->
                                    task {
                                        return!
                                            task {
                                                do! shown presentation token unavailableText
                                                do! absent presentation token falseClaim
                                                do! shown presentation token "Refresh Session details"

                                                do!
                                                    click
                                                        presentation
                                                        token
                                                        (panelName.key + ":button:Refresh Session details")


                                                let! requested =
                                                    Galatea.TestSupport.TestWait.Until(
                                                        (fun () ->
                                                            let _, effects = snapshot ()

                                                            effects
                                                            |> List.exists (function
                                                                | ClientEffect.Send(Request.Sessions(_, body)) ->
                                                                    body.session_id = Some "root"
                                                                | _ -> false)),
                                                        TimeSpan.FromSeconds 2.
                                                    )


                                                return
                                                    Expect.isTrue
                                                        requested
                                                        (panelName.key + " refreshes exact archived metadata")
                                            }
                                    })

                    }

                testCaseTask "Notice offers return to the retained newer editor after restore"
                <| fun () ->
                    task {
                        let recovered =
                            { target = "draft"
                              text = "failed message"
                              references = []
                              editor = TextEditor("failed message")
                              admission = AdmissionState.Refused }

                        let state = initial PanelKind.Notice

                        let state =
                            { state with
                                drafts =
                                    { state.drafts with
                                        retainedNewer =
                                            Map.ofList
                                                [ "request-1",
                                                  { recovered = recovered
                                                    editor = TextEditor("newer message")
                                                    references = [] } ] }
                                interaction =
                                    { state.interaction with
                                        editors =
                                            state.interaction.editors.Add((EditorKey.Message "draft"), recovered.editor) } }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Return to newer draft"
                                            do! click presentation token "recovered.return:request-1"
                                            do! absent presentation token "Return to newer draft"
                                            let returned, _ = snapshot ()

                                            return
                                                Expect.equal
                                                    returned.interaction.editors[(EditorKey.Message "draft")].Text
                                                    "newer message"
                                                    "return restores editor"
                                        }
                                })

                    }

                testCaseTask "Confirmed admission keeps copy but hides duplicate restore"
                <| fun () ->
                    task {
                        let recovered =
                            { target = "draft"
                              text = "already accepted"
                              references = []
                              editor = TextEditor("already accepted")
                              admission = AdmissionState.Accepted }

                        let state =
                            let initialNotice = initial PanelKind.Notice

                            { initialNotice with
                                drafts =
                                    { initialNotice.drafts with
                                        recovered = Map.ofList [ "request-1", recovered ] } }

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Copy recovered message"
                                            return! absent presentation token "Restore recovered message"
                                        }
                                })

                    }

                testCaseTask "Archived attention row opens a source view while Session details load"
                <| fun () ->
                    task {
                        let row =
                            HostJson.serializeToElement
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
                                            state =
                                                PanelState.Sessions(
                                                    Some
                                                        { entries = [ QueryResponseFixtures.entry row ]
                                                          cursor = None }
                                                ) }
                                    ) }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Open attention reason"

                                            do! click presentation token "sessions:button:Open attention reason"

                                            do! shown presentation token "Session details are loading"
                                            let opened, effects = snapshot ()

                                            Expect.equal
                                                opened.panel.Value.name
                                                PanelKind.Status
                                                "known attention leads to Status source"

                                            return
                                                Expect.isTrue
                                                    (effects
                                                     |> List.exists (function
                                                         | ClientEffect.Send(Request.Sessions(_, body)) ->
                                                             body.session_id = Some "root"
                                                         | _ -> false))
                                                    "the retained Session metadata is loaded"
                                        }
                                })

                    }


                testCaseTask "unknown outcomes remain inspectable without result replacement controls"
                <| fun () ->
                    task {
                        let state = initial PanelKind.Call

                        let model =
                            { ConversationPanelState.empty with
                                selectedCall = "approval-call" }

                        let state =
                            { state with
                                calls = Map.ofList [ "approval-call", call CallRunState.Blocked ]
                                panelStates = Map.ofList [ "draft", model ] }

                        do!
                            inspect state (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! absent presentation token "Resolution evidence"
                                            do! absent presentation token "Mark failed"

                                            replace
                                                { state with
                                                    calls =
                                                        Map.ofList
                                                            [ "approval-call", call (CallRunState.Other "completed") ] }

                                            return! absent presentation token "Mark failed"
                                        }
                                })

                    }

                testCaseTask "Call source remains actionable when only the Session blocker ID is cached"
                <| fun () ->
                    task {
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
                                panelStates =
                                    Map.ofList
                                        [ "draft",
                                          { ConversationPanelState.empty with
                                              selectedCall = "approval-call" } ] }

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "blocked (Session snapshot)"
                                            do! absent presentation token "Resolution evidence"
                                            return! absent presentation token "Mark failed"
                                        }
                                })

                    } ] ]
