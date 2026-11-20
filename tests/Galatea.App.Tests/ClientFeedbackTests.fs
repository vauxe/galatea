module Galatea.App.ClientFeedbackTests

open System.Text.Json
open Expecto
open Galatea.App.TestPaths
open Galatea.Protocol
open Galatea.Tui

let private act action state =
    (ClientTransition.update 120 40) (ClientEvent.Act action) state |> fst

let private event notification state =
    (ClientTransition.update 120 40) (ClientEvent.Received notification) state
    |> fst

let private query text state =
    let action =
        WorkspaceResponseFixtures.query WorkspaceOperation.Search [ "query", JsonFixture.value text ] state

    let state, effects = (ClientTransition.update 120 40) (ClientEvent.Act action) state

    let id =
        effects
        |> List.pick (function
            | ClientEffect.Send request -> Some(Request.id request)
            | _ -> None)

    state, id

let private capture id state =
    let request =
        WorkspaceResponseFixtures.request
            id
            WorkspaceOperation.Capture
            [ "path", JsonFixture.value "file"
              "workdir", JsonFixture.value (absolutePath "/project") ]

    act (ClientAction.SendRequest request) state

let private captured id token state =
    let payload =
        match state.pending[id].request with
        | Request.Workspace(_, { action = WorkspaceAction.CaptureText(text, source) }) ->
            WorkspaceResponseFixtures.captureText
                token
                text
                (CaptureSource.toJson source |> JsonSerializer.SerializeToElement)
        | Request.Workspace(_, { action = WorkspaceAction.CaptureFile(path, _, _, _) }) ->
            let path = System.IO.Path.GetFullPath(path, (absolutePath "/project"))
            WorkspaceResponseFixtures.captureFile token path "content"
        | _ -> failtest "Expected capture request."

    event (WorkspaceResponseFixtures.notification WorkspaceOperation.Capture (id) (payload)) state

