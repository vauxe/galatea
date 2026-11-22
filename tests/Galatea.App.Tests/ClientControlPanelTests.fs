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
open Galatea.App.ClientPresentationFixture
open Galatea.App.TerminalInteractionTests

let private session id parent =
    { session = id
      selector = id
      title = Some "Report"
      preview = ""
      parent = parent
      state = SessionRunState.Idle
      stepping = false
      binding =
        { model = "fixture"
          reasoning_effort = None
          workdir = "/report"
          tools = [ "file.read" ]
          permission_mode = SessionPermissionMode.Default }
      question = None
      root = "root"
      head = None
      budget_limit = Some 1000L
      instance = "fixture"
      tokens_charged = 600L
      owner_host = None
      context =
        { estimated_tokens = Some 123L
          window_tokens = 4096L } }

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
        panel = Some(ClientPanel.create created.selected (PanelState.create panelName)) }

let private inspectSized columns lines state verify =
    task {
        let mutable current = state
        let mutable invalidate = ignore
        let effects = ConcurrentQueue<ClientEffect>()

        let act action =
            let next, emitted = ClientTransition.update (ClientEvent.Act action) current

            current <- next
            emitted |> List.iter effects.Enqueue
            invalidate ()

        let panels =
            { dispatch = act
              palette = TerminalTheme.createForBackground None }

        let presentation = TestPresentation(columns, lines)
        use cancellation = new CancellationTokenSource(TimeSpan.FromSeconds 10.)

        let app, running =
            startView
                presentation
                (fun () -> ClientPresentationFixture.renderPanels panels current columns lines)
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
              [ testCaseTask "child Budget names the shared owner and has no child mutation"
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
                                            do! shown presentation token "Budget owner"
                                            do! shown presentation token "root"
                                            do! shown presentation token "shared root budget"
                                            do! shown presentation token "Open root budget"
                                            return! absent presentation token "Apply new total"
                                        }
                                })

                    }

                testCaseTask "Tools shows the Session selection"
                <| fun () ->
                    task {
                        let entry: CapabilityEntry =
                            { name = "file.read"
                              description = "Read a file"
                              source = "built-in"
                              selected = true }

                        let state = initial PanelKind.Tools

                        let state =
                            ClientConversations.change
                                "draft"
                                (fun view ->
                                    { view with
                                        capabilities =
                                            Some
                                                { query = ""
                                                  entries = [ entry ]
                                                  cursor = None
                                                  sessionId = "root"
                                                  status = CapabilityStatus.Ready
                                                  notice = None } })
                                state

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Allowed tools"
                                            do! shown presentation token "file.read"

                                            do! shown presentation token "✓ selected"

                                            return! shown presentation token "Host Capabilities"
                                        }
                                })

                    }

                testCaseTask "a pending panel response does not move the controls below the title"
                <| fun () ->
                    task {
                        let settled = initial PanelKind.Settings

                        let pending =
                            ClientPanels.update
                                (fun panel ->
                                    { panel with
                                        request = Some "settings-get" })
                                settled

                        do!
                            inspect pending (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Loading"

                                            let tabRow () =
                                                presentation.Bounds "settings:button:tab:tools" |> Option.map _.Y

                                            let! loadingBounds =
                                                presentation.WaitForBounds("settings:button:tab:tools", token)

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
                testCaseTask "Settings preserves an edited global field and saves it with Enter"
                <| fun () ->
                    let settings = SettingsFixtures.defaults

                    let state =
                        initial PanelKind.Settings
                        |> ClientPanels.update (ClientPanel.acceptSettings settings)
                        |> ClientPanelUpdate.update
                            PanelOwner.Active
                            (PanelAction.EditSetting(PanelField.Default SettingField.Model, settings.saved.model))

                    inspectSized 110 50 state (fun presentation token act _ snapshot ->
                        task {
                            let key = "settings:entry:default:model"
                            let field = PanelField.Default SettingField.Model

                            let editor () =
                                ClientEditors.pageEditor (snapshot () |> fst).panel.Value field ""

                            do! focusEditor presentation token key
                            presentation.Push "\u001b[H"

                            let! atStart = Galatea.TestSupport.TestWait.Until((fun () -> (editor ()).Cursor = 0), 2000)

                            Expect.isTrue atStart "the cursor moved without changing text"

                            Expect.equal
                                (snapshot () |> fst).panel.Value.settingField
                                state.panel.Value.settingField
                                "cursor movement leaves the selected field's draft unchanged"

                            Expect.equal (editor ()).Text settings.saved.model "cursor movement leaves the saved text"
                            Expect.isEmpty (snapshot () |> snd) "cursor movement emits no save or other effect"

                            presentation.Push "next-"
                            do! shown presentation token "next-echo"
                            let edited = editor ()

                            act (ClientAction.OpenPanel PanelKind.Help)
                            do! presentation.WaitForNoBounds(key, token)
                            act ClientAction.ClosePanel
                            do! shown presentation token "next-echo"

                            let restored = editor ()
                            Expect.equal restored.Text edited.Text "returning restores the edited text"
                            Expect.equal restored.Cursor edited.Cursor "returning restores the insertion cursor"
                            Expect.equal (restored.Undo()).Text "echo" "returning preserves undo history"

                            do! presentation.TabToMetric(key, token)
                            presentation.Push "\r"
                            do! shown presentation token "Saving default setting"

                            let sent =
                                snapshot ()
                                |> snd
                                |> List.choose (function
                                    | ClientEffect.Send(Request.Settings(_, SettingsRequest.SetDefaults(version, edits))) ->
                                        Some(version, edits)
                                    | _ -> None)

                            Expect.equal
                                sent
                                [ settings.version, [ SettingEdit.Model(Some "next-echo") ] ]
                                "Enter saves only the edited field with its displayed version"
                        })

                testCaseTask "model choices keep Session scope after editing defaults"
                <| fun () ->
                    task {
                        let settings = initial PanelKind.Settings

                        let state =
                            settings
                            |> ClientPanels.showConversation
                            |> ClientEditors.set (EditorKey.Message "draft") (TextEditor "/model")
                            |> ClientTransition.update (ClientEvent.Act ClientAction.ComposerEnter)
                            |> fst

                        Expect.equal (state.panel |> Option.map _.name) (Some PanelKind.Settings) "/model opens Config"

                        Expect.equal
                            (ClientState.listSelections state).[{ panel = PanelKind.Settings
                                                                  slot = PanelListSlot.SettingsFields }]
                            "session:model"
                            "/model selects the Session model row"

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Session · Model"
                                            do! presentation.TabToMetric("settings:list:settings-fields", token)
                                            presentation.Push "\r"
                                            do! focusEditor presentation token "settings:entry:session:model"
                                            presentation.Push "\u001b[Hnew-"
                                            do! shown presentation token "new-"
                                            presentation.Push "\r"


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

                testCaseTask "Tools panel edits Allowed tools directly in place without leaving Tools"
                <| fun () ->
                    task {
                        let state = initial PanelKind.Tools

                        do!
                            inspect state (fun presentation token act _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "╭─ Allowed tools ─"

                                            act (
                                                ClientAction.UpdatePanel(
                                                    PanelOwner.Conversation("draft"),
                                                    PanelAction.SetFieldText(
                                                        PanelField.Session SettingField.Tools,
                                                        "shell, open"
                                                    )
                                                )
                                            )

                                            do! presentation.TabToMetric("tools:entry:session:tools", token)
                                            presentation.Push("\r")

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

                                            Expect.isTrue
                                                submitted
                                                "Enter in Allowed tools dispatches a binding request"

                                            let afterState, emitted = snapshot ()

                                            Expect.equal
                                                (afterState.panel |> Option.map _.name)
                                                (Some PanelKind.Tools)
                                                "editing Allowed tools stays inside Tools without jumping to Config"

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
                                                "Allowed tools targets the selected Session"

                                            return
                                                Expect.equal
                                                    (ClientJson.array "tools" binding |> List.map _.GetString())
                                                    [ "shell"; "open" ]
                                                    "Allowed tools submits the parsed tool list"
                                        }
                                })

                    }

                testCaseTask "Alerts can copy refused text without replacing a newer draft"
                <| fun () ->
                    let state = initial PanelKind.Notice

                    let draft =
                        { target = "draft"
                          editor = TextEditor("refused message")
                          admission = AdmissionState.Refused }

                    let state =
                        { state with
                            drafts = Map.ofList [ "request", PromptDraft.Recovered draft ] }
                        |> ClientEditors.set (EditorKey.Message "draft") (TextEditor "newer message")

                    inspect state (fun presentation token _ _ snapshot ->
                        task {
                            do! shown presentation token "refused message"
                            do! click presentation token "notice:button:copy-recovered:request"

                            let! copied =
                                Galatea.TestSupport.TestWait.Until(
                                    (fun () ->
                                        snapshot ()
                                        |> snd
                                        |> List.contains (ClientEffect.Copy(draft.target, draft.editor.Text))),
                                    2000
                                )

                            Expect.isTrue copied "copy uses the full refused text"
                            let kept, _ = snapshot ()

                            Expect.equal
                                (ClientState.composerEditor kept).Text
                                "newer message"
                                "the composer stays intact"
                        })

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
                                   state = "closed"
                                   priority = 0
                                   activity = "Needs resolution: check"
                                   last_activity = 1
                                   binding = {| workdir = "/report" |} |}

                        let state = initial PanelKind.Sessions

                        let state =
                            { state with
                                sessions = Map.empty
                                panel =
                                    Some
                                        { state.panel.Value with
                                            state =
                                                PanelState.Sessions
                                                    { SessionBrowserState.Empty with
                                                        focusedSessionId = Some "root"
                                                        page =
                                                            Some
                                                                { entries = [ QueryResponseFixtures.entry row ]
                                                                  cursor = None } } } }

                        do!
                            inspect state (fun presentation token _ _ snapshot ->
                                task {
                                    return!
                                        task {
                                            do! shown presentation token "Open attention reason"

                                            do! click presentation token "sessions:button:open-attention-reason"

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


                testCaseTask "child budget is shared across the Budget panel, Status, and horizon"
                <| fun () ->
                    task {
                        let root = session "root" None

                        let child =
                            { session "child" (Some root.session) with
                                budget_limit = None
                                tokens_charged = 100L }

                        let state =
                            let opened = initial PanelKind.Budget

                            { opened with
                                sessions = opened.sessions.Add(child.session, child) }
                            |> ClientConversations.change "draft" (fun view ->
                                { view with
                                    session = Some child.session })

                        let horizon =
                            ClientChrome.horizonSpans (TerminalTheme.createForBackground None) 100 0 false state
                            |> List.map _.Text
                            |> String.concat ""

                        Expect.stringContains horizon "600/1.0k tok" "the horizon shows the inherited limit"

                        do!
                            inspect state (fun presentation token _ replace _ ->
                                task {
                                    do! shown presentation token "1000"
                                    do! shown presentation token "400"
                                    do! absent presentation token "No configured budget"

                                    let status =
                                        ClientTransition.update
                                            (ClientEvent.Act(ClientAction.SwitchPanel PanelKind.Status))
                                            state
                                        |> fst

                                    replace status
                                    do! shown presentation token "Child charged tokens"
                                    do! shown presentation token "Root charged tokens"
                                    let copied = StatusPanel.copyText status

                                    Expect.stringContains
                                        copied
                                        "Child charged tokens: 100"
                                        "child spend has its own scope"

                                    Expect.stringContains
                                        copied
                                        "Root charged tokens: 600 / 1000 (400 left)"
                                        "the shared arithmetic uses the root"
                                })
                    }

                testCaseTask "rewind counts newer prompts from the selected prompt"
                <| fun () ->
                    task {
                        let state =
                            initial PanelKind.Rewind
                            |> ClientConversations.change "draft" (fun view ->
                                (view, [ 1L .. 3L ])
                                ||> List.fold (fun view index ->
                                    let id = string<int64> index

                                    ConversationItems.put
                                        { ClientConversations.item
                                              ("input:" + id)
                                              ItemKind.User
                                              "You"
                                              ("Prompt " + id)
                                              (ClientItemSource.Record index)
                                              ItemState.Included with
                                            record = Some(RecordId.create id)
                                            metadata =
                                                Some
                                                    { ItemMetadata.empty with
                                                        starts_turn = Some true } }
                                        view))

                        do!
                            inspect state (fun presentation token _ _ _ ->
                                task {
                                    do! shown presentation token "0 subsequent turn(s)"
                                    do! presentation.TabToMetric("rewind:list", token)
                                    presentation.Push "\u001b[B"
                                    do! shown presentation token "1 subsequent turn(s)"
                                    presentation.Push "\u001b[B"
                                    do! shown presentation token "2 subsequent turn(s)"
                                })
                    }

                testCaseTask "unknown outcomes remain inspectable without result replacement controls"
                <| fun () ->
                    task {
                        let setup = initial PanelKind.Status

                        let state =
                            { setup with
                                sessions =
                                    setup.sessions
                                    |> Map.change
                                        "root"
                                        (Option.map (fun session ->
                                            { session with
                                                state = SessionRunState.Waiting }))
                                records =
                                    Map.ofList
                                        [ "root",
                                          SessionRecords.addTasks
                                              [ HistoryResponseFixtures.task
                                                    "root"
                                                    "approval-call"
                                                    "approval-call"
                                                    "check"
                                                    TaskRunState.Waiting ]
                                              SessionRecords.empty ] }
                            |> ClientTransition.update (ClientEvent.Act(ClientAction.OpenCall "task/approval-call"))
                            |> fst

                        do!
                            inspect state (fun presentation token _ replace _ ->
                                task {
                                    return!
                                        task {
                                            do! absent presentation token "Resolution evidence"
                                            do! absent presentation token "Mark failed"

                                            replace
                                                { state with
                                                    records =
                                                        Map.ofList
                                                            [ "root",
                                                              SessionRecords.addTasks
                                                                  [ HistoryResponseFixtures.task
                                                                        "root"
                                                                        "approval-call"
                                                                        "approval-call"
                                                                        "check"
                                                                        (TaskRunState.Done(
                                                                            HistoryResponseFixtures.outcome
                                                                                OutcomeKind.Returned
                                                                                "done"
                                                                        )) ]
                                                                  SessionRecords.empty ] }

                                            return! absent presentation token "Mark failed"
                                        }
                                })

                    } ] ]