let tests =
    testList
        "client feedback"
        [ testList
              "unit"
              [ testCase "typed feedback operations remain independent across conversation names"
                <| fun () ->
                    let first =
                        ClientState.create "/project" "a:b"
                        |> act (ClientAction.ValidationFailed(ClientOperation.Notice, "first"))

                    let second =
                        { first with
                            selected = "a"
                            conversations = first.conversations.Add("a", first.conversations["a:b"]) }

                    let second =
                        second |> act (ClientAction.ValidationFailed(ClientOperation.Notice, "second"))

                    Expect.equal
                        second.feedback.conditions.Count
                        2
                        "independent owners cannot collide through string concatenation"

                    let resolved =
                        ClientFeedback.resolve (FeedbackOwner.Local("a", ClientOperation.Notice)) second.feedback

                    Expect.equal resolved.conditions.Count 1 "resolving one leaves the other failure"

                    Expect.equal
                        resolved.conditions[FeedbackOwner.Local("a:b", ClientOperation.Notice)].text
                        "first"
                        "the original failure survives"

                testCase "session diagnostics retain independent owners across wire delivery"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "B"
                    let view = ClientState.conversation initial

                    let ready =
                        { initial with
                            conversations =
                                initial.conversations
                                    .Add("draft-a", { view with session = Some "a" })
                                    .Add("B", { view with session = Some "b" }) }

                    let ready =
                        { ready with
                            activePanel = Some 1L
                            viewSequence = 1L
                            interaction =
                                { ready.interaction with
                                    navigation =
                                        [ { owner = ready.selected
                                            pageId = 0L
                                            focus =
                                              { key = None
                                                region = FocusRegion.Panel } } ] }
                            panels =
                                Map.ofList
                                    [ 0L, ClientPanel.create ready.selected PanelKind.Settings None
                                      1L,
                                      { saveOnClose = true
                                        view = PanelViewState.Empty
                                        viewIdentity = 0L
                                        owner = ready.selected
                                        state = PanelState.create PanelKind.Status |> PanelState.withData (None)
                                        request = None
                                        notice = Some "existing panel note" } ] }

                    let receive session text state =
                        let wire =
                            Protocol.encode (
                                Notification.Problem
                                    { id = None
                                      session = session
                                      text = text }
                            )

                        match ClientProtocol.decode ClientLimits.maxObjectUtf8Bytes wire with
                        | Ok notification -> event notification state
                        | Error detail -> failtest detail

                    let warned =
                        ready
                        |> receive (Some "a") "A cannot prepare its context"
                        |> receive (Some "b") "B exhausted its continuation allowance"
                        |> receive None "A backend-wide failure"

                    Expect.equal warned.panel ready.panel "uncorrelated failures do not alter the current panel"
                    Expect.equal warned.panels[0L] ready.panels[0L] "uncorrelated failures do not alter idle panels"
                    Expect.equal warned.selected "B" "diagnostics do not navigate"
                    Expect.equal warned.feedback.conditions.Count 3 "independent failures do not overwrite each other"

                    Expect.equal
                        warned.feedback.conditions[FeedbackOwner.Server(Some "a")].target
                        (Some "draft-a")
                        "Session identity resolves its local view"

                    Expect.equal
                        warned.feedback.conditions[FeedbackOwner.Server(Some "b")].target
                        (Some "B")
                        "the second Session retains its own failure"

                    Expect.isNone
                        warned.feedback.conditions[FeedbackOwner.Server None].target
                        "global failures remain global"

                    Expect.equal
                        warned.feedback.conditions[FeedbackOwner.Server(Some "a")].text
                        "A cannot prepare its context"
                        "later failures preserve the first diagnostic"

                testCase "clipboard completion retains its owner and retry clears only its failure"
                <| fun () ->
                    let update change state =
                        (ClientTransition.update 120 40) change state |> fst

                    let initial = ClientState.create (absolutePath "/project") "A"
                    let started = initial |> update (ClientEvent.ClipboardStarted("one", "A", None))

                    let switched =
                        { started with
                            selected = "B"
                            conversations = started.conversations.Add("B", started.conversations["A"])
                            feedback =
                                ClientFeedback.report
                                    (FeedbackOwner.Local("test", ClientOperation.Notice))
                                    "other"
                                    (Some "B")
                                    "keep this"
                                    started.feedback }

                    let failed =
                        switched
                        |> update (ClientEvent.ClipboardFinished("one", "A", Error "clipboard failed"))

                    Expect.equal failed.selected "B" "completion does not navigate"

                    Expect.equal
                        failed.feedback.conditions[FeedbackOwner.Local("A", ClientOperation.Copy)].target
                        (Some "A")
                        "failure belongs to initiating view"

                    let retry = failed |> update (ClientEvent.ClipboardStarted("two", "A", None))

                    let stale =
                        retry |> update (ClientEvent.ClipboardFinished("one", "A", Error "stale"))

                    Expect.equal
                        stale.interaction.clipboardPending
                        retry.interaction.clipboardPending
                        "stale completion cannot retire retry"

                    Expect.isFalse
                        (stale.feedback.conditions.ContainsKey(FeedbackOwner.Local("A", ClientOperation.Copy)))
                        "retry clears prior copy failure"

                    let succeeded = stale |> update (ClientEvent.ClipboardFinished("two", "A", Ok()))
                    Expect.isNone succeeded.interaction.clipboardPending "matching completion retires operation"

                    Expect.isFalse
                        (succeeded.feedback.conditions.ContainsKey(FeedbackOwner.Local("A", ClientOperation.Copy)))
                        "successful retry has no stale failure"

                    Expect.isTrue
                        (succeeded.feedback.conditions.ContainsKey(FeedbackOwner.Local("test", ClientOperation.Notice)))
                        "unrelated feedback survives"

                testCase "local validation retry preserves unrelated failures"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let failed =
                        initial
                        |> act (ClientAction.ValidationFailed(ClientOperation.Binding, "Choose a model"))
                        |> act (ClientAction.ValidationFailed(ClientOperation.Budget, "Enter a number"))

                    let retried = failed |> act (ClientAction.SetBinding(None, Some "fixture", None))

                    Expect.isFalse
                        (retried.feedback.conditions.ContainsKey(FeedbackOwner.Local("main", ClientOperation.Binding)))
                        "matching action retires its validation"

                    Expect.isTrue
                        (retried.feedback.conditions.ContainsKey(FeedbackOwner.Local("main", ClientOperation.Budget)))
                        "another action retains its failure"

                testCase "goal controls share edit feedback without clearing unrelated failures"
                <| fun () ->
                    let failed =
                        ClientState.create (absolutePath "/project") "main"
                        |> act (ClientAction.ValidationFailed(ClientOperation.Goal, "Review the objective"))
                        |> act (ClientAction.ValidationFailed(ClientOperation.Budget, "Enter a number"))

                    let pending =
                        failed
                        |> act (
                            ClientAction.SendControl(
                                ControlRequest.Goal
                                    { session = "s"
                                      expected_revision = 0L
                                      definition = None }
                            )
                        )

                    Expect.isFalse
                        (pending.feedback.conditions.ContainsKey(FeedbackOwner.Local("main", ClientOperation.Goal)))
                        "clearing the Goal retires the same Goal validation"

                    Expect.isTrue
                        (pending.feedback.conditions.ContainsKey(FeedbackOwner.Local("main", ClientOperation.Budget)))
                        "an unrelated budget validation remains"

                    let id = pending.pending |> Map.keys |> Seq.exactlyOne

                    let rejected =
                        pending
                        |> event (
                            Notification.Problem
                                { id = Some id
                                  session = None
                                  text = "Goal changed" }
                        )

                    Expect.isTrue
                        (rejected.feedback.conditions.ContainsKey(
                            FeedbackOwner.Request("main", ClientOperation.Goal, RequestSource.Operation)
                        ))
                        "Goal rejection retains its semantic owner"

                testCase "history and workspace searches cannot supersede each other"
                <| fun () ->
                    let history =
                        ClientState.create (absolutePath "/project") "main"
                        |> act (
                            ClientAction.QueryHistory(
                                { session = "s"
                                  view =
                                    HistoryReadView.Conversation
                                        { ConversationQuery.empty with
                                            query = Some "history" } }
                            )
                        )

                    let historyId = history.pending |> Map.keys |> Seq.exactlyOne
                    let pending, workspaceId = query "file" history
                    Expect.isTrue pending.pending[historyId].current "workspace search cannot supersede history search"
                    Expect.isTrue pending.pending[workspaceId].current "workspace search is independently current"

                    let failed =
                        pending
                        |> event (
                            Notification.Problem
                                { id = Some historyId
                                  session = None
                                  text = "history failed" }
                        )
                        |> event (
                            Notification.Problem
                                { id = Some workspaceId
                                  session = None
                                  text = "workspace failed" }
                        )

                    Expect.equal failed.feedback.conditions.Count 2 "both failures retain distinct semantic owners"
                    let retried, retryId = query "another file" failed

                    let failedAgain =
                        retried
                        |> event (
                            Notification.Problem
                                { id = Some retryId
                                  session = None
                                  text = "workspace failed again" }
                        )

                    Expect.equal failedAgain.feedback.conditions.Count 2 "a retry replaces only its own failure"

                    Expect.isTrue
                        (failedAgain.feedback.conditions
                         |> Map.exists (fun _ condition -> condition.text = "history failed"))
                        "workspace retry preserves history feedback"

                testCase "parallel directory requests retain independent failures"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let request id path state =
                        let request =
                            WorkspaceResponseFixtures.request
                                id
                                WorkspaceOperation.List
                                [ "path", JsonFixture.value path
                                  "workdir", JsonFixture.value (absolutePath "/project") ]

                        act (ClientAction.SendRequest request) state

                    let pending = initial |> request "first" "a" |> request "second" "b"

                    let failed =
                        pending
                        |> event (
                            Notification.Problem
                                { id = Some "first"
                                  session = None
                                  text = "directory a failed" }
                        )

                    Expect.isTrue
                        (failed.feedback.conditions
                         |> Map.exists (fun _ condition -> condition.text = "directory a failed"))
                        "another directory cannot supersede this failure"

                testCase "history budget condition updates while hidden and clears on recovery"
                <| fun () ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let warned = event (Notification.HistoryLimit(Some 120L)) initial
                    Expect.stringContains warned.notice.Value "120 bytes" "budget condition is visible"
                    let hidden = act ClientAction.DismissNotice warned
                    let updated = event (Notification.HistoryLimit(Some 240L)) hidden
                    Expect.isNone updated.notice "updates preserve explicit dismissal"
                    Expect.stringContains (ClientState.noticeDetails updated) "240 bytes" "Warnings shows current size"
                    Expect.equal updated.feedback.conditions.Count 1 "one condition survives repeated reports"
                    let recovered = event (Notification.HistoryLimit None) updated
                    Expect.isEmpty recovered.feedback.conditions "recovery removes condition from Warnings"
                    let recurring = event (Notification.HistoryLimit(Some 360L)) recovered
                    Expect.stringContains recurring.notice.Value "360 bytes" "a later incident is announced"

                testCase "reconnect snapshot clears resolved history budget without hiding other failures"
                <| fun () ->
                    let warned =
                        ClientState.create (absolutePath "/project") "main"
                        |> event (Notification.HistoryLimit(Some 120L))

                    let disconnected =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "offline") warned
                        |> fst

                    let reconnected =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected disconnected |> fst

                    let failed =
                        event
                            (Notification.Problem
                                { id = None
                                  session = None
                                  text = "Independent failure" })
                            reconnected

                    let synced = event (Notification.HistoryLimit None) failed

                    Expect.isFalse
                        (synced.feedback.conditions.ContainsKey FeedbackOwner.HistoryLimit)
                        "snapshot resolves missed recovery"

                    Expect.stringContains
                        (ClientState.noticeDetails synced)
                        "Independent failure"
                        "other conditions remain"

                testCase "capture validation failure retains its target through progress and resolves on retry"
                <| fun _ ->
                    let requested =
                        ClientState.create (absolutePath "/project") "main" |> capture "capture-first"

                    let elsewhere = requested |> act (ClientAction.NewSession "other")
                    let failed = elsewhere |> captured "capture-first" ""
                    let condition = failed.feedback.conditions |> Map.toList |> List.exactlyOne |> snd
                    Expect.equal condition.target (Some "main") "failure belongs to the requesting Session"

                    Expect.stringContains
                        condition.text
                        "$.items.token must not be empty."
                        "validation failure remains inspectable"

                    let progressed = failed |> act (ClientAction.Progress "Loading another view")
                    Expect.equal progressed.notice failed.notice "routine progress cannot erase validation failure"

                    let retried =
                        progressed |> act (ClientAction.SelectSession "main") |> capture "capture-retry"

                    let resolved = retried |> captured "capture-retry" "retained-token"
                    Expect.isEmpty resolved.feedback.conditions "successful retry resolves the owning condition"
                    Expect.hasLength resolved.conversations["main"].references 1 "retry adds the captured reference"

                testCase "obsolete invalid capture response cannot replace a newer validation failure"
                <| fun _ ->
                    let requested =
                        ClientState.create (absolutePath "/project") "main"
                        |> capture "old"
                        |> capture "current"

                    let failed = requested |> captured "current" ""
                    let late = failed |> captured "old" ""

                    Expect.equal
                        late.feedback.conditions
                        failed.feedback.conditions
                        "late response preserves current failure"

                    Expect.equal
                        late.feedback.sequence
                        failed.feedback.sequence
                        "late response creates no new condition"

                testCase "independent captures retain both failures and retry resolves only its source"
                <| fun _ ->
                    let captureFile id path state =
                        let request =
                            WorkspaceResponseFixtures.request
                                id
                                WorkspaceOperation.Capture
                                [ "workdir", JsonFixture.value (absolutePath "/project")
                                  "path", JsonFixture.value path
                                  "expected_version", JsonFixture.value (WorkspaceResponseFixtures.digest "content") ]

                        act (ClientAction.SendRequest request) state

                    let requested =
                        ClientState.create (absolutePath "/project") "main"
                        |> captureFile "a" "a.txt"
                        |> captureFile "b" "b.txt"

                    let failed =
                        requested
                        |> event (
                            Notification.Problem
                                { id = Some "a"
                                  session = None
                                  text = "A failed" }
                        )
                        |> captured "b" ""

                    Expect.equal failed.feedback.conditions.Count 2 "each source keeps its own failure"

                    let retried =
                        failed |> captureFile "a-retry" "a.txt" |> captured "a-retry" "token-a"

                    Expect.equal retried.feedback.conditions.Count 1 "retry resolves only A"
                    Expect.stringContains retried.notice.Value "$.items.token must not be empty." "B remains unresolved"

                    let captureText id version reversed state =
                        let fields =
                            [ "kind", JsonFixture.value "text"
                              "id", JsonFixture.value "c.txt"
                              "version", JsonFixture.value version ]

                        let source = JsonFixture.objectValue (if reversed then List.rev fields else fields)

                        let request =
                            WorkspaceResponseFixtures.request
                                id
                                WorkspaceOperation.Capture
                                [ "text", JsonFixture.value version
                                  "source", source
                                  "workdir", JsonFixture.value (absolutePath "/project") ]

                        act (ClientAction.SendRequest request) state

                    let textFailed = retried |> captureText "c" "v1" false |> captured "c" ""
                    Expect.equal textFailed.feedback.conditions.Count 2 "text source has independent feedback"

                    let textRetried =
                        textFailed |> captureText "c-retry" "v2" true |> captured "c-retry" "token-c"

                    Expect.equal
                        textRetried.feedback.conditions.Count
                        1
                        "changed text and source version retain retry ownership"

                    Expect.stringContains
                        textRetried.notice.Value
                        "$.items.token must not be empty."
                        "B remains after C retry"

                testCase "successful rename clears its validation without clearing unrelated feedback"
                <| fun _ ->
                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> act (ClientAction.Notice "unrelated issue")

                    let invalid = initial |> act (ClientAction.RenameSession "title")
                    Expect.stringContains invalid.notice.Value "Send a message" "draft cannot be renamed"

                    let created =
                        invalid
                        |> act (ClientAction.SendMessage("first", "hello"))
                        |> event (Notification.Accepted("first", "session-real", "input-real", 1L))

                    Expect.isFalse
                        ((ClientState.noticeDetails created).Contains "Send a message")
                        "Session admission satisfies the prerequisite"

                    let emptyTitle = created |> act (ClientAction.RenameSession "")
                    Expect.stringContains emptyTitle.notice.Value "Enter a Session title" "empty title is rejected"

                    let requested, effects =
                        (ClientTransition.update 120 40)
                            (ClientEvent.Act(ClientAction.RenameSession "Title"))
                            emptyTitle

                    let id =
                        effects
                        |> List.pick (function
                            | ClientEffect.Send(Request.Rename(id, _)) -> Some id
                            | _ -> None)

                    let renamed = requested |> event (Notification.Renamed(id, "session-real"))

                    Expect.isFalse
                        ((ClientState.noticeDetails renamed).Contains "Enter a Session title")
                        "valid retry removes its validation"

                    Expect.equal renamed.notice (Some "unrelated issue") "unrelated condition remains"

                testCase "copy completion cannot erase disconnect and dismissed details stay inspectable"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let offline =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "wire lost") initial
                        |> fst

                    let copied = act (ClientAction.Progress "Copied.") offline
                    Expect.equal copied.notice offline.notice "unresolved failure wins over success"
                    Expect.stringContains (ClientState.noticeDetails copied) "wire lost" "failure remains reachable"
                    let dismissed = act ClientAction.DismissNotice copied
                    Expect.isNone dismissed.notice "dismissal hides announcement"
                    Expect.stringContains (ClientState.noticeDetails dismissed) "wire lost" "dismissal retains source"

                    let reconnected =
                        (ClientTransition.update 120 40) ClientEvent.Reconnected dismissed |> fst

                    Expect.isFalse
                        (reconnected.feedback.conditions.ContainsKey FeedbackOwner.Connection)
                        "reconnect resolves condition"

                testCase "obsolete query failures and successes cannot replace a newer failure"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"
                    let first, firstId = query "alpha" initial
                    let second, secondId = query "beta" first

                    let failed =
                        event
                            (Notification.Problem
                                { id = Some secondId
                                  session = None
                                  text = "beta refused" })
                            second

                    let late =
                        event
                            (Notification.Problem
                                { id = Some firstId
                                  session = None
                                  text = "alpha refused" })
                            failed

                    Expect.equal late.notice (Some "beta refused") "old failure cannot replace newer failure"
                    let third, thirdId = query "gamma" late

                    let stillFailed =
                        event (WorkspaceResponseFixtures.forRequest (firstId) None (JsonFixture.objectValue [])) third

                    Expect.equal stillFailed.notice (Some "beta refused") "old success cannot resolve newer condition"

                    let resolved =
                        event
                            (WorkspaceResponseFixtures.forRequest
                                (thirdId)
                                None
                                (HostJson.serializeToElement
                                    {| hits = [||]
                                       continuation = (None: string option)
                                       complete = true
                                       skipped_excluded = 0
                                       skipped_links = 0
                                       skipped_binary = 0
                                       skipped_oversized = 0 |}))
                            stillFailed

                    Expect.isEmpty resolved.feedback.conditions "successful current retry resolves owned condition"

                    Expect.isFalse
                        (resolved.pending |> Map.exists (fun _ request -> request.current))
                        "completed operations do not accumulate"

                testCase "feedback prioritizes selected Session while retaining other conditions"
                <| fun _ ->
                    let first =
                        ClientState.create (absolutePath "/project") "first"
                        |> act (ClientAction.Notice "first blocked")

                    let second =
                        first
                        |> act (ClientAction.NewSession "second")
                        |> act (ClientAction.Notice "second blocked")

                    Expect.equal second.notice (Some "second blocked") "selected Session takes priority"
                    let returned = second |> act (ClientAction.SelectSession "first")
                    Expect.equal returned.notice (Some "first blocked") "changing context restores owned failure"

                    Expect.stringContains
                        (ClientState.noticeDetails returned)
                        "second blocked"
                        "other errors remain reachable"

                    let dismissed = returned |> act ClientAction.DismissNotice
                    Expect.equal dismissed.notice (Some "second blocked") "next unresolved condition is announced"

                testCase "current action failure precedes old selected-Session feedback"
                <| fun _ ->
                    let initial =
                        ClientState.create (absolutePath "/project") "main"
                        |> act (ClientAction.Notice "old local issue")

                    let requested, id = query "alpha" initial

                    let failed =
                        event
                            (Notification.Problem
                                { id = Some id
                                  session = None
                                  text = "current query refused" })
                            requested

                    Expect.equal failed.notice (Some "current query refused") "blocking current action has priority"

                    Expect.stringContains
                        (ClientState.noticeDetails failed)
                        "old local issue"
                        "other condition remains inspectable"

                testCase "disconnect retires tracking for queries removed from pending state"
                <| fun _ ->
                    let requested, _ =
                        query "alpha" (ClientState.create (absolutePath "/project") "main")

                    Expect.isTrue
                        (requested.pending |> Map.exists (fun _ request -> request.current))
                        "active query is tracked"

                    let offline =
                        (ClientTransition.update 120 40) (ClientEvent.Disconnected "wire lost") requested
                        |> fst

                    Expect.isEmpty offline.pending "query no longer awaits a reply"

                testCase "repeated condition does not reannounce until a new operation"
                <| fun _ ->
                    let first =
                        ClientFeedback.empty
                        |> ClientFeedback.report
                            (FeedbackOwner.Local("test", ClientOperation.Notice))
                            "op1"
                            (Some "main")
                            "blocked"

                    let first = ClientFeedback.select "main" first
                    let dismissed = ClientFeedback.dismiss first

                    let repeat =
                        ClientFeedback.report
                            (FeedbackOwner.Local("test", ClientOperation.Notice))
                            "op1"
                            (Some "main")
                            "still blocked"
                            dismissed

                    let selected = ClientFeedback.select "main" repeat
                    Expect.isNone selected.notice "same condition remains dismissed"

                    let next =
                        ClientFeedback.report
                            (FeedbackOwner.Local("test", ClientOperation.Notice))
                            "op2"
                            (Some "main")
                            "blocked again"
                            repeat

                    let selected = ClientFeedback.select "main" next
                    Expect.equal selected.notice (Some "blocked again") "new operation may announce a failure"

                testCase "preference results correlate to latest save without rolling back local preferences"
                <| fun _ ->
                    let initial = ClientState.create (absolutePath "/project") "main"

                    let avatarPrefs fps =
                        { avatar =
                            Some
                                { Galatea.Avatar.AvatarOptions.Model = "/model.pmx"
                                  Toons = None
                                  Materials = None
                                  Motion = None
                                  Font = None
                                  Graphics = Galatea.Avatar.AvatarGraphics.Off
                                  Glyphs = Galatea.Avatar.AvatarGlyphMode.Full
                                  Layout = Galatea.Avatar.AvatarStageMode.Split
                                  Gpu = None
                                  Lighting = Galatea.Avatar.AvatarLighting.Studio
                                  RenderFps = fps
                                  OutputFps = fps } }

                    let firstPrefs = avatarPrefs 30.
                    let secondPrefs = avatarPrefs 60.

                    let first = initial |> act (ClientAction.ChangePreferences(firstPrefs, true))
                    let firstId = first.interaction.preferencesPending.Value
                    let second = first |> act (ClientAction.ChangePreferences(secondPrefs, true))
                    let secondId = second.interaction.preferencesPending.Value

                    let late =
                        (ClientTransition.update 120 40)
                            (ClientEvent.PreferencesSaved(firstId, Error "old error"))
                            second
                        |> fst

                    Expect.equal
                        late.interaction.preferencesPending
                        (Some secondId)
                        "old result cannot end current pending save"

                    Expect.isEmpty late.feedback.conditions "obsolete save failure is not announced"

                    let failed =
                        (ClientTransition.update 120 40)
                            (ClientEvent.PreferencesSaved(secondId, Error "disk full"))
                            late
                        |> fst

                    Expect.equal failed.interaction.preferences secondPrefs "local preferences stay applied"

                    Expect.stringContains
                        failed.interaction.preferencesNotice.Value
                        "save failed"
                        "persistence failure is explicit"

                    let retry = failed |> act (ClientAction.ChangePreferences(secondPrefs, true))

                    let doneState =
                        (ClientTransition.update 120 40)
                            (ClientEvent.PreferencesSaved(retry.interaction.preferencesPending.Value, Ok()))
                            retry
                        |> fst

                    Expect.isEmpty doneState.feedback.conditions "current successful save resolves error"
                    Expect.isNone doneState.interaction.preferencesPending "save completion retires pending state" ] ]
